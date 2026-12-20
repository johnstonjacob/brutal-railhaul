// Spinning cube on BRUTAL: GLFW window + Vulkan 1.3 + ShaderC, about the smallest "real" 3D render.
// Adapted from the brutal-skill template's Vulkan renderer (Templates/brutal-game/Platform/Vk), cut down to one file.
//
//   dotnet run -c Release          (Esc or close the window to quit)
//   set BRUTAL_VK_VALIDATION=1     (optional: Khronos validation layers, needs the Vulkan SDK)

using System.Diagnostics;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

using var app = new CubeApp();
app.Run();

/// <summary>Per-draw data in push constants: no descriptor sets or uniform buffers needed. 128 bytes max is guaranteed.</summary>
[StructLayout(LayoutKind.Sequential)]
struct Push
{
    public float4x4 Mvp;      // Numerics is row-vector: mvp = model * view * proj, uploaded as-is
    public float4 N0, N1, N2; // rows of the model's 3x3, to rotate normals
}

sealed unsafe class CubeApp : IDisposable
{
    const int FramesInFlight = 2;

    // ---- long-lived objects --------------------------------------------------------------------------------------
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
    readonly BufferEx _vertices, _indices;
    readonly int _indexCount;

    // ---- rebuilt with the swapchain (resize) ---------------------------------------------------------------------
    VkSwapchainKHR _swapchain;
    VkExtent2D _extent;
    VkImageView[] _views = [];
    VkFramebuffer[] _framebuffers = [];
    VkSemaphore[] _renderDone = []; // one per swapchain image
    ImageEx _depthImage;
    VkImageView _depthView;

    // ---- per frame in flight -------------------------------------------------------------------------------------
    readonly VkCommandPool[] _pools = new VkCommandPool[FramesInFlight];
    readonly CommandBuffer[] _cmds = new CommandBuffer[FramesInFlight];
    readonly VkFence[] _fences = new VkFence[FramesInFlight];
    readonly VkSemaphore[] _imageReady = new VkSemaphore[FramesInFlight];
    int _frame;

    public CubeApp()
    {
        // 1. Window. ClientApi = 0 means "no OpenGL context": Vulkan will draw into it.
        if (!Glfw.Init())
            throw new InvalidOperationException("GLFW couldn't initialise");
        Glfw.WindowHint(GlfwWindowHint.ClientApi, 0);
        Glfw.WindowHint(GlfwWindowHint.Resizable, 1);
        _window = Glfw.CreateWindow(new GlfwWindow.CreateInfo { Title = "BRUTAL spinning cube", Size = new int2(1280, 720) });
        _window.OnKey += (w, key, _, action, _) =>
        {
            if (key == GlfwKey.Escape && action == GlfwKeyAction.Press)
                w.ShouldClose = true;
        };

        // 2. Vulkan instance with the surface extensions GLFW needs.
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

        // 3. Surface for the window.
        if (Glfw.CreateWindowSurface(_instance.VkHandle, _window, out var surface) != 0)
            throw new InvalidOperationException("glfwCreateWindowSurface failed");
        _surface = new VkSurfaceKHR((nint)surface);

        // 4. GPU: prefer a discrete one that can draw and present to our surface.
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
        Console.WriteLine($"GPU: {Marshal.PtrToStringUTF8((nint)props.DeviceName)}");

        // 5. Logical device + graphics queue.
        var priority = 1f;
        var queueInfo = new VkDeviceQueueCreateInfo { QueueFamilyIndex = _family, QueueCount = 1, QueuePriorities = &priority };
        var deviceInfo = new DeviceEx.CreateInfo { QueueCreateInfos = [queueInfo] };
        deviceInfo.Extensions.Add("VK_KHR_swapchain");
        _device = _physical.CreateDevice(deviceInfo);
        _queue = _device.GetQueue(_family, 0);

        // 6. Formats: swapchain colour + a depth format the GPU supports.
        _format = PickSurfaceFormat();
        _depthFormat = _physical.FindSupportedFormat(
            [VkFormat.D32SFloat, VkFormat.D24UNormS8UInt, VkFormat.D16UNorm], VkImageTiling.Optimal, VkFormatFeatureFlags.DepthStencilAttachmentBit);
        if (_depthFormat == VkFormat.Undefined)
            throw new NotSupportedException("No depth format.");
        _depthAspect = _depthFormat == VkFormat.D24UNormS8UInt ? VkImageAspectFlags.DepthBit | VkImageAspectFlags.StencilBit : VkImageAspectFlags.DepthBit;

        // 7. Render pass (colour + depth), then the pipeline that draws into it.
        _renderPass = CreateRenderPass();
        _layout = _device.CreatePipelineLayout([], [new VkPushConstantRange { StageFlags = VkShaderStageFlags.VertexBit, Size = ByteSize.Of<Push>() }], null);
        _pipeline = CreatePipeline();

        // 8. Cube mesh in host-visible buffers (simple; a real engine would stage into GPU-only memory).
        var (verts, idx) = BuildCube();
        _indexCount = idx.Length;
        _vertices = CreateHostBuffer("cube vertices", ByteSize.Of<float3>(verts.Length), VkBufferUsageFlags.VertexBufferBit);
        _indices = CreateHostBuffer("cube indices", ByteSize.Of<ushort>(idx.Length), VkBufferUsageFlags.IndexBufferBit);
        using (var m = _vertices.Map()) verts.AsSpan().CopyTo(m.AsSpan<float3>());
        using (var m = _indices.Map()) idx.AsSpan().CopyTo(m.AsSpan<ushort>());

        // 9. Per-frame command buffers and sync objects (fences start signalled so frame 0 doesn't wait forever).
        for (var i = 0; i < FramesInFlight; i++)
        {
            _pools[i] = _device.CreateCommandPool(new VkCommandPoolCreateInfo { QueueFamilyIndex = _family }, null);
            _cmds[i] = _device.AllocateCommandBuffer(new VkCommandBufferAllocateInfo { CommandPool = _pools[i], Level = VkCommandBufferLevel.Primary });
            _fences[i] = _device.CreateFence(VkFenceCreateFlags.SignaledBit, null);
            _imageReady[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
        }

        // 10. Swapchain + depth image + framebuffers.
        CreateSwapchain();
    }

    public void Run()
    {
        var clock = Stopwatch.StartNew(); // rotate by time, not frame count: vsync may be 60 or 240 Hz
        while (!_window.ShouldClose)
        {
            Glfw.PollEvents();
            DrawFrame((float)clock.Elapsed.TotalSeconds);
        }
        _device.WaitIdle();
    }

    // ---- frame ---------------------------------------------------------------------------------------------------

    void DrawFrame(float t)
    {
        var fb = _window.FramebufferSize;
        if (fb.X == 0 || fb.Y == 0) // minimised: a swapchain can't be 0x0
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
        catch (VkResultError e) when (e.Result == VkResult.ErrorOutOfDateKHR) // BRUTAL throws on this, doesn't return it
        {
            RecreateSwapchain();
            return;
        }
        _device.ResetFences([_fences[f]]); // only after a successful acquire

        var cmd = _cmds[f];
        _device.ResetCommandPool(_pools[f], VkCommandPoolResetFlags.None);
        cmd.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
        Record(cmd, _framebuffers[imageIndex], t);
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

    void Record(CommandBuffer cmd, VkFramebuffer framebuffer, float t)
    {
        var clears = stackalloc VkClearValue[2];
        clears[0] = new VkClearValue { Color = new VkClearColorValue { Float32 = new float4(0.08f, 0.09f, 0.12f, 1) } };
        clears[1] = new VkClearValue { DepthStencil = new VkClearDepthStencilValue { Depth = 1 } };
        cmd.BeginRenderPass(
            new VkRenderPassBeginInfo { RenderPass = _renderPass, Framebuffer = framebuffer, RenderArea = new VkRect2D { Extent = _extent }, ClearValueCount = 2, ClearValues = clears },
            VkSubpassContents.Inline);
        cmd.SetViewport(0, [new VkViewport { Width = _extent.Width, Height = _extent.Height, MaxDepth = 1 }]);
        cmd.SetScissor(0, [new VkRect2D { Extent = _extent }]);

        // Camera: Numerics' perspective already maps depth to 0..1 (Vulkan); flip Y so +Y is up.
        var proj = float4x4.CreatePerspectiveFieldOfView(60f * MathF.PI / 180f, _extent.Width / (float)_extent.Height, 0.1f, 100f);
        proj.M22 = -proj.M22;
        var view = float4x4.CreateLookAt(new float3(0, 1.5f, 4.5f), float3.Zero, new float3(0, 1, 0));
        var model = float4x4.CreateFromQuaternion(floatQuat.CreateFromYawPitchRoll(t * 0.9f, t * 0.6f, 0));

        cmd.BindPipeline(VkPipelineBindPoint.Graphics, _pipeline);
        cmd.BindVertexBuffer(0, _vertices.VkBuffer);
        cmd.BindIndexBuffer(_indices.VkBuffer, default, VkIndexType.UInt16);
        cmd.PushConstants(_layout, VkShaderStageFlags.VertexBit, ByteSize.Zero, new Push
        {
            Mvp = model * view * proj,
            N0 = new float4(model.M11, model.M12, model.M13, 0),
            N1 = new float4(model.M21, model.M22, model.M23, 0),
            N2 = new float4(model.M31, model.M32, model.M33, 0),
        });
        cmd.DrawIndexed(_indexCount, 1, 0, 0, 0);
        cmd.EndRenderPass();
    }

    // ---- setup helpers -------------------------------------------------------------------------------------------

    VkSurfaceFormatKHR PickSurfaceFormat()
    {
        var n = _physical.GetSurfaceFormatsKHR_Count(_surface);
        Span<VkSurfaceFormatKHR> formats = stackalloc VkSurfaceFormatKHR[n];
        _physical.GetSurfaceFormatsKHR_Write(_surface, formats);
        foreach (var f in formats)
            if (f.Format is VkFormat.B8G8R8A8UNorm or VkFormat.R8G8B8A8UNorm && f.ColorSpace == VkColorSpaceKHR.SRGBNonlinearKHR)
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
        using var result = compiler.Compile(glsl, kind, name, "main"u8, options); // throws ShaderException with the log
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
            SrcAccessMask = VkAccessFlags.DepthStencilAttachmentWriteBit, // previous frame's depth writes (one shared depth image)
            DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit | VkAccessFlags.DepthStencilAttachmentWriteBit,
        };
        return _device.CreateRenderPass(
            new VkRenderPassCreateInfo { AttachmentCount = 2, Attachments = attachments, SubpassCount = 1, Subpasses = &subpass, DependencyCount = 1, Dependencies = &dependency },
            null);
    }

    VkPipeline CreatePipeline()
    {
        var vs = CompileShader(VertexShader, ShaderKind.VertexShader, "cube.vert"u8);
        var fs = CompileShader(FragmentShader, ShaderKind.FragmentShader, "cube.frag"u8);
        try
        {
            fixed (byte* entry = "main"u8)
            {
                var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { Stage = VkShaderStageFlags.VertexBit, Module = vs, Name = entry };
                stages[1] = new VkPipelineShaderStageCreateInfo { Stage = VkShaderStageFlags.FragmentBit, Module = fs, Name = entry };

                // Vertex = position, normal, colour: three interleaved float3s.
                var binding = new VkVertexInputBindingDescription { Binding = 0, Stride = ByteSize.Of<float3>(3), InputRate = VkVertexInputRate.Vertex };
                var attributes = stackalloc VkVertexInputAttributeDescription[3];
                attributes[0] = new VkVertexInputAttributeDescription { Location = 0, Binding = 0, Format = VkFormat.R32G32B32SFloat, Offset = default };
                attributes[1] = new VkVertexInputAttributeDescription { Location = 1, Binding = 0, Format = VkFormat.R32G32B32SFloat, Offset = ByteSize.Of<float3>(1) };
                attributes[2] = new VkVertexInputAttributeDescription { Location = 2, Binding = 0, Format = VkFormat.R32G32B32SFloat, Offset = ByteSize.Of<float3>(2) };
                var vertexInput = new VkPipelineVertexInputStateCreateInfo { VertexBindingDescriptionCount = 1, VertexBindingDescriptions = &binding, VertexAttributeDescriptionCount = 3, VertexAttributeDescriptions = attributes };

                var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { Topology = VkPrimitiveTopology.TriangleList };
                var viewportState = new VkPipelineViewportStateCreateInfo { ViewportCount = 1, ScissorCount = 1 }; // set per frame (dynamic)
                // With the projection's Y flip, counter-clockwise triangles face the camera.
                var raster = new VkPipelineRasterizationStateCreateInfo { PolygonMode = VkPolygonMode.Fill, CullMode = VkCullModeFlags.BackBit, FrontFace = VkFrontFace.CounterClockwise, LineWidth = 1 };
                var multisample = new VkPipelineMultisampleStateCreateInfo { RasterizationSamples = VkSampleCountFlags._1Bit };
                var depthState = new VkPipelineDepthStencilStateCreateInfo { DepthTestEnable = true, DepthWriteEnable = true, DepthCompareOp = VkCompareOp.Less };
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
            _device.DestroyShaderModule(vs, null); // not needed once the pipeline exists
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
            PresentMode = VkPresentModeKHR.FifoKHR, // vsync, always available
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

    // ---- geometry + shaders --------------------------------------------------------------------------------------

    /// <summary>24 vertices (position, normal, colour) and 36 indices, counter-clockwise seen from outside.</summary>
    static (float3[] Vertices, ushort[] Indices) BuildCube()
    {
        var vertices = new List<float3>();
        var indices = new List<ushort>();
        (float3 Normal, float3 Color)[] faces =
        [
            (new(1, 0, 0), new(0.90f, 0.30f, 0.30f)), (new(-1, 0, 0), new(0.30f, 0.80f, 0.80f)),
            (new(0, 1, 0), new(0.35f, 0.85f, 0.40f)), (new(0, -1, 0), new(0.80f, 0.35f, 0.80f)),
            (new(0, 0, 1), new(0.35f, 0.50f, 0.95f)), (new(0, 0, -1), new(0.95f, 0.80f, 0.30f)),
        ];
        foreach (var (n, color) in faces)
        {
            // u x v = n, so (-u-v, +u-v, +u+v, -u+v) runs counter-clockwise seen from the +n side.
            var u = MathF.Abs(n.X) > 0.5f ? new float3(0, 1, 0) : new float3(1, 0, 0);
            var v = float3.Cross(n, u);
            var b = (ushort)(vertices.Count / 3);
            foreach (var corner in new[] { n - u - v, n + u - v, n + u + v, n - u + v })
            {
                vertices.Add(corner);
                vertices.Add(n);
                vertices.Add(color);
            }
            indices.AddRange([b, (ushort)(b + 1), (ushort)(b + 2), (ushort)(b + 2), (ushort)(b + 3), b]);
        }
        return (vertices.ToArray(), indices.ToArray());
    }

    // GLSL compiled to SPIR-V at start-up by ShaderC. Swap for precompiled .spv or Slang later if you like.
    static ReadOnlySpan<byte> VertexShader =>
        """
        #version 450
        layout(push_constant) uniform Push { mat4 mvp; vec4 n0; vec4 n1; vec4 n2; } pc;
        layout(location = 0) in vec3 inPos;
        layout(location = 1) in vec3 inNormal;
        layout(location = 2) in vec3 inColor;
        layout(location = 0) out vec3 vNormal;
        layout(location = 1) out vec3 vColor;
        void main() {
            gl_Position = pc.mvp * vec4(inPos, 1.0);
            vNormal = mat3(pc.n0.xyz, pc.n1.xyz, pc.n2.xyz) * inNormal;
            vColor = inColor;
        }
        """u8;

    static ReadOnlySpan<byte> FragmentShader =>
        """
        #version 450
        layout(location = 0) in vec3 vNormal;
        layout(location = 1) in vec3 vColor;
        layout(location = 0) out vec4 outColor;
        const vec3 TO_LIGHT = normalize(vec3(0.4, 1.0, 0.6));
        void main() {
            float diffuse = max(dot(normalize(vNormal), TO_LIGHT), 0.0);
            outColor = vec4(vColor * (0.25 + 0.75 * diffuse), 1.0);
        }
        """u8;

    // ---- teardown: reverse creation order ------------------------------------------------------------------------

    public void Dispose()
    {
        if (_device != null)
        {
            _device.WaitIdle();
            DestroySwapchainObjects();
            if (_swapchain.IsNotNull()) _device.DestroySwapchainKHR(_swapchain, null);
            for (var i = 0; i < FramesInFlight; i++)
            {
                if (_imageReady[i].IsNotNull()) _device.DestroySemaphore(_imageReady[i], null);
                if (_fences[i].IsNotNull()) _device.DestroyFence(_fences[i], null);
                if (_pools[i].IsNotNull()) _device.DestroyCommandPool(_pools[i], null);
            }
            _indices.Dispose();
            _vertices.Dispose();
            if (_pipeline.IsNotNull()) _device.DestroyPipeline(_pipeline, null);
            if (_layout.IsNotNull()) _device.DestroyPipelineLayout(_layout, null);
            if (_renderPass.IsNotNull()) _device.DestroyRenderPass(_renderPass, null);
            _device.Dispose();
        }
        if (_surface.IsNotNull()) _instance.DestroySurfaceKHR(_surface, null);
        _instance?.Dispose();
        _window?.Dispose();
        Glfw.Terminate();
    }
}
