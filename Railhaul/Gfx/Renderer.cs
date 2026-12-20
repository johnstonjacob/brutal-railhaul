using System.Runtime.InteropServices;
using Brutal;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

namespace Railhaul.Gfx;

/// <summary>
/// Vulkan 1.3 renderer for a GLFW window: one pipeline, two draws per frame (the 3D world with a perspective camera,
/// then the HUD with an orthographic one), geometry uploaded from two <see cref="MeshBatch"/>es every frame.
/// The setup follows the spinning-cube sample (brutal-skill recipes 7.7, 7.13, 7.29).
/// </summary>
public sealed unsafe class Renderer : IDisposable
{
    const int FramesInFlight = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct Push
    {
        public float4x4 Mvp;
        public float4 Sun;     // xyz: direction towards the sun, w: strength
        public float4 Ambient; // rgb: sky light, w: unused
        public float4 Night;   // x: 0 by day .. 1 at night (lit windows glow)
    }

    readonly GlfwWindow _window;
    readonly Instance _instance;
    readonly VkSurfaceKHR _surface;
    readonly PhysicalDevice _physical = default!;
    readonly DeviceEx _device = default!;
    readonly Queue _queue = default!;
    readonly int _family;
    readonly VkSurfaceFormatKHR _format;
    readonly VkFormat _depthFormat;
    readonly VkImageAspectFlags _depthAspect;
    readonly VkRenderPass _renderPass;
    readonly VkPipelineLayout _layout;
    readonly VkPipeline _pipeline;

    VkSwapchainKHR _swapchain;
    VkExtent2D _extent;
    VkImageView[] _views = [];
    VkFramebuffer[] _framebuffers = [];
    VkSemaphore[] _renderDone = [];
    ImageEx _depthImage;
    VkImageView _depthView;

    readonly VkCommandPool[] _pools = new VkCommandPool[FramesInFlight];
    readonly CommandBuffer[] _cmds = new CommandBuffer[FramesInFlight];
    readonly VkFence[] _fences = new VkFence[FramesInFlight];
    readonly VkSemaphore[] _imageReady = new VkSemaphore[FramesInFlight];
    readonly BufferEx[] _vertexBuffers = new BufferEx[FramesInFlight];
    readonly BufferEx[] _indexBuffers = new BufferEx[FramesInFlight];
    readonly int[] _vertexCapacity = new int[FramesInFlight];
    readonly int[] _indexCapacity = new int[FramesInFlight];
    int _frame;

    public string GpuName { get; }
    public int2 Size => new(_extent.Width, _extent.Height);

    public Renderer(GlfwWindow window)
    {
        _window = window;
        var extensions = new HashSet<string>();
        var names = Glfw.GetRequiredInstanceExtensions(out var count);
        for (var i = 0; i < count; i++)
            extensions.Add(Marshal.PtrToStringUTF8((nint)names[i])!);
        var layers = new HashSet<string>();
        if (Environment.GetEnvironmentVariable("BRUTAL_VK_VALIDATION") == "1" && VulkanHelpers.Validation.IsSupported)
            VulkanHelpers.AddValidationLayers(layers);
        _instance = Vulkan.CreateInstance(new Instance.CreateInfo
        {
            AppInfo = new VkApplicationInfo { ApiVersion = VK.API_VERSION_1_3 },
            EnabledExtensions = extensions,
            EnabledLayers = layers,
        });
        if (Glfw.CreateWindowSurface(_instance.VkHandle, window, out var surface) != 0)
            throw new InvalidOperationException("glfwCreateWindowSurface failed");
        _surface = new VkSurfaceKHR((nint)surface);

        foreach (var discreteFirst in new[] { true, false })
        foreach (var pd in _instance.PhysicalDevices)
        {
            if (_physical != null) break;
            if (discreteFirst && pd.GetProperties().DeviceType != VkPhysicalDeviceType.DiscreteGpu) continue;
            if (!pd.SupportsExtension("VK_KHR_swapchain"u8)) continue;
            var fam = pd.FindQueueFamily(VkQueueFlags.GraphicsBit);
            if (fam < 0 || !pd.GetSurfaceSupportKHR(fam, _surface)) continue;
            _physical = pd;
            _family = fam;
        }
        if (_physical == null)
            throw new NotSupportedException("No Vulkan GPU that can present to this window.");
        var props = _physical.GetProperties();
        GpuName = Marshal.PtrToStringUTF8((nint)props.DeviceName) ?? "?";

        var priority = 1f;
        var queueInfo = new VkDeviceQueueCreateInfo { QueueFamilyIndex = _family, QueueCount = 1, QueuePriorities = &priority };
        var deviceInfo = new DeviceEx.CreateInfo { QueueCreateInfos = [queueInfo] };
        deviceInfo.Extensions.Add("VK_KHR_swapchain");
        _device = _physical.CreateDevice(deviceInfo);
        _queue = _device.GetQueue(_family, 0);

        _format = PickSurfaceFormat();
        _depthFormat = _physical.FindSupportedFormat(
            [VkFormat.D32SFloat, VkFormat.D24UNormS8UInt, VkFormat.D16UNorm], VkImageTiling.Optimal, VkFormatFeatureFlags.DepthStencilAttachmentBit);
        if (_depthFormat == VkFormat.Undefined)
            throw new NotSupportedException("No depth format.");
        _depthAspect = _depthFormat == VkFormat.D24UNormS8UInt ? VkImageAspectFlags.DepthBit | VkImageAspectFlags.StencilBit : VkImageAspectFlags.DepthBit;

        _renderPass = CreateRenderPass();
        _layout = _device.CreatePipelineLayout([], [new VkPushConstantRange { StageFlags = Stages, Size = ByteSize.Of<Push>() }], null);
        _pipeline = CreatePipeline();

        for (var i = 0; i < FramesInFlight; i++)
        {
            _pools[i] = _device.CreateCommandPool(new VkCommandPoolCreateInfo { QueueFamilyIndex = _family }, null);
            _cmds[i] = _device.AllocateCommandBuffer(new VkCommandBufferAllocateInfo { CommandPool = _pools[i], Level = VkCommandBufferLevel.Primary });
            _fences[i] = _device.CreateFence(VkFenceCreateFlags.SignaledBit, null);
            _imageReady[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
            EnsureCapacity(i, 1 << 17, 1 << 18);
        }
        CreateSwapchain();
    }

    // ---- per frame -----------------------------------------------------------------------------------------------

    /// <summary>Draws <paramref name="world"/> then <paramref name="hud"/> on top, and presents. Skips while minimised.</summary>
    public void Render(MeshBatch world, in float4x4 worldViewProj, MeshBatch hud, in float4x4 hudViewProj, float3 clear, in Lighting light)
    {
        var fb = _window.FramebufferSize;
        if (fb.X == 0 || fb.Y == 0)
        {
            Glfw.WaitEventsTimeout(0.05);
            return;
        }
        if (fb.X != _extent.Width || fb.Y != _extent.Height)
            RecreateSwapchain();

        var f = _frame % FramesInFlight;
        _device.WaitForFences([_fences[f]], true, nint.MaxValue);
        int imageIndex;
        var needRecreate = false;
        try
        {
            if (_device.AcquireNextImageKHR(_swapchain, nint.MaxValue, _imageReady[f], default, out imageIndex) == VkResult.SuboptimalKHR)
                needRecreate = true;
        }
        catch (VkResultError e) when (e.Result == VkResult.ErrorOutOfDateKHR)
        {
            RecreateSwapchain();
            return;
        }
        _device.ResetFences([_fences[f]]);

        // This frame's buffers are free now (its fence has signalled): grow them if needed and fill them.
        EnsureCapacity(f, world.VertexCount + hud.VertexCount, world.IndexCount + hud.IndexCount);
        using (var m = _vertexBuffers[f].Map())
        {
            var dst = m.AsSpan<Vertex>();
            world.Vertices.CopyTo(dst);
            hud.Vertices.CopyTo(dst[world.VertexCount..]);
        }
        using (var m = _indexBuffers[f].Map())
        {
            var dst = m.AsSpan<uint>();
            world.Indices.CopyTo(dst);
            hud.Indices.CopyTo(dst[world.IndexCount..]);
        }

        var cmd = _cmds[f];
        _device.ResetCommandPool(_pools[f], VkCommandPoolResetFlags.None);
        cmd.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
        var clears = stackalloc VkClearValue[2];
        clears[0] = new VkClearValue { Color = new VkClearColorValue { Float32 = new float4(clear, 1) } };
        clears[1] = new VkClearValue { DepthStencil = new VkClearDepthStencilValue { Depth = 1 } };
        cmd.BeginRenderPass(
            new VkRenderPassBeginInfo { RenderPass = _renderPass, Framebuffer = _framebuffers[imageIndex], RenderArea = new VkRect2D { Extent = _extent }, ClearValueCount = 2, ClearValues = clears },
            VkSubpassContents.Inline);
        cmd.SetViewport(0, [new VkViewport { Width = _extent.Width, Height = _extent.Height, MaxDepth = 1 }]);
        cmd.SetScissor(0, [new VkRect2D { Extent = _extent }]);
        cmd.BindPipeline(VkPipelineBindPoint.Graphics, _pipeline);
        cmd.BindVertexBuffer(0, _vertexBuffers[f].VkBuffer);
        cmd.BindIndexBuffer(_indexBuffers[f].VkBuffer, default, VkIndexType.UInt32);
        if (world.IndexCount > 0)
        {
            cmd.PushConstants(_layout, Stages, ByteSize.Zero, Lit(worldViewProj, light));
            cmd.DrawIndexed(world.IndexCount, 1, 0, 0, 0);
        }
        if (hud.IndexCount > 0)
        {
            cmd.PushConstants(_layout, Stages, ByteSize.Zero, Lit(hudViewProj, light));
            cmd.DrawIndexed(hud.IndexCount, 1, world.IndexCount, world.VertexCount, 0);
        }
        cmd.EndRenderPass();
        cmd.End();

        Span<VkPipelineStageFlags> waitStage = [VkPipelineStageFlags.ColorAttachmentOutputBit];
        _queue.Submit([_imageReady[f]], waitStage, [cmd], [_renderDone[imageIndex]], _fences[f]);

        var renderDone = _renderDone[imageIndex];
        var swapchain = _swapchain;
        try
        {
            if (_queue.PresentKHR(new VkPresentInfoKHR { WaitSemaphoreCount = 1, WaitSemaphores = &renderDone, SwapchainCount = 1, Swapchains = &swapchain, ImageIndices = &imageIndex }) == VkResult.SuboptimalKHR)
                needRecreate = true;
        }
        catch (VkResultError e) when (e.Result == VkResult.ErrorOutOfDateKHR)
        {
            needRecreate = true;
        }
        _frame++;
        if (needRecreate)
            RecreateSwapchain();
    }

    const VkShaderStageFlags Stages = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit;

    static Push Lit(in float4x4 mvp, in Lighting l) => new()
    {
        Mvp = mvp,
        Sun = new float4(l.SunDirection, l.SunStrength),
        Ambient = new float4(l.Ambient, 0),
        Night = new float4(l.Night, 0, 0, 0),
    };

    void EnsureCapacity(int f, int vertices, int indices)
    {
        if (vertices > _vertexCapacity[f])
        {
            if (!_vertexBuffers[f].IsNull())
                _vertexBuffers[f].Dispose();
            _vertexCapacity[f] = Math.Max(vertices, _vertexCapacity[f] * 2);
            _vertexBuffers[f] = CreateHostBuffer("vertices", ByteSize.Of<Vertex>(_vertexCapacity[f]), VkBufferUsageFlags.VertexBufferBit);
        }
        if (indices > _indexCapacity[f])
        {
            if (!_indexBuffers[f].IsNull())
                _indexBuffers[f].Dispose();
            _indexCapacity[f] = Math.Max(indices, _indexCapacity[f] * 2);
            _indexBuffers[f] = CreateHostBuffer("indices", ByteSize.Of<uint>(_indexCapacity[f]), VkBufferUsageFlags.IndexBufferBit);
        }
    }

    // ---- setup helpers -------------------------------------------------------------------------------------------

    VkSurfaceFormatKHR PickSurfaceFormat()
    {
        var n = _physical.GetSurfaceFormatsKHR_Count(_surface);
        Span<VkSurfaceFormatKHR> formats = stackalloc VkSurfaceFormatKHR[n];
        _physical.GetSurfaceFormatsKHR_Write(_surface, formats);
        // sRGB swapchain: the shader works in linear light and the hardware encodes, so lighting looks right.
        foreach (var f in formats)
            if (f.Format is VkFormat.B8G8R8A8SRGB or VkFormat.R8G8B8A8SRGB && f.ColorSpace == VkColorSpaceKHR.SRGBNonlinearKHR)
                return f;
        return formats[0];
    }

    BufferEx CreateHostBuffer(string name, ByteSize size, VkBufferUsageFlags usage) =>
        _device.CreateBuffer(new BufferEx.CreateInfo
        {
            Name = name,
            BufferSize = size,
            BufferUsage = usage,
            AllocPreference = MemoryPreference.PreferCpu,
            AllocRequiredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
        });

    VkImageView CreateView(VkImage image, VkFormat format, VkImageAspectFlags aspect) =>
        _device.CreateImageView(new VkImageViewCreateInfo
        {
            Image = image,
            ViewType = VkImageViewType._2D,
            Format = format,
            SubresourceRange = new VkImageSubresourceRange { AspectMask = aspect, LevelCount = 1, LayerCount = 1 },
        }, null);

    VkShaderModule CompileShader(ReadOnlySpan<byte> glsl, ShaderKind kind, ReadOnlySpan<byte> name)
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        options.SetTargetEnv(TargetEnv.Vulkan, (uint)EnvVersion.Vulkan_1_3);
        options.SetOptimizationLevel(OptimizationLevel.Performance);
        using var result = compiler.Compile(glsl, kind, name, "main"u8, options);
        var spirv = new ReadOnlySpan<byte>(result.GetBytes(), (int)result.GetLength().Bytes).ToArray();
        return ShaderModuleExtensions.FromSpirv(_device, spirv, null);
    }

    VkRenderPass CreateRenderPass()
    {
        var attachments = stackalloc VkAttachmentDescription[2];
        attachments[0] = new VkAttachmentDescription
        {
            Format = _format.Format,
            Samples = VkSampleCountFlags._1Bit,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            StencilLoadOp = VkAttachmentLoadOp.DontCare,
            StencilStoreOp = VkAttachmentStoreOp.DontCare,
            InitialLayout = VkImageLayout.Undefined,
            FinalLayout = VkImageLayout.PresentSrcKHR,
        };
        attachments[1] = new VkAttachmentDescription
        {
            Format = _depthFormat,
            Samples = VkSampleCountFlags._1Bit,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.DontCare,
            StencilLoadOp = VkAttachmentLoadOp.DontCare,
            StencilStoreOp = VkAttachmentStoreOp.DontCare,
            InitialLayout = VkImageLayout.Undefined,
            FinalLayout = VkImageLayout.DepthStencilAttachmentOptimal,
        };
        var colorRef = new VkAttachmentReference { Attachment = 0, Layout = VkImageLayout.ColorAttachmentOptimal };
        var depthRef = new VkAttachmentReference { Attachment = 1, Layout = VkImageLayout.DepthStencilAttachmentOptimal };
        var subpass = new VkSubpassDescription { PipelineBindPoint = VkPipelineBindPoint.Graphics, ColorAttachmentCount = 1, ColorAttachments = &colorRef, DepthStencilAttachment = &depthRef };
        var stages = VkPipelineStageFlags.ColorAttachmentOutputBit | VkPipelineStageFlags.EarlyFragmentTestsBit | VkPipelineStageFlags.LateFragmentTestsBit;
        var dependency = new VkSubpassDependency
        {
            SrcSubpass = VK.SUBPASS_EXTERNAL,
            DstSubpass = 0,
            SrcStageMask = stages,
            DstStageMask = stages,
            SrcAccessMask = VkAccessFlags.DepthStencilAttachmentWriteBit,
            DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit | VkAccessFlags.DepthStencilAttachmentWriteBit,
        };
        return _device.CreateRenderPass(
            new VkRenderPassCreateInfo { AttachmentCount = 2, Attachments = attachments, SubpassCount = 1, Subpasses = &subpass, DependencyCount = 1, Dependencies = &dependency },
            null);
    }

    VkPipeline CreatePipeline()
    {
        var vs = CompileShader(VertexShader, ShaderKind.VertexShader, "scene.vert"u8);
        var fs = CompileShader(FragmentShader, ShaderKind.FragmentShader, "scene.frag"u8);
        try
        {
            fixed (byte* entry = "main"u8)
            {
                var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { Stage = VkShaderStageFlags.VertexBit, Module = vs, Name = entry };
                stages[1] = new VkPipelineShaderStageCreateInfo { Stage = VkShaderStageFlags.FragmentBit, Module = fs, Name = entry };
                var binding = new VkVertexInputBindingDescription { Binding = 0, Stride = ByteSize.Of<Vertex>(), InputRate = VkVertexInputRate.Vertex };
                var attributes = stackalloc VkVertexInputAttributeDescription[3];
                attributes[0] = new VkVertexInputAttributeDescription { Location = 0, Binding = 0, Format = VkFormat.R32G32B32SFloat, Offset = default };
                attributes[1] = new VkVertexInputAttributeDescription { Location = 1, Binding = 0, Format = VkFormat.R32G32B32SFloat, Offset = ByteSize.Of<float3>(1) };
                attributes[2] = new VkVertexInputAttributeDescription { Location = 2, Binding = 0, Format = VkFormat.R32G32B32SFloat, Offset = ByteSize.Of<float3>(2) };
                var vertexInput = new VkPipelineVertexInputStateCreateInfo { VertexBindingDescriptionCount = 1, VertexBindingDescriptions = &binding, VertexAttributeDescriptionCount = 3, VertexAttributeDescriptions = attributes };
                var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { Topology = VkPrimitiveTopology.TriangleList };
                var viewportState = new VkPipelineViewportStateCreateInfo { ViewportCount = 1, ScissorCount = 1 };
                // No culling: the world's boxes and the HUD's quads can then be wound either way.
                var raster = new VkPipelineRasterizationStateCreateInfo { PolygonMode = VkPolygonMode.Fill, CullMode = VkCullModeFlags.None, FrontFace = VkFrontFace.CounterClockwise, LineWidth = 1 };
                var multisample = new VkPipelineMultisampleStateCreateInfo { RasterizationSamples = VkSampleCountFlags._1Bit };
                var depthState = new VkPipelineDepthStencilStateCreateInfo { DepthTestEnable = true, DepthWriteEnable = true, DepthCompareOp = VkCompareOp.LessOrEqual };
                var blendAttachment = new VkPipelineColorBlendAttachmentState
                {
                    ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit,
                };
                var blend = new VkPipelineColorBlendStateCreateInfo { AttachmentCount = 1, Attachments = &blendAttachment };
                var dynamics = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                var dynamic = new VkPipelineDynamicStateCreateInfo { DynamicStateCount = 2, DynamicStates = dynamics };
                return _device.CreateGraphicsPipeline(default, new VkGraphicsPipelineCreateInfo
                {
                    StageCount = 2,
                    Stages = stages,
                    VertexInputState = &vertexInput,
                    InputAssemblyState = &inputAssembly,
                    ViewportState = &viewportState,
                    RasterizationState = &raster,
                    MultisampleState = &multisample,
                    DepthStencilState = &depthState,
                    ColorBlendState = &blend,
                    DynamicState = &dynamic,
                    Layout = _layout,
                    RenderPass = _renderPass,
                    Subpass = 0,
                }, null);
            }
        }
        finally
        {
            _device.DestroyShaderModule(vs, null);
            _device.DestroyShaderModule(fs, null);
        }
    }

    // ---- swapchain -----------------------------------------------------------------------------------------------

    void CreateSwapchain()
    {
        var old = _swapchain;
        var cap = _physical.GetSurfaceCapabilitiesKHR(_surface);
        _extent = cap.CurrentExtent.Width != -1 ? cap.CurrentExtent : new VkExtent2D { Width = _window.FramebufferSize.X, Height = _window.FramebufferSize.Y };
        var imageCount = Math.Max(cap.MinImageCount, 3);
        if (cap.MaxImageCount != 0)
            imageCount = Math.Min(imageCount, cap.MaxImageCount);
        _swapchain = _device.CreateSwapchainKHR(new VkSwapchainCreateInfoKHR
        {
            Surface = _surface,
            MinImageCount = imageCount,
            ImageFormat = _format.Format,
            ImageColorSpace = _format.ColorSpace,
            ImageExtent = _extent,
            ImageArrayLayers = 1,
            ImageUsage = VkImageUsageFlags.ColorAttachmentBit,
            ImageSharingMode = VkSharingMode.Exclusive,
            PreTransform = cap.CurrentTransform,
            CompositeAlpha = VkCompositeAlphaFlagsKHR.OpaqueBitKHR,
            PresentMode = VkPresentModeKHR.FifoKHR,
            Clipped = true,
            OldSwapchain = old,
        }, null);
        if (old.IsNotNull())
            _device.DestroySwapchainKHR(old, null);

        var count = _device.GetSwapchainImagesKHR_Count(_swapchain);
        var images = new VkImage[count];
        _device.GetSwapchainImagesKHR_Write(_swapchain, images);
        _depthImage = _device.CreateImage(new ImageEx.CreateInfo
        {
            Name = "depth",
            ImageType = VkImageType._2D,
            ImageFormat = _depthFormat,
            ImageExtent = new VkExtent3D { Width = _extent.Width, Height = _extent.Height, Depth = 1 },
            ImageMipLevels = 1,
            ImageArrayLayers = 1,
            ImageSamples = VkSampleCountFlags._1Bit,
            ImageTiling = VkImageTiling.Optimal,
            ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit,
            ImageInitialLayout = VkImageLayout.Undefined,
            AllocPreference = MemoryPreference.PreferGpu,
        });
        _depthView = CreateView(_depthImage.VkImage, _depthFormat, _depthAspect);
        _views = new VkImageView[count];
        _framebuffers = new VkFramebuffer[count];
        _renderDone = new VkSemaphore[count];
        var attachments = stackalloc VkImageView[2];
        for (var i = 0; i < count; i++)
        {
            _views[i] = CreateView(images[i], _format.Format, VkImageAspectFlags.ColorBit);
            attachments[0] = _views[i];
            attachments[1] = _depthView;
            _framebuffers[i] = _device.CreateFramebuffer(
                new VkFramebufferCreateInfo { RenderPass = _renderPass, AttachmentCount = 2, Attachments = attachments, Width = _extent.Width, Height = _extent.Height, Layers = 1 },
                null);
            _renderDone[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
        }
    }

    void DestroySwapchainObjects()
    {
        foreach (var fb in _framebuffers) _device.DestroyFramebuffer(fb, null);
        foreach (var v in _views) _device.DestroyImageView(v, null);
        foreach (var s in _renderDone) _device.DestroySemaphore(s, null);
        _framebuffers = [];
        _views = [];
        _renderDone = [];
        if (_depthView.IsNotNull()) _device.DestroyImageView(_depthView, null);
        _depthView = default;
        if (!_depthImage.IsNull()) _depthImage.Dispose();
        _depthImage = default;
    }

    void RecreateSwapchain()
    {
        var fb = _window.FramebufferSize;
        if (fb.X == 0 || fb.Y == 0)
            return;
        _device.WaitIdle();
        DestroySwapchainObjects();
        CreateSwapchain();
    }

    // ---- shaders -------------------------------------------------------------------------------------------------

    static ReadOnlySpan<byte> VertexShader =>
        """
        #version 450
        layout(push_constant) uniform Push { mat4 mvp; vec4 sun; vec4 ambient; vec4 night; } pc;
        layout(location = 0) in vec3 inPos;
        layout(location = 1) in vec3 inNormal;
        layout(location = 2) in vec3 inColor;
        layout(location = 0) out vec3 vNormal;
        layout(location = 1) out vec3 vColor;
        void main() {
            gl_Position = pc.mvp * vec4(inPos, 1.0);
            vNormal = inNormal;
            vColor = inColor;
        }
        """u8;

    // Colours arrive in sRGB (easy to pick by eye), are lit in linear light, and the sRGB swapchain encodes them back.
    // The normal's length says what a surface is: 0 = HUD (unlit), 1 = ordinary, 2 = emissive (glows at night).
    static ReadOnlySpan<byte> FragmentShader =>
        """
        #version 450
        layout(push_constant) uniform Push { mat4 mvp; vec4 sun; vec4 ambient; vec4 night; } pc;
        layout(location = 0) in vec3 vNormal;
        layout(location = 1) in vec3 vColor;
        layout(location = 0) out vec4 outColor;
        void main() {
            vec3 albedo = pow(vColor, vec3(2.2));
            float len2 = dot(vNormal, vNormal);
            if (len2 < 0.25) { outColor = vec4(albedo, 1.0); return; } // HUD: unlit
            vec3 n = normalize(vNormal);
            float sun = max(dot(n, normalize(pc.sun.xyz)), 0.0) * pc.sun.w;
            vec3 sky = pc.ambient.rgb * mix(0.55, 1.0, n.y * 0.5 + 0.5);
            vec3 lit = albedo * (sky + vec3(1.0, 0.95, 0.85) * sun);
            if (len2 > 2.5) lit = mix(lit * 0.5, albedo * 1.6, pc.night.x); // windows and lamps
            outColor = vec4(lit, 1.0);
        }
        """u8;

    /// <summary>Scene lighting for one frame (see Game.ComputeLighting).</summary>
    public readonly record struct Lighting(float3 SunDirection, float SunStrength, float3 Ambient, float Night);

    public void Dispose()
    {
        if (_device != null)
        {
            _device.WaitIdle();
            DestroySwapchainObjects();
            if (_swapchain.IsNotNull()) _device.DestroySwapchainKHR(_swapchain, null);
            for (var i = 0; i < FramesInFlight; i++)
            {
                if (!_vertexBuffers[i].IsNull()) _vertexBuffers[i].Dispose();
                if (!_indexBuffers[i].IsNull()) _indexBuffers[i].Dispose();
                if (_imageReady[i].IsNotNull()) _device.DestroySemaphore(_imageReady[i], null);
                if (_fences[i].IsNotNull()) _device.DestroyFence(_fences[i], null);
                if (_pools[i].IsNotNull()) _device.DestroyCommandPool(_pools[i], null);
            }
            if (_pipeline.IsNotNull()) _device.DestroyPipeline(_pipeline, null);
            if (_layout.IsNotNull()) _device.DestroyPipelineLayout(_layout, null);
            if (_renderPass.IsNotNull()) _device.DestroyRenderPass(_renderPass, null);
            _device.Dispose();
        }
        if (_surface.IsNotNull()) _instance.DestroySurfaceKHR(_surface, null);
        _instance?.Dispose();
    }
}
