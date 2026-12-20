# Spinning cube on BRUTAL

A minimal 3D render with [BRUTAL](https://github.com/ahwootech/BRUTAL), Ahwoo's open-source C# framework. It gives you
low-level access to Vulkan, GLFW, SDL and more. The sample is one lit, per-face-coloured cube that spins in a resizable
window. It's adapted from the Vulkan renderer in the
[brutal-skill](https://github.com/WafflBytes/brutal-skill) template (`Templates/brutal-game/Platform/Vk`), cut down to
the essentials.

| File | What |
|---|---|
| `SpinningCube.csproj` | net10.0, unsafe on, win-x64, six `Ahwoo.BRUTAL.*` packages |
| `Program.cs` | ~450 lines: window, Vulkan setup, swapchain, pipeline, frame loop, shaders |

## Run it

```powershell
dotnet run -c Release
```

Press Esc to quit. If you have the Vulkan SDK installed, set `BRUTAL_VK_VALIDATION=1` to turn on validation layers.

## What you need

| Requirement | Notes |
|---|---|
| **.NET 10 SDK** | Required. BRUTAL targets net10.0. |
| **Vulkan 1.3 GPU + current driver** | On Windows, the driver supplies `vulkan-1.dll`. |
| Vulkan SDK | Optional. Only needed for validation layers, which are worth having while you learn. |
| Native libraries (GLFW, shaderc) | Nothing to install. They ship in the `.Native` NuGet packages, which `RuntimeIdentifier` selects. |
| Platforms | Windows x64, Linux x64, macOS arm64 (needs MoltenVK from the Vulkan SDK). |

## What it takes: the pieces of a "simple" 3D render

BRUTAL is a **framework, not an engine**. It hands you thin, typed bindings plus a few helpers, and you write the
renderer yourself. Even a single cube in Vulkan needs every one of the steps below. They're numbered as in the
constructor of `Program.cs`.

1. **Window.** Create it with `Glfw.CreateWindow` and set `ClientApi = 0` so there's no OpenGL context.
2. **Instance.** Use `Vulkan.CreateInstance` with the extensions GLFW asks for.
3. **Surface.** Get one from `Glfw.CreateWindowSurface`.
4. **Physical device.** Pick a GPU with a graphics queue that can present to the surface.
5. **Logical device and queue.** Call `CreateDevice` with `VK_KHR_swapchain` enabled.
6. **Formats.** Choose a swapchain colour format and a depth format.
7. **Render pass and pipeline.** Set up colour and depth attachments, compile GLSL to SPIR-V at runtime with ShaderC, then build the vertex layout, rasteriser, depth test and push-constant layout.
8. **Mesh buffers.** The vertex and index buffers live in host-visible memory, allocated through VMA by `BufferEx`.
9. **Per-frame sync.** Two frames in flight, each with a command pool, fence and "image ready" semaphore.
10. **Swapchain.** Includes the depth image, image views, framebuffers and one "render done" semaphore per image. It's rebuilt on every resize.
11. **Frame loop.** Each frame does: wait fence → acquire → record (clear, bind, push the MVP matrix, `DrawIndexed`) → submit → present. It also handles out-of-date and minimised windows.
12. **Teardown.** Destroy everything in reverse order.

About 70 % of the code is Vulkan boilerplate (steps 2–6, 9–12) that you write once and never touch again. The part
that is actually *about the cube* is `BuildCube`, the two shaders and `Record`, roughly 80 lines.

## Shortcuts and alternatives

- **Template route (recommended for a real project).** The brutal-skill repo ships a `dotnet new brutal-game --renderer vulkan`
  template. It's this same renderer plus fixed-timestep simulation, a text/HUD pipeline, audio, the licence splash,
  `--selftest`/`--smoke`/`--snapshot` modes and single-file publish.
- **OpenGL route.** `Ahwoo.BRUTAL.OpenGl` (`--renderer gl`) cuts the setup code a lot (no swapchain, sync or render
  passes). That's the faster path if Vulkan itself isn't the point.
- **Loading models.** For real models, add `Brutal.Gltf` and `Brutal.Texture`/`Brutal.Stb`. Upstream's `DemoGltfViewer` sample is the starting point.

## Licence: what matters before you ship

BRUTAL License v1.0 is MIT-based plus attribution. It applies only once you **distribute a product** to end users.
A private sample like this one needs none of it. Once you do distribute:

- the copyright notice goes in your credits screen;
- the **BRUTAL logo** must show before gameplay starts (the template does this splash for you);
- `NOTICE.txt` must ship alongside the product.

The README says non-profit projects are exempt, but `LICENSE.txt` itself doesn't say so. Treat that waiver as informal.

## Conventions worth knowing (they bite)

- Numerics is **row-vector**: `mvp = model * view * proj`, and the shader does `pc.mvp * v` with no transpose.
- `CreatePerspectiveFieldOfView` already gives Vulkan's 0..1 depth range. Flip `M22` to make +Y point up, and then
  `CounterClockwise` is the front face.
- `ErrorOutOfDateKHR` is **thrown** as `VkResultError`, not returned. `SuboptimalKHR` is returned.
- Vulkan structs only get their `sType` set when created with `new VkFoo { ... }`. `default` and `stackalloc` leave it 0.
- Drive animation by time, not frame count, because vsync can run at 60–240 Hz.
