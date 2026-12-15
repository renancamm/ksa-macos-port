# The KSA Metal driver

The KSA Metal driver draws the game: it implements the part of Vulkan that Kitten Space Agency
uses, on top of Metal. The app ships it as `libvulkan.1.dylib`, in the place of the Vulkan loader and a Vulkan
driver, so nothing in the game changes. It needs macOS 26 for the Metal features it uses.

The main README says what it is, in short ([The driver](../../../README.md#the-driver)). This file has the detail: how
each Vulkan concept maps onto Metal, what each source file holds, its switches, and how to build and test a change.

## From Vulkan to Metal

Vulkan and Metal are both explicit, low-level GPU APIs with similar ideas, which is what makes a thin translation
possible. These are the main pieces; [the complete mapping](#the-complete-mapping) is the table after them.

### Memory

In Vulkan, a program allocates large blocks of GPU memory (`VkDeviceMemory`) and places buffers and images inside
them. KSA does this through Vulkan Memory Allocator. The driver backs each block with a Metal heap (`MTLHeap`) and one
Metal buffer that spans the whole heap. A Vulkan buffer is then just an offset into that heap buffer, with no Metal
object of its own, and a Vulkan image is a Metal texture placed in the heap at its offset. Images of 64 MB or more and
buffers of 4 MB or more ask for a block of their own, so memory the game frees goes back to macOS. All heaps are in one
residency set, so Metal keeps them resident for every command buffer.

### Shaders

KSA compiles its GLSL shaders to SPIR-V, Vulkan's shader format. Metal only accepts its own shading language (MSL).
The driver translates each shader with [SPIRV-Cross](https://github.com/KhronosGroup/SPIRV-Cross) when the game creates
a pipeline, and Metal compiles the result. Translation and compilation take time, so:

- Pipelines compile on worker threads, and the game only waits for one when it first uses it. Tessellated pipelines
  and ray tracing kernels compile on the game's thread.
- Translations are cached on disk (`~/Library/Caches/Kitten Space Agency`); those unused for 60 days are deleted in the
  background after the game's first frame.
- At startup, the shaders of the previous run are compiled in the background. Metal keeps compiled shaders in a
  system cache, which macOS clears when it updates; the background compile refills it.

**Uniform structs read in place.** GLSL passes structs to functions by value, and SPIRV-Cross keeps that: a helper
that takes one of the game's parameter blocks gets a copy of it, field by field, at every call. The smoke and explosion
raymarch does this for its 1.2 KB of parameters several times per step, and a copy whose arrays a helper indexes has to
live in memory. Before compiling, the driver turns those copies into references to the block itself and lets the
helpers take the block's own type. A shader where that doesn't compile (a copy the shader writes to, a helper also
called with a local struct) is compiled as translated.

**Early fragment tests.** A fragment shader that stores to an image runs before the depth test, as Vulkan and Metal
require for its stores, so every hidden fragment of its draws is shaded and the GPU's hidden surface removal can't skip
it. With IVA Ray Tracing on, the cockpit view's shader stores only for selected parts, into the mask the selection
outline is drawn from; the outline's own mask pass stores too, drawn only for selected parts. The driver gives each
pipeline whose fragment shader stores only to that mask (and doesn't discard or write depth) a second state that tests
depth first, and draws with it while `ksaMtlEarlyFragmentTests` says so: the hooks do while no part is selected, when
the stores never run, so the image is the same. On an M5 with the Balanced preset the Mixed Test's cockpit takes about
2 % less GPU time a frame.

**The port's shader edits.** The port's program also edits the game's GLSL when it makes the app
([`../changes/`](../changes/README.md#unlit-shadowsedits)). The edits that skip shadows where there is no light, and
those that share the terrain's shadow samples between the pixels of a 2x2 quad, test a specialization constant they
declare, true by default: `PORT_SKIP_UNLIT_SHADOWS` (id 900) and `PORT_SHARED_SHADOW_TAPS` (id 901). The driver sets one
to false in every shader with `skip_shadows_on_unlit_sides` or `shared_shadow_samples` off: the game's code again,
without porting the game again. The edit that reads the light under clouds with one trilinear lookup
([`../changes/`](../changes/README.md#light-under-cloudsedits)) tests `PORT_SIMPLER_LIGHT_UNDER_CLOUDS` (id 902)
likewise, false unless `simpler_light_under_clouds` is on, and the edit that picks the ground clutter's mesh levels by
half their size on screen ([`../changes/`](../changes/README.md#distant-clutteredits)) tests
`PORT_SIMPLER_DISTANT_CLUTTER` (id 906) likewise, false unless `simpler_distant_clutter` is on. The shadow edits' pre-passes also test `PORT_SINGLE_SAMPLE`
(id 905), which the driver sets to false in a multisampled pipeline: there the resolve averages a pixel's samples, so a
value the pass skips would change its lit neighbours. Two more ids are the port's and the driver leaves them alone:
`PORT_SMOKE_SHADING` (id 903), which the hooks' Simpler Smoke Shading sets in the pipelines it builds, and
`PORT_SKIP_EMPTY_CLOUD_SPACE` (id 904), 1 by default, whose hook switches the skip through the layer's own data.

### Descriptors

Vulkan shaders find their resources (buffers, textures, samplers) through *descriptor sets*. Metal's equivalent is an
*argument buffer*: a block of memory holding GPU addresses and resource IDs. The driver writes each descriptor set
directly as an argument buffer, where every binding owns consecutive 8-byte slots, and tells SPIRV-Cross the same
layout, so the translated shader reads the right slot. Shaders read argument buffers as `constant` memory, which lets
the compiler load the resource handles like uniforms; only the ray tracing kernels, whose resources are passed on to
functions, and a set larger than 64 KB, the most constant memory holds, read theirs as `device` memory.

A descriptor can outlive its buffer. Destroying a buffer moves the descriptors left on it to 1 MiB of zeros with size
0, and binding such a set writes one line to the log (`descriptor set 1 bound with a destroyed buffer`): a shader that
reads it by mistake reads zeros, not what the allocator has put in that memory since.

### Commands

Vulkan programs record commands into command buffers and submit them; Metal works the same way with
`MTLCommandBuffer`. The driver encodes Metal commands immediately while the game records, so submitting is cheap.
Render passes become Metal render pass descriptors.

### Synchronization

Vulkan programs say explicitly which work has to finish before other work starts (*barriers*). Metal's counterpart
is a queue barrier on an *encoder*, the group of commands inside a command buffer: the encoder's work waits for the
earlier work on the queue in the stages the barrier names. The driver sorts work into a few stage classes (compute,
transfer, vertex, fragment, acceleration structure builds) and notes the Metal stages each class ran in. An encoder
opens with one barrier, after the stages of the classes that Vulkan's barriers made it wait for (Metal applies an
encoder's barriers as one, so a second for a render pass's fragment stages alone would change nothing). Each class's
first encoder in a command buffer waits for all earlier work, so command buffers run in the order they were
submitted. Work that doesn't depend on each other can still overlap on the GPU, for example compute that no barrier
ties to a render pass.

Metal's fences can't carry this order. A fence covers the commands an encoder recorded, and a render pass's load,
store and resolve actions aren't among them: a pass without draws signalled its fence before its clear was written,
and KSA 6067's Vehicle Editor drew a black scene. Those actions are fragment-stage work, and a queue barrier after the
fragment stage covers them. A barrier holds only its own encoder's work, so a pass without draws carries the order
on through its fragment stage only. An encoder waits for what its source classes ran since its own class was last
ordered after that work: a queue barrier waits for all earlier work in its stages, whatever class ran it, so any wait
of the class's in those stages counts.

MetalFX records its own encoders, which take no queue barrier, and a queue barrier doesn't wait for all of their work:
without more, the game's final composite read parts of the temporal scaler's image before it had written them, and
blocks of the last frame showed while the camera moved. So an event, a signal and a wait in the command buffer, sits on
either side of every MetalFX encoder: nothing after the wait starts before everything before the signal is done. The
signal covers only its own command buffer, so a tiny blit after all earlier work comes before it; the wait holds only
its own command buffer, so a tiny blit after it is the work later command buffers wait for.

### Tessellation

KSA tessellates its terrain in a compute pass of its own; its ocean uses Vulkan's tessellation pipeline. That pipeline
has a vertex shader, a control shader, a fixed-function tessellator and an evaluation shader. Metal's tessellator has
no vertex or control stages, so the driver runs those two as compute kernels that write their output into scratch
buffers, then draws the patches with the evaluation shader as Metal's post-tessellation vertex function.

When the control shader passes its control points through unchanged, as KSA's ocean shaders do, the driver strips the
copies from it at the SPIR-V level, and the evaluation stage reads the vertex kernel's output in their place.

### Ray tracing

KSA uses ray queries for ground clutter placement, and ray tracing pipelines for lighting inside the cockpit (IVA).
Ray queries and acceleration structures map onto Metal's; each structure has memory of its own beside the buffer the
game made for it (a few MB in all). Metal has no ray tracing pipelines, so the driver rewrites each one into a single
compute kernel: every "trace ray" in the ray generation shader becomes a ray query, and the hit and miss shaders become
functions called from it. The rewrite works on SPIR-V, using
[SPIRV-Tools](https://github.com/KhronosGroup/SPIRV-Tools) to link the shaders together
([`rtspirv.cpp`](shaders/rtspirv.cpp)).

KSA's instances are opaque, so each of those ray queries stops only at the closest hit (or, for a shadow ray, at any
hit). Before compiling, the driver turns each of them into one call of Metal's *intersector*, which searches the
acceleration structure faster, with the same image. A kernel where that doesn't compile is compiled as translated.

### Presentation

The swapchain's images are the driver's own textures. When the game presents one, it is copied into the window's
`CAMetalLayer` drawable.

**The present wait.** With Vsync, KSA waits for the frame before last to be presented before it reads input. In a
window, macOS shows a frame about 21 ms after the GPU finishes it, so waiting for the display would leave the GPU idle
whenever a frame takes less than that. The driver also ends the wait once that frame is done on the GPU, the one before
it is on screen, and the GPU is about to need the next frame (predicted from the last frames' GPU and CPU times).
Frames then start when the GPU can take them, without queueing up.

**A steady frame rate.** With `steady_frame_rate`, each drawable is presented with a minimum duration (the rate's
refreshes, half as long with frame interpolation's frame in between), so the frame rate holds one step of the display's
refresh instead of moving between them, and takes the next slower rate when a frame would miss that step
(`lower_rate_under_heavy_load`). With MetalFX, `dynamic_resolution` first draws the main view smaller, and the rate
steps when even its lowest level would miss.

**Frames in between.** With `frame_interpolation` (Interpolate Above the Limit), at the rate's own 60 FPS on a display
where that is two refreshes (120 Hz), the controller decides each frame whether MetalFX adds a frame in between
([MetalFX](#metalfx)): on, after a wait, when the frames at the full size and the interpolator's own GPU time (its
command buffer apart from the frame's) are expected under 90 % of the target; off first, before a lower level or a
slower rate, when they run over it, and when the game's frames come late while it runs. In a window macOS composites the
game's window and holds each image about 21 ms, with Fit Below the Notch about 8 ms, and either way a layer's three
drawables don't carry 120 images a second: the game runs at 35-41 FPS with its GPU half idle, and at the display's own
size at 60 with 116-120 images shown. A try that didn't hold doubles the wait (2 s at first); frames that came late make
it 16 s, doubling to about a minute, and after three such tries it stays off until the window is rebuilt. Each image
then takes one refresh and is presented plainly: asked as a minimum of exactly one refresh, the slightest early timing
puts it a refresh later.

Paced frames leave the GPU idle, and macOS then lowers its clock until the frame just fits its slot, so a frame's GPU
time no longer shows its work: the rate's steps and dynamic resolution scale each one by the GPU's clock, read from
macOS's IOReport as Activity Monitor does, to its time at the full clock.

### HDR

On a display with EDR (brighter than SDR white), the surface also offers HDR10: `A2B10G10R10` in PQ with Rec. 2020
primaries, which holds the game's absolute nits, and the game then shows its HDR settings (Display). Not scRGB: the
game's 1.0 there is 80 nits, macOS's is SDR white.

With an HDR10 swapchain the layer takes the PQ colour space, EDR, and HDR10 metadata whose optical output scale is the
game's HDR UI Brightness: macOS shows that brightness at SDR white, as bright as other windows, and fits the scene (HDR
Scene Paper White) and its highlights up to HDR Peak Brightness into what the display has above it. UI Brightness then
no longer changes how bright the UI is, only how far the scene reaches above it. The hooks pass both in at every Apply
([`Hdr.cs`](../changes/fixes/Hdr.cs)); `vkSetHdrMetadataEXT` also sets the peak.

Screenshots of HDR frames are SDR PNGs, UI brightness at white and brighter light clipped. In the benchmark's places,
HDR output takes about 1-5 % more GPU time (M5, one run each).

### MetalFX

For the port settings' upscaling, the hooks ([KSA Metal Hooks](../hooks/)) call entry points that are the driver's
own, exported next to Vulkan's.

**Upscaling.** `vkCmdUpscaleKSA` scales the main view's image into one of the swapchain's size (the display's pixels)
before the final composite. Past the temporal upscaler's largest scale, 3x on an M5, it upscales as far as it can and
the spatial upscaler does the rest. `vkCmdUpscaleSnapshotKSA` copies the scene before its translucent effects, before
the bloom and after it, and `vkCmdMarkUiKSA` copies it again after the composite, before the UI. The encoders MetalFX
adds take no barrier of their own: an event on either side of them orders them with the game's work
([Synchronization](#synchronization)).

**Motion vectors.** For MetalFX's temporal upscaler, the driver makes the motion vectors in a kernel of its own, from
the depth buffer and the reprojections the game passes, and marks what the translucent effects changed as reactive.
Clouds, smoke trails and the flames the trails draw under a rocket write no depth: where they hide 5 % or more of what
is behind them, the motion the game's cloud upscaler gave them is a candidate, near the vessel the camera follows that
vessel's motion is another, and per pixel the one that best takes the 8 pixels around to their colour in the last
frame's image wins. The colour error of that prediction: on cloud pixels in a descent through Earth's clouds 40-80 %
lower in its cloudiest seconds, on a launch seen from the ground 26-39 % lower near the rocket; GPU time the same in
the Mixed Test, 2 % more on that launch.

**Frame interpolation** presents a frame MetalFX makes from the last two scenes and this frame's motion and depth before
each real one the Frame Rate section chooses ([Presentation](#presentation)), at every dynamic resolution level (the
content's depth and motion stretched to the input size: macOS 26's interpolator takes no smaller content). MetalFX makes
it at `frame_interpolation_scale` of each side (no smaller than the motion), from the scenes made that size: its cost
mostly follows its pixels (at a Retina display's 3024x1964 on an M5, 8.4 ms a frame, at 0.75 a side 5.3 ms, at 0.5 2.9
ms). Two passes then make the frame shown: MetalFX's frame scaled to the drawable, this frame's UI (where the frame as
shown differs from its scene) sharp at any size, and this frame where either frame's reactive mask marks smoke and
flames, or where the motion leaves what changed unexplained: this frame's colour outside the last frame's 3x3 around
where the motion puts the pixel, in at least a few of the 3x3 motion pixels around (a lone one is foliage sparkling).
MetalFX takes one motion per pixel and no reactive mask, so where smoke crosses moving ground its own frame tears the
smoke's edges, and it mangles what moves without motion vectors of its own (the launch tower's arms). In a rocket's
close-up launch 0.05 % of the frame's pixels are outside both real frames' colours, against 0.19 % in MetalFX's own (the
worst 64-pixel block 12 % against 28 %), with 1-5 % held. All in, the GPU time a game frame grows by 9.4 ms at the full
size, 6.5 ms at 0.75 and 3.8 ms at 0.5 (Balanced, the kitten view).

**The cockpit's ray-traced lighting.** `vkCmdRayHistoryKSA` gives the cockpit's ray-traced lighting images (direct
light, indirect light, reflections) a history of their own, after the game has smoothed them: each is blended with its
last frames (8, 16 and 8 at most), reprojected with the same motion, where the prepass's normal and distance match and
within the spread of the pixels around it, so that MetalFX gets steady lighting instead of a new pattern every jittered
frame (in a still cockpit, the frame-to-frame change of a crop around the sunlit wall 1.21 -> 0.65; 0.1-0.2 ms on an
M5). It runs in the driver's own encoder ordering, as a compute pass after a barrier from everything before.

### The complete mapping

| Vulkan | Metal |
|---|---|
| Instance, physical device, device | one `MTLDevice` |
| Queues | family 0 does everything, family 1 only transfers (KSA streams textures on it); one `MTLCommandQueue` each |
| `VkDeviceMemory` | placement `MTLHeap` plus a whole-heap `MTLBuffer` (type 0 private, types 1-2 shared and mapped); all heaps in one `MTLResidencySet` |
| `VkBuffer` | an offset into the whole-heap buffer |
| `VkImage` | `MTLTexture` placed in the heap; those read at scattered positions (upload-only, 3D, square power-of-two 2D storage of 64 to 256) without lossless compression (`skip_gpu_texture_compression`) |
| Descriptor set | Metal 3 argument buffer: each binding owns consecutive 8-byte slots (GPU address or resource ID); a trailing slot points at a table of buffer sizes |
| Dynamic offsets | the set is copied into a per-command-buffer ring with the offsets added (so is a set holding a dynamic image's texture, with the frame's level's textures: `dynamic_resolution`) |
| Push constants | `set*Bytes` at buffer index 10 |
| Shader module, pipeline | SPIR-V -> MSL with SPIRV-Cross per pipeline, `newLibraryWithSource`, compiled on worker threads |
| Command buffer | `MTLCommandBuffer`, encoded while recording |
| Barriers | a queue barrier per encoder, after the stages its classes' sources ran in since the class last waited for them; each class's first encoder in a command buffer waits for all earlier work |
| MSAA resolves | store actions, fragment-stage work: covered by the barriers after the fragment stage |
| Render pass, dynamic rendering | `MTLRenderPassDescriptor` |
| Multiview | one draw per view |
| Tessellation | vertex and control stages as compute kernels into scratch buffers, `drawPatches` with the evaluation shader as post-tessellation vertex function; a passthrough control stage loses its copies, and the evaluation stage reads the vertex kernel's output |
| Acceleration structures, ray query | Metal acceleration structures, each in memory of its own; instances converted on the CPU to indirect instance descriptors |
| Ray tracing pipeline | one compute kernel with ray queries (`rtspirv.cpp`) |
| Triangle fans | a shared (0, i, i+1) index buffer |
| Semaphores | in-order within a queue; `MTLSharedEvent` across queues |
| Fences | signalled from command buffer completion |
| Timestamps | GPU counter samples at encoder boundaries |
| Present wait | the drawables' presented handlers advance the present ID; a wait also ends when the GPU is about to need the next frame |
| Transient attachments | memoryless textures (tile memory only) |
| Swapchain | own textures at the display's pixels, copied into the `CAMetalLayer` drawable at present |
| HDR10 colour space, `vkSetHdrMetadataEXT` | the layer in PQ with EDR and `CAEDRMetadata`, the game's UI brightness at SDR white |
| `vkCmdUpscaleKSA`, `vkCmdUpscaleSnapshotKSA`, `vkCmdMarkUiKSA`, `vkCmdRayHistoryKSA` | the driver's own: MetalFX for the hooks |

Buffer indices per shader stage: 0-9 descriptor sets, 10 push constants, 11 draw index, 12 buffer sizes, 13 view
mask, 14 dynamic offsets, 15 texture swizzles, 16-21 tessellation stage buffers, 22 ray tracing launch size, 30 - n
vertex buffer n.

## Source files

The driver is in folders by layer. Each layer but `setup/`, whose declarations are in `kmtl.h` itself, has a header that
`kmtl.h` includes: a file includes `kmtl.h` and sees every layer's types and the functions the layers call each other by
(named `kmtl*`). The shader rewrites' headers (`translate.h`, `mslpatch.h`, `rtspirv.h`, `tessspirv.h`) and the frame
rate controller's (`framerate.h`) are included only by their callers. A function only the files of one folder share is
in that folder's header too (`compile.h` for the pipelines). `kmtl.h` also has the rules every file follows: how the
driver's own exports are named, what each log level holds, how an entry point starts, how a file keeps its state, the
order the driver's locks are taken in, and what Metal's handlers may do.

| Folder, file | What it holds |
|---|---|
| `kmtl.h` | the core: the rules, logging, the configuration, buffer indices, the dispatchable objects (instance, physical device, queue, device), shared helpers; then the layers' headers |
| `kmtl.mm` | the core's helpers: a hash, files (dump folders, whole reads, atomic writes), a median, MSL compiled from source, compute pipelines and private textures for the driver's own passes |
| `exports.h` | the driver's own API: every export besides Vulkan's, the structs they pass, their C# mirrors |
| `resources/resources.h`, `shaders/shaders.h`, `pipelines/pipelines.h`, `commands/commands.h`, `presentation/presentation.h`, `diagnostics/diagnostics.h` | each layer's types and the functions other layers call |
| `setup/config.mm` | the settings ([Configuration](#configuration), [Test](#test)), read once from their variables (their names and defaults from `port-settings.h`, which the build makes from the settings table), and the log |
| `setup/entry.mm` | the table behind `vkGetInstanceProcAddr` and `vkGetDeviceProcAddr`, `entries.inc`, which the build makes from Vulkan's registry and the driver's sources ([`../../build-tools/entries-generator/`](../../build-tools/entries-generator/)) |
| `setup/aliases.txt` | the aliases the entry table answers for besides those the registry brings ([`../../build-tools/entries-generator/`](../../build-tools/entries-generator/)) |
| `setup/instance.mm` | instance, physical device queries, features and limits, the extensions advertised |
| `setup/device.mm` | device and queues, residency, fences and semaphores, submission |
| `resources/memory.mm` | device memory, buffers, buffer views |
| `resources/images.mm` | images, image views, samplers |
| `resources/queries.mm` | query pools, pipeline caches, debug names |
| `resources/format.mm` | Vulkan formats to Metal pixel and vertex formats |
| `resources/descriptor.mm` | descriptor sets as argument buffers, pipeline layouts |
| `resources/accel.mm` | acceleration structures for ray queries |
| `resources/dynamicresolution.mm` | dynamic resolution (`dynamic_resolution`; `dynamic_level`, an experiment): the images of the main view's size and its fractions, a texture per level in the same memory, the level's changes |
| `shaders/modules.mm` | shader modules |
| `shaders/mslpatch.cpp`, `mslpatch.h` | text rewrites of translated MSL: uniform structs read in place, early fragment tests, an override's specialization values, intersectors; a struct's fields (tessellation); the translation's own edits (multiview's layer, arrays of acceleration structures, writes to 16-bit float images rounded to nearest: Apple GPUs round them toward zero, which darkens a history kept frame after frame) |
| `shaders/translate.mm`, `translate.h` | a shader stage's translation from SPIR-V to MSL |
| `shaders/shadercache.mm` | the translation cache on disk and the background compile |
| `shaders/corpus.mm` | the shader corpus (`shader_corpus`): translations recorded for the tests |
| `shaders/tessspirv.cpp`, `rtspirv.cpp`, their headers, `spvmodule.h` | the SPIR-V rewrites behind passthrough tessellation and ray tracing as compute kernels; a SPIR-V module as a list of instructions, for them |
| `pipelines/compile.mm`, `compile.h` | a stage made ready: translated or from the cache, overridden, its MSL rewritten and compiled, on the pipeline workers |
| `pipelines/pipelines.mm` | render passes, framebuffers, graphics and compute pipelines |
| `pipelines/rtpipeline.mm` | ray tracing pipelines rewritten as compute kernels |
| `commands/encoders.mm` | encoder ordering, the upload ring, the encoders, command pools and buffers |
| `commands/state.mm` | the state set between draws, and its flush before a draw or dispatch |
| `commands/draws.mm` | draws and dispatches, tessellated draws |
| `commands/passes.mm` | barriers, render passes and dynamic rendering |
| `commands/transfers.mm` | copies, blits, fills, clears, updates, debug labels |
| `commands/timestamps.mm` | timestamp queries: their sample buffers, the tiny encoders whose end each one is, a render pass split for them |
| `commands/accelbuild.mm` | acceleration structure builds |
| `commands/internal.mm` | the driver's own shaders: buffer fills, scaled blits, tessellation helpers |
| `presentation/surface.mm` | surfaces: presentation support, extent and capabilities, formats (HDR10 with EDR), present modes |
| `presentation/swapchain.mm` | swapchains and the present: frame interpolation's frame first, the image into a drawable |
| `presentation/pacing.mm` | present pacing: Steady Frame Rate's cadence and steps, the present wait, late frame start, latency |
| `presentation/hdr.mm` | HDR output: the layer in HDR10 with EDR, its metadata, the game's brightness settings |
| `presentation/frametime.mm` | the frames' timing: presents counted, the GPU's busy time, what the display showed |
| `presentation/upscale.mm` | MetalFX: upscaling, motion vectors, the scene's snapshots; the barriers MetalFX's passes share |
| `presentation/interpolate.mm` | MetalFX: frame interpolation at present, the scene before the UI (`vkCmdMarkUiKSA`) |
| `presentation/rayhistory.mm` | MetalFX: the cockpit's ray-traced lighting with a history of its own |
| `presentation/gpuclock.mm` | the GPU's clock from IOReport, for the frame rate's GPU times under paced frames |
| `presentation/framerate.mm`, `framerate.h` | the Frame Rate section's controller: Steady Frame Rate's rate steps (`lower_rate_under_heavy_load`), dynamic resolution's level and frame interpolation each frame; its choice (`KFrameRateController`, which the tests run too) apart from the driver around it |
| `diagnostics/instruments.mm` | what is measured at each present: frame log, screenshots, exits, the benchmark's interface, frame captures, signposts |
| `diagnostics/drain.mm` | the benchmark's drain: what is measured, as records for its run's store |
| `diagnostics/passdump.mm` | one frame's images, pass by pass (`ksaMtlPassDump`) |
| `diagnostics/dispatchcapture.mm` | one frame's dispatches of chosen compute pipelines, raw, to run them again outside the game (`dispatch_capture`, `ksaMtlDispatchCapture`) |
| `diagnostics/watch.mm` | the watch (`watch`): a look at the presented image now and then, a pass dump of a broken one |
| `diagnostics/zones.mm` | the game's GPU profiler: how its timestamps are answered, encoders named after its zones |
| `tests/` | the tests that run without the game |
| `CMakeLists.txt`, `exports.txt` | the build: sources, flags, and the symbols the library exports |

## Not implemented

KSA doesn't use these, so the driver doesn't implement them:

- render passes with more than one subpass, `vkCmdClearAttachments` and `vkCmdResolveImage`;
- secondary command buffers, and a command buffer submitted again without recording it again;
- indexed triangle fans, 8-bit indices, non-indexed indirect tessellated draws, indirect draws that read their count
  from a buffer (`drawIndirectCount`), and culling both faces;
- query pools other than timestamps;
- any-hit shaders (the instances must be opaque), hit and miss shaders that trace rays or call callables, and
  acceleration structure geometry other than triangles;
- shader modules passed inline to a pipeline;
- writable multisample storage images (not reported as supported, so the game uses its fallback).

## Configuration

The driver takes its settings from environment variables, which the hooks' loader sets from the port settings ([The Mac
Port tab](../../../README.md#the-mac-port-tab)): each setting below is a line of `port-settings.toml`
([`../../shared/settings/port-settings.txt`](../../shared/settings/port-settings.txt)). Some of the switches are rows of
the tab's Frame Rate, Extra Performance, Optimizations and GPU Features sections; the other switches and the debugging
settings ([Test](#test)) are in the file's own sections, Troubleshooting, Diagnostics and Experiments. A setting's
variable is `KSA_MTL_` and its key in capitals, with 0 for off and 1 for on. A variable can also be set where the app's
executable starts, from Terminal, where its output stays visible; it then wins over the file:

```bash
KSA_MTL_TESSELLATION=0 ~/Applications/"Kitten Space Agency.app"/Contents/MacOS/KSA
```

These switches turn a feature off or change a default, to work around a problem or to find out what causes it:

| Setting | Effect |
|---|---|
| `tessellation` | off: hide tessellation from the game; it draws terrain and ocean without it |
| `ray_queries` | off: hide ray queries and ray tracing; the game places clutter without them, and ray tracing inside the cockpit (IVA) is unavailable |
| `ray_tracing` | off: hide only ray tracing pipelines (the cockpit's ray tracing) |
| `background_shader_compiling` | off: compile pipelines on the game's thread, when the game creates them |
| `shader_cache` | off: don't use the shader cache on disk |
| `strict_sync` | on: run all GPU work strictly in order; slower, but rules out synchronization bugs |
| `precise_math` | on: compile shaders without fast math; rules out precision problems |
| `shader_constant_memory` | off: shaders read their resources from device memory instead of constant memory; a bit slower, try it when a shader fails to compile |
| `in_place_shader_parameters` | off: helper functions get their own copy of each uniform struct they take, as SPIRV-Cross writes it ([Shaders](#shaders)); slower in the smoke raymarch, try it when a shader looks wrong |
| `skip_gpu_texture_compression` | off: textures read at scattered positions (those the game only uploads and samples, 3D images, square power-of-two storage images of 64 to 256 such as the ocean's waves) are lossless-compressed, as Metal does by default; about 2-4 % slower over terrain, up to 10 % over clouds and the sea, try it when the terrain, clouds, smoke or the sea look wrong |
| `iva_ray_search` | off: the cockpit's ray tracing finds each hit with a ray query, as SPIRV-Cross writes it, instead of Metal's intersector ([Ray tracing](#ray-tracing)); slower in the cockpit, try it when the cockpit looks wrong |
| `dedicated_large_buffers` | off: buffers of 4 MB or more share Vulkan Memory Allocator's blocks (up to 256 MB) like smaller ones, so memory the game frees stays in its block (the Planetary Tour: the same on Earth, 0.05-0.34 GB more from the Moon on); try it when something looks wrong |
| `skip_shadows_on_unlit_sides` | off: the port's shader edits that skip shadows where there is no light ([Shaders](#shaders)) look them up everywhere, as the game does; slower, try it when a shadow looks wrong |
| `shared_shadow_samples` | off: every pixel filters the terrain's sun shadow with all its samples, as the game does, instead of sharing them with its 2x2 quad ([Shaders](#shaders)); slower, try it when a shadow on the ground looks wrong |
| `early_fragment_tests` | off: no second state that tests depth first for pipelines whose fragment shader stores to an image ([Shaders](#shaders)): the hooks' Skip Hidden Vessel Parts has nothing to switch to |
| `texture_budget_mb` | the GPU memory budget in MB reported to the game, which sizes its texture streaming from it (0, the default: what Metal recommends for this Mac) |
| `simpler_light_under_clouds` | on: Simpler Light Under Clouds, the clouds' light on the ground, the sea and vessels read with one trilinear lookup a volume instead of the game's tricubic filter ([Shaders](#shaders)) |
| `simpler_distant_clutter` | on: Simpler Distant Clutter, the ground clutter's mesh levels picked by half their size on screen, the switch to the trees' cards as the game's ([Shaders](#shaders)) |
| `frame_interpolation` | on, with `steady_frame_rate` at 60 and MetalFX Temporal: Interpolate Above the Limit, a frame in between while the frames leave room for it ([Presentation](#presentation), [MetalFX](#metalfx)) |
| `frame_interpolation_scale` | `0.5` (the default) to `1`: the interpolated frame's size as a share of each side of the drawable ([MetalFX](#metalfx)) |
| `hdr_output` | off: offer the game no HDR output ([HDR](#hdr)): its HDR settings (Display) stay hidden |
| `vsync_pacing` | off: with Vsync, the game's wait for an earlier frame ends only when the display shows it ([Presentation](#presentation)); in a window, frames that take less than about 23 ms on the GPU then run slower |
| `steady_frame_rate` | `30`, `40` or `60`, with Vsync: each game frame shown at least that rate's whole refreshes of the display the window is on after the one before, never faster (40 is 30 at 60 Hz; an even count with frame interpolation; one refresh is Vsync's own, unpaced), set again when the window moves to another display; at 40 fps or less with two drawables instead of three, one frame less latency (three with frame interpolation) ([Presentation](#presentation)) |
| `dynamic_resolution` | on, with MetalFX (`upscaling`) and `steady_frame_rate`: the main view drawn at a level of its render size each frame, the highest expected to stay under 90 % of the rate's frame time on the GPU (`presentation/framerate.mm` picks it, `resources/dynamicresolution.mm` draws at it; GPU times at the full clock: `presentation/gpuclock.mm`) |
| `lower_rate_under_heavy_load` | off, with `steady_frame_rate`: the rate stays, instead of the next slower one when even the lowest level (the full size, without `dynamic_resolution` or room below it) can't hold it, and the faster one back when the lowest is expected to |

## Build

Building needs the tools in the main README's [Building](../../../README.md#building). From the
repository's folder:

```bash
./build.sh --install
```

That builds the port folder (`dist/ksa-macos-port/`) and puts its files into the installed app. The driver is a target
of the CMake project: [`CMakeLists.txt`](CMakeLists.txt) in this folder lists its sources and flags, and
`cmake/dependencies.cmake` pins Vulkan-Headers, SPIRV-Cross and SPIRV-Tools; the last two are built once as static
libraries and linked in. The library goes to `deps/build/natives/libvulkan.1.dylib`, and a change recompiles only the
files it affects, including after a dependency's update. `KSA_MTL_OPT=-O0 ./build.sh` changes the optimization level
(default `-O2`). To build the driver alone, after a first `build.sh`: `cmake --build --preset default --target
ksa-metal`.

Editors find the compiler flags in `compile_commands.json` at the repository's root, which `build.sh` links to
CMake's.

## Test

Four tests run without the game ([`tests/`](tests/)). `build.sh` runs three of them after every build: the smoke test, a
fill and a copy on the GPU through the driver alone, the tests of the MSL rewrites, and the frame rate controller's,
which runs it on scenes of its own frame times. The shader corpus test translates and compiles again every shader the
game had the driver translate in a recorded run, and fails when a translation changed or doesn't compile: run it before
and after a change to the translation or the pipelines.

To see what a change does across the game, run the [benchmark](../benchmark/README.md) before and after it
(`dist/ksa-macos-port/benchmark.sh`): `check` is the quick way, the Mixed Test compared with a baseline, screenshots as
well as numbers; `measure` gives the numbers to judge it by. To look at one place, play only that place (`--fast
jupiter2`) or stay there with `investigate hold jupiter2`. The game gets its variables from the command, so
`MTL_SHADER_VALIDATION=1 ./benchmark.sh investigate hold jupiter2` works too.

For a problem the tests don't reach, reproduce it in a save and start the app's executable from Terminal with the
debugging settings' variables, as with the [switches](#configuration). For example, to save two screenshots and quit:

```bash
mkdir -p /tmp/ksa-shots
KSA_MTL_SHOTS=300,3000 KSA_MTL_SHOT_DIR=/tmp/ksa-shots KSA_MTL_EXIT_AFTER_SHOTS=1 \
  ~/Applications/"Kitten Space Agency.app"/Contents/MacOS/KSA
```

Either way, `MTL_SHADER_VALIDATION=1` and `dump_msl` show which shader misbehaves and what Metal source it
became. The ground clutter's shader fixes ([`../changes/fixes/`](../changes/fixes/)) were found this
way.

Vulkan validation layers can't be used, because the driver takes the loader's place. `log` at 1 logs its warnings and
the first call of each Vulkan function, which shows what the game asks for, and `strict_pipelines` returns pipeline
errors to the game instead of skipping the pipeline.

The debugging settings, used the same way:

| Setting | Effect |
|---|---|
| `log` | 0-2, the log's detail: 0 errors and a feature's first notices (default), 1 also warnings and the first call of each function, 2 also object creation |
| `log_file` | a file: write the log there instead of the terminal |
| `strict_pipelines` | on: return pipeline errors to the game, instead of skipping the pipeline and continuing (pipelines then compile on the game's thread, so every error can go back) |
| `dump_msl` | a folder: write every translated shader there, and the errors of those that fail to compile |
| `dump_spv` | a folder: write every shader module the game creates there as `<hash>.spv`, and the modules the driver rewrites for tessellation and ray tracing |
| `shader_corpus` | a folder: record every shader translation's inputs and result there, once each, for the shader corpus test ([`tests/`](tests/)) |
| `dispatch_capture` | `<hash>,...`: the compute shader modules whose dispatches `ksaMtlDispatchCapture` records (the benchmark's `dispatches` trigger action). Their Metal source is kept as compiled; with it unset nothing is kept or watched |
| `shader_overrides` | a folder: use hand-written Metal source in place of a translated shader, `<folder>/<name>.metal`, named as `dump_msl` names them; each use keeps its own specialization values. An override is used as written: the translation's edits (16-bit float writes rounded) are not applied to it |
| `spec` | `<hash>:<id>=<value>,...`: replace a specialization constant of a shader module, whatever the game passes (e.g. fewer iterations of an expensive loop) |
| `cache_dir` | a folder: where the shader cache goes, and the KTX shim's textures (default: `~/Library/Caches/Kitten Space Agency`) |
| `shots` | `<n>,...`: save the presented image as `shot_<n>.png` at these points |
| `shot_unit` | what `shots` counts: `presents` (default), or `frames` or `seconds` from the first in-game frame |
| `shot_dir` | an existing folder: where shots go (default: the current folder) |
| `exit_after` | quit after this many presents |
| `exit_after_s` | quit this many seconds after start |
| `exit_after_shots` | on: quit once the last shot is saved |
| `frames` | a CSV file: per frame, CPU frame time, GPU busy time, draws, dispatches and allocated memory |
| `fx_debug` | on: the upscaled image shows MetalFX's motion vectors instead (red and green: horizontal and vertical, 32 pixels = full; blue: the followed vessel) |
| `fx_shots` | a folder: now and then, a PNG of what MetalFX made, an interpolated frame with the frames around it |
| `latency` | a CSV file: per frame, when it began (when the game's wait for an earlier frame ended), was presented, was done on the GPU and was shown, how long it waited, and whether pacing ended the wait |
| `stalls` | milliseconds: log what blocks the game longer than that: waits for fences, drawables and submits, residency set commits (with what they added), command buffers that started late on the GPU, and allocations of 16 MB or more, each but the commits with the present it falls in |
| `gpu_zones` | on: the game's GPU profiler's zones timed right inside render passes, when the benchmark asks for it (`ksaMtlZoneMode`): a pass splits before the next draw after the profiler's timestamps, and transient attachments get memory of their own, since a split stores and loads them (more memory; times grow a little). The benchmark's `profile` sets it |
| `labels` | on: name every encoder after its pipelines (render pass size, shader hashes), for Instruments, the Metal HUD and Xcode's frame capture; on with `frame_capture` too |
| `frame_capture` | on: Xcode frame captures are allowed (it sets Apple's `MTL_CAPTURE_ENABLED`) |
| `gpu_errors` | on: a failed command buffer logs each encoder's state (completed, faulted, affected, pending); with `labels` the log names them |
| `watch` | a folder: every 31 presents, a look at a sample of the presented image: at 30 % pure white, 99.9 % pure black for a second, or 0.1 % of pure primary colours or green with no red or blue, it saves the image and a pass dump of the next frame there (at most 3, 10 s apart), `watch.txt` says when each fault began and ended, and `watch.csv` has every look's numbers. Only an image after a clean one counts |
| `watch_white` | percent: the white limit of `watch` (30); 0 fires on any image, to test it |
| `dynamic_level` | `<n>`: an experiment, dynamic resolution's lowest level, n 64ths of the render size (16 to 63, not below what MetalFX's temporal scaler reaches), instead of the display's (the lowest from which the temporal scaler alone reaches the display); without a target (`steady_frame_rate`'s, with Vsync), the main view drawn at that level all the time |
| `throttle` | `<hash>:<n>,...`: an experiment, a pipeline whose name holds that shader hash runs only every n-th present (0: never), to see what a shader costs and what it draws |
| `frame_cadence` | `<ms>`: an experiment, each frame shown at least that long after the one before (25: 40 fps at 120 Hz), so the frame rate holds one step; wins over `steady_frame_rate` |
| `drawable_count` | `2` or `3`: an experiment, how many images the window keeps to show; 2 lets fewer frames wait to be shown (latency; 3 with frame interpolation). `0`, the default: 2 at a cadence of 25 ms or more, else 3 |
| `late_frame_start` | `<ms>`: an experiment, with a cadence (in whole refresh intervals; not with frame interpolation) each frame starts as late as still keeps its slot on the display: the game's wait for an earlier frame grows by that much after each frame shown on time and is cut in half after one shown late, so about one frame in (wait / 2) / step misses its slot (lower latency at the same cadence) |

Metal's own tools work too: `MTL_HUD_ENABLED=1` shows Apple's performance overlay, and `MTL_DEBUG_LAYER=1` and
`MTL_SHADER_VALIDATION=1` check API use and catch out-of-bounds memory access in shaders (slow).

The benchmark's director and the hooks talk to the driver through the only functions it exports besides Vulkan's, which
`exports.h` declares with the structs they pass and the C# that imports each (`vkCmd<Name>KSA` records GPU work into a
command buffer, `ksaMtl<Area>` does the rest):

| Function | |
|---|---|
| `ksaMtlFrameStats` | the latest presented frame: the `frames` numbers, thermal state, shaders compiled, memory footprint, drawable size, display interval |
| `ksaMtlDrainOpen`, `ksaMtlDrain`, `ksaMtlDrainDropped`, `ksaMtlDrainClose` | the drain: once a reader opens it with the layout it knows, every present (the `ksaMtlFrameStats` numbers), when each frame began, was presented, finished on the GPU and was shown, each frame's own GPU time when its present's command buffer completed, each wait of at least the reader's threshold (the `stalls` scopes, residency commits, the wait for an earlier present) and each allocation or free of 16 MB or more, as records in a 1 MB ring the reader empties; a record that finds it full is counted and dropped, nothing waits |
| `ksaMtlScreenshot` | a PNG of the next frame |
| `ksaMtlMarker` | begins or ends a signpost interval, one per measured part, under Points of Interest in Instruments |
| `ksaMtlPassDump`, `ksaMtlPassDumpRunning` | the next frame's colour attachments after each draw of a render pass (the first 64, then every 16th) and at its end, the images at the frame's end that it can read, as PNGs (NaN magenta, infinity cyan), and the first 64 KB of the buffers bound for each draw, with their numbers and heap places in `passes.txt`, which says why others are left out; that frame's passes don't overlap, so a clean dump doesn't rule out a missing barrier. The second says whether they are still being written |
| `ksaMtlDispatchCapture`, `ksaMtlDispatchCaptureRunning` | the next frame's dispatches of the pipelines `dispatch_capture` lists, into a folder, to run them again outside the game. Before each one, between full barriers: its push constants and every descriptor set its source reads, slot by slot, each slot resolved to a buffer range, texture or sampler, and their contents raw (a texture's every level and slice); after it, its storage images and buffers again (its result). `d<n>.json` per dispatch (its source `c<hash>.metal`, a module's further specializations `c<hash>_2.metal` and on, in the frame's dispatch order; entry, threadgroups, sets, results, the slots it didn't copy: texel buffers, acceleration structures), `d<n>_set<s>.bin` and `d<n>_push.bin` its sets' and push constants' bytes, `r<k>.bin` per resource and `r<k>_after_d<n>.bin` per result, `capture.json` the resources (a texture's lossless compression too: its reads' speed) and what was left out (past 4 GB, which wait in shared memory until written; formats it can't copy; files it couldn't write). Sampled textures, samplers and uniform buffers are copied once a capture, and again after a captured dispatch writes them. The second says whether its files are still being written |
| `ksaMtlGpuErrors` | how many command buffers failed; after a hang the GPU refuses the process's work, and pass dumps refuse to start |
| `ksaMtlCapture`, `ksaMtlCaptureRunning` | an Xcode GPU frame capture of the next frames (with `MTL_CAPTURE_ENABLED=1`), and whether it is still being written |
| `ksaMtlZoneMode` | how the game's GPU profiler's timestamps are answered: as they come (each one a tiny encoder with counter samples that waits for all the work before it, through a queue barrier; one inside a render pass is taken at the pass's end, so a zone inside a pass reads about 0), labels only (answered at once, no encoder), or split (a render pass splits before the next draw after them; needs `gpu_zones`) |
| `ksaMtlZoneBegin`, `ksaMtlZoneEnd` | a zone of the game's GPU profiler begins or ends in a recording; with `labels`, each encoder is named after the zone its first draw or dispatch ran in |
| `ksaMtlEarlyFragmentTests` | whether draws use the pipelines' states that test depth first ([Shaders](#shaders)); the hooks' Skip Hidden Vessel Parts sets it at the start of a frame |
| `ksaMtlHdrNits` | the game's HDR UI Brightness and HDR Peak Brightness in nits, which HDR output maps to the display ([HDR](#hdr)); the hooks pass them when the game applies its Display settings |
| `ksaMtlMemory` | the bytes the driver holds now: device memory by type (private, shared write-combined, shared cached), then its own (descriptor pool chunks, upload rings) |
| `ksaMtlFrameRateView`, `ksaMtlFrameRateSize`, `ksaMtlFrameRateBeginFrame` | the Frame Rate section's controller (`steady_frame_rate`, `dynamic_resolution`): the main window's swapchain, the main view's size and the display's after each rebuild; the main view's size at the level now; at the start of each frame, the rate's step and the frame's level |
| `ksaMtlDynamicImageSize`, `ksaMtlDynamicSizeAt` | dynamic resolution: an image's size as its texture has it now; a size of the main view's, or a fraction of it, at the level now |
| `vkCmdUpscaleKSA`, `vkCmdUpscaleSnapshotKSA`, `vkCmdMarkUiKSA`, `ksaMtlUpscaleMaxScale` | [MetalFX](#metalfx): the upscale, the scene's copies for the reactive mask and for frame interpolation, how far the temporal scaler scales on this Mac (the Mac Port tab) |
| `vkCmdRayHistoryKSA` | the cockpit's ray-traced lighting with a history of its own ([MetalFX](#metalfx)) |

The benchmark's tools `profile`, `trace`, `capture` and `hud` use them too.
