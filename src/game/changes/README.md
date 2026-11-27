# The changes to the game

Everything the port changes in KSA itself, sorted by what it does for the player. A change is a hook, a class that
KSA Metal Hooks ([`../hooks/`](../hooks/)) apply to the game's C# code in memory when the game starts, a shader edit,
an `.edits` file the port's program ([`../../player/port-cli/`](../../player/port-cli/)) makes in the game's shader
sources when it makes the app, or both: a hook and the edit it needs sit side by side, named alike (`PcssShadows.cs`,
`pcss-shadows.edits`). The changes KSA Metal's driver makes itself are in its README
([`../driver/`](../driver/)).

| Folder | Holds | Without them |
|---|---|---|
| [`fixes/`](fixes/) | what the game needs on the port: bugs fixed, and the port's part of the game (Restart, the documents folder, HDR, windows and UI coordinates); no row in the Mac Port tab | the game breaks: GPU hangs, crashes, clutter corrupted or striped, ring rocks missing, windows and panels misplaced |
| [`optimizations/`](optimizations/) | faster or in less memory: most rows of the tab's Optimizations and Memory, the Memory rows tagged trade-off at a cost | the game's own code and shaders, slower |
| [`features/`](features/) | a player's choice: the rows of Upscaling and Extra Performance, most of Frame Rate and Interface, two of Optimizations (the crew portraits, the SRB flames), the file's Experiments, the Resolution list | the game's own behaviour; with its row off, a feature's edit changes nothing |

The hooks' project compiles every `.cs` here but `port/`, the code the port's program runs to write an edit
([`features/port/BakedMilkyWay.cs`](features/port/BakedMilkyWay.cs)). The port's program takes every `.edits` file, the
folders in the order fixes, features, optimizations, and in a folder the files in the order of their names; an edit that
can't be made (the code around it changed in a KSA update) prints `[WARN]` and leaves the game's code. How a hook finds
what it changes and what happens when a KSA update moved it is in the hooks' README ([The rule every hook
follows](../hooks/README.md#the-rule-every-hook-follows)).

Each chapter below starts with a table of its changes, then has a section for each hook: what the game does, what the
change does about it, and what was measured. [The shader edits' format](#the-shader-edits-format) and [Writing a shader
edit](#writing-a-shader-edit) are at the end.

## Fixes

Always on: no fix has a row in the Mac Port tab.

| Hook | What it fixes |
|---|---|
| [`EngineGlow`](#engineglow) | engines without tanks glowing white-hot |
| [`DescriptorRefresh`](#descriptorrefresh) | every other frame white, about 1 start in 10 |
| [`CascadeCount`](#cascadecount) | the shadow cascade count lost at every Apply |
| [`Restart`](#restart) | Restart starting the game outside the app, without its mod loader |
| [`Hdr`](#hdr) | the HDR brightness settings not reaching the display |
| [`UiViewSize`](#uiviewsize) | panels and mods' overlays sized from the render size |
| [`WindowOrigin`](#windoworigin) | mods' overlays off by the window's position |
| [`ExtraWindows`](#extrawindows) | detached windows behind the game in Fullscreen |
| [`KtxPaths`](#ktxpaths) | texture paths handed to libktx without their ending zero |
| [`Documents`](#documents) | `STARMAP_INSTANCE_PATH` ignored without StarMap |

| Shader edit | What it does |
|---|---|
| [`cloud-edges.edits`](fixes/cloud-edges.edits) | the clouds' upscaler counts a pixel's history only when its last place lies between the outermost pixels' centres: with the camera moving, those pixels start again each frame, a pixel's line flickering along the screen's edges over clouds |
| [`ground-clutter.edits`](fixes/ground-clutter.edits) | two bugs in the ground clutter's shaders: its ecotype block misses a member (corrupted clutter, GPU hangs), and its depth pre-pass and colour pass need `invariant` positions (black stripes) |
| [`light-clusters.edits`](fixes/light-clusters.edits) | a light cluster tile whose depth range comes out inverted loops about 4 billion times: the GPU hangs |
| [`ocean-refraction.edits`](fixes/ocean-refraction.edits) | the ocean's refraction accepts a place where nothing was drawn, and there the image it copies before drawing holds the starfield: shallow water shows a dark band of "deep" sea with stair-stepped edges, and notches beside a vessel |
| [`ring-draw-args.edits`](fixes/ring-draw-args.edits) | the ring rocks' indirect draws never get their first index and vertex offset written: where their buffer's memory held something before, Saturn's rocks are drawn out of range and vanish |

### `EngineGlow`

**File:** [`EngineGlow.cs`](fixes/EngineGlow.cs)

A game bug since KSA 5801: the service modules' service bay (`<Habitat Key="ServiceBay" />` without a storage volume)
holds Food and LiOH moles in containers of no volume, whose `Mole.FilledFraction` is 0/0. `FxTemperature.UpdateModules`
averages every mole's fill for the engines without tanks of their own, and their temperature turns NaN for good: no heat
glow or frost on any platform, and white-hot engines on Apple GPUs, which pass a NaN from the vertex to the fragment
stage as a large positive number. A transpiler on `UpdateModules` reads a container of no volume as empty.

### `DescriptorRefresh`

**File:** [`DescriptorRefresh.cs`](fixes/DescriptorRefresh.cs)

A game bug: renderers rewrite a descriptor when `LastFrameUpdated < DeviceVector.FullLastFrameMoved`, comparing frame
numbers, so a move of the vector or a new buffer for the shared pool after the rewrite in the same frame goes unseen,
and that frame slot keeps an address inside a disposed buffer. The pool grows six times while part thumbnails are
collected: with Loading Screen FPS Cap that is about 21 ms after the glow's first rewrite and the first present about 15
ms after it, so about 1 session in 10 misses it and every other frame comes out white. Postfixes on
`DeviceHostSharedMemory.Resize` and `DeviceVector.Resize` set `FrameAllocated` and `FrameMoved` to a version that rises
with every change.

### `CascadeCount`

**File:** [`CascadeCount.cs`](fixes/CascadeCount.cs)

A game bug since KSA 5909: `GameSettings.GraphicsSettings`' copy constructor leaves out the shadow cascade count (the
start popup's Cascade Count, 3 to 6). The settings window edits a copy and its APPLY makes the copy current and saves
it, so any change applied there, a Mac Port tab preset too, saves the count as 6, which the next start uses.

A postfix on the copy constructor copies it. The window's restart check (`RequiresRestartOnApply`) leaves the count out
too: a postfix asks for the restart when it changes (the Performance preset sets 4), and the Mac Port tab counts the
change as its own pending one (no game tab shows the count). Each postfix is left out once the game's own code reads the
field there (a store alone is the field's initializer, compiled into every constructor), and the hook skips when both
do.

### `Restart`

**File:** [`Restart.cs`](fixes/Restart.cs)

The popup's Restart starts the game's own executable again, in the app the launcher, without the game's arguments or the
mod loader that started it, as a process of the game's, which macOS ends when the game quits if the app was started from
the Finder.

A transpiler replaces that call: it starts the app again through macOS (`open -n`, which hands the app its own
environment: the game's, without what the port settings set, and `KSA_PORT_WAIT`, the game's process id), and the new
launcher waits until this game has quit; a game a mod loader started (Borea's StarMap) comes back through it, with its
arguments. A process the game started itself would not survive: when the app was started from the Finder, macOS ends
what a quitting app leaves running. When `open` fails, the game's own restart runs instead. The new game reads the port
settings as any start does.

Since KSA 5949 the game also restarts itself into another star system when switching to a save's or a joined host's
system won't fit in memory (`SaveSystemRestart.RestartInto`, with `-load <save>` for a save): a transpiler hands that
start to the same path, with the arguments the game made.

### `Hdr`

**File:** [`Hdr.cs`](fixes/Hdr.cs)

The driver shows the game's HDR output with its HDR UI Brightness (Display) at the display's SDR white and tells macOS
its HDR Peak Brightness ([HDR](../driver/README.md#hdr)); the game keeps UI brightness to itself and sends the peak only
when it changes: a postfix on `GameSettings.ApplyTo(GlfwWindow)`, where the game hands its Display settings to its
renderer when it starts and at every Apply, passes `HdrOutput.UiBrightnessNits` and `PeakNits` to the driver
(`ksaMtlHdrNits`), and so does one on `GameSettings.PreviewHdrBrightness`, which sets the sliders' values each frame the
Display settings are open. Without it, the driver takes the game's defaults, 200 and 1000 nits, and the peak the
swapchain was built with.

### `UiViewSize`

**File:** [`UiViewSize.cs`](fixes/UiViewSize.cs)

The main view's size is the render size, smaller than the window below a render scale of 1, while what's drawn on it is
in the window's points: a panel placed from it landed short of the screen's edge, and a mod's overlay sized from it
clipped what it drew. While the frame's UI is drawn, and in mods' code at the frame's end, the size is the window's, for
the game and mods alike; the render passes keep the render size. Code running at other times, such as a mod's patch on
the views' update, sees the render size.

### `WindowOrigin`

**File:** [`WindowOrigin.cs`](fixes/WindowOrigin.cs)

ImGui's coordinates start at the desktop's corner, and a mod that takes them to start at the window's is right only with
the window there: windowed, or on a display left of the main one, its overlay became an OS window of its own and what it
drew was off by the window's position. The desktop now starts at the window's corner, for everything the game and mods
read of windows and displays. Placing the main window itself keeps the real positions; a mod that moves it sets real
positions but can only read relative ones (no listed mod does).

### `ExtraWindows`

**File:** [`ExtraWindows.cs`](fixes/ExtraWindows.cs)

The game's extra windows (detached gauges, pop-outs) are created at macOS's floating level, and GLFW puts a fullscreen
window above that, so a window detached in Fullscreen mode went behind the game. While the main window is at the
floating level or above (Always on Top, Fullscreen), the extra ones are one above it.

### `KtxPaths`

**File:** [`KtxPaths.cs`](fixes/KtxPaths.cs)

A bug in the game's texture library: `Ktx.Loader.LoadFromFile` and `KtxTexture.SaveToFile` hand libktx the file's path
as `Encoding.UTF8.GetBytes(path)`, without the zero that ends a C string, and libktx reads on past the array's end. A
path whose length is a multiple of 8 ends where the next object in the .NET heap begins, and that byte isn't always
zero: the path then names no file (seen as a stray 0x01 after the 56-byte paths of the parts' texture atlases). A
transpiler gives both the same bytes with a zero after them.

### `Documents`

**File:** [`Documents.cs`](fixes/Documents.cs)

`STARMAP_INSTANCE_PATH` moves the game's documents folder, as StarMap does, also without StarMap (the benchmark's runs).

## Optimizations

| Hook | Tab row | What it does |
|---|---|---|
| [`TerrainCache`](#terraincache) | Terrain Cache | skips the terrain's height passes while nothing changed |
| [`OutlineSkip`](#outlineskip) | Skip Unused Outlines | skips the outline pass while no part is selected |
| [`OverlaySkip`](#overlayskip) | Skip Unused Overlays | skips the gizmo pass and its MSAA copy when unused |
| [`HiddenPartsSkip`](#hiddenpartsskip) | Skip Hidden Vessel Parts | tests depth before shading vessels' hidden parts |
| [`OceanBlendingSkip`](#oceanblendingskip) | Skip Unused Ocean Blending | draws the ocean without blending below 9 km |
| [`IdleThreadSleep`](#idlethreadsleep) | Idle Thread Sleep | lets idle job workers sleep after 0.25 ms |
| [`LoadingScreenCap`](#loadingscreencap) | Loading Screen FPS Cap | draws the loading screen at most every 33 ms |
| [`TexturesOnce`](#texturesonce) | Load Textures Once | binds one GPU image for a file named twice |
| [`FarTextures`](#fartextures) | Unload Far Textures | frees the images of worlds far from the camera |
| [`FreedMemory`](#freedmemory) | Release Freed Memory | compacts the .NET heap once the game has loaded |
| [`SoundsOnDisk`](#soundsondisk) | Sounds Kept on Disk | plays decoded sounds from files in the cache folder |

| Shader edit | What it does |
|---|---|
| [`cloud-noise.edits`](#cloud-noiseedits) | the clouds' noise: the same image, fewer lookups |
| [`terrain-cache.edits`](optimizations/terrain-cache.edits) | a build of the terrain's finalize pass that keeps the vertex colours as they are, which Terrain Cache binds when it reuses them |
| [`unlit-shadows.edits`](#unlit-shadowsedits) | Skip Shadows on Unlit Sides and Shared Shadow Samples, which the driver turns off with `skip_shadows_on_unlit_sides` and `shared_shadow_samples` |

### `TerrainCache`

**Row:** Terrain Cache (`terrain_cache`) · **File:** [`TerrainCache.cs`](optimizations/TerrainCache.cs)

A prefix on `PlanetRenderer.GenerateMeshData` compares the inputs of the terrain's height passes (body, mesh level of
detail, snapped texture rotation, height buffer) with those the frame slot's buffer was last computed for; a transpiler
routes the two dispatches of those passes through a check that skips them when nothing changed.

The key also holds the streamed height and normal maps' content versions, the two maps these passes sample, which change
when the streamer publishes or frees detail (since KSA 5949, on a live budget, also while the game plays); the passes
run every 2 s anyway, a safety net. The normals pass is skipped too while the mesh's rotation has turned less than 1e-4
rad (its normals don't depend on where the camera is).

The finalize pass turns the modifiers' vertex colours into straight colours in place: on a skip it is bound as built
with `PORT_TERRAIN_CACHE_HIT` ([`terrain-cache.edits`](optimizations/terrain-cache.edits)), which leaves them as they
are; without that edit the hook fails (run again, the game's would divide them once more each frame: the Moon's ground
went white).

### `OutlineSkip`

**Row:** Skip Unused Outlines (`skip_unused_outlines`) · **File:** [`OutlineSkip.cs`](optimizations/OutlineSkip.cs)

`Part.Selected`'s setter counts the selected parts; `PartSelectedRenderer.Run` returns early while there are none (only
selected parts mark the image it outlines).

### `OverlaySkip`

**Row:** Skip Unused Overlays (`skip_unused_overlays`) · **File:** [`OverlaySkip.cs`](optimizations/OverlaySkip.cs)

Every frame, after the bloom, `GizmoPass.Run` clears an image of its own and blends it over the whole view, twice, also
without gizmos; with MSAA, `SingleToMultisamplePass` first copies the main view into its multisampled image for the
orbit lines and gizmos, and `ResolveAttachments` resolves it back after them.

A prefix returns from `GizmoPass.Run` while no gizmo has instances; in the main view without orbit lines either, a
prefix skips the copy, and the resolve after it runs with the target's colour hidden, so it resolves depth only (the
copy gave every sample the view's own value). Other views keep both: they draw their translucent meshes in between. Same
image; with MSAA x2 about 0.2-0.5 ms less GPU time a frame on an M5.

### `HiddenPartsSkip`

**Row:** Skip Hidden Vessel Parts (`skip_hidden_vessel_parts`) · **File:**
[`HiddenPartsSkip.cs`](optimizations/HiddenPartsSkip.cs)

The vessels' shaders mark selected parts in the selection outline's mask, a store from the fragment shader, so they run
before the depth test and shade every hidden fragment too. The driver keeps a second state of such pipelines that tests
depth first ([the driver](../driver/README.md#shaders)); prefixes on `Program.RenderGame` and `RenderEditor` have the
frame drawn with it while no part is selected (counted in `Part.Selected`'s setter), when the stores never run. Same
image; on an M5 at the game's own settings the cockpit about 11 % less GPU time a frame.

### `OceanBlendingSkip`

**Row:** Skip Unused Ocean Blending (`skip_unused_ocean_blending`) · **File:**
[`OceanBlendingSkip.cs`](optimizations/OceanBlendingSkip.cs)

The ocean blends into the image behind it with its alpha, which its shader writes as 0 unless the shore filter fades the
ocean out, above 10 km only. Postfixes on `OceanRenderer.Build` and `DestroyFrameResources` make and free twins of the
two solid ocean pipelines without blending (the game's own `CreateOceanPipeline`); a prefix on `PerformRendering` checks
the camera's altitude over the ocean, and a transpiler routes its two pipeline loads to the twins below 9 km. Same
image; at sea level with MSAA about 10 % less GPU time on an M5 (no read of what is behind, hidden-surface removal for
the overlapping waves). It checks the shader lines it rests on and skips when they changed.

### `IdleThreadSleep`

**Row:** Idle Thread Sleep (`idle_thread_sleep`) · **File:** [`IdleThreadSleep.cs`](optimizations/IdleThreadSleep.cs)

The game sets its job pools' park timeout to half the frame time every frame, so idle workers spin about 1.5 cores
between jobs; `DynamicWorkerPool.SetParkTimeout` is capped at 0.25 ms, after which a worker sleeps until work arrives.

### `LoadingScreenCap`

**Row:** Loading Screen FPS Cap (`loading_screen_fps_cap`) · **File:**
[`LoadingScreenCap.cs`](optimizations/LoadingScreenCap.cs)

While the game loads, `Loading.OnFrame` draws the loading screen after every step it reports (`Loading.Task`,
`Loading.State`), and each frame waits for the display (the previous present, then a drawable): with Vsync, steps
shorter than a refresh wait for one each. A prefix lets the main thread's frames through at most every 33 ms and returns
at once in between (a new `Loading.State` label always draws; other threads' calls go to the game, which ignores them);
the game loads in 9 s instead of 11 on an M5.

### `TexturesOnce`

**Row:** Load Textures Once (`load_textures_once`) · **File:** [`TexturesOnce.cs`](optimizations/TexturesOnce.cs)

`TextureReference.Bind` makes a GPU image for each texture the game's files name, and some files are named more than
once under other ids: the Moon's rock material also as Saturn's ring rocks, the ground textures of the Moon, Mars's snow
and Pan's ice also as particles and frost.

A prefix gives a texture of a file already bound, with the same size cap (a cap at least the file's size counts as none)
and the same manifest, that texture's image, view and bindless slot instead of a new image, and a prefix on
`TextureReference.Dispose` frees them once at exit. The first bind of a file holds a lock that later ones of it wait for
(binding runs on worker threads).

Height maps (`HeightReference`) and the maps the celestial streamer makes keep their own. With a Terrain texture cap
below the rocks' 4096, the Moon's rocks are a smaller image than the rings' and both stay.

### `FarTextures`

**Row:** Unload Far Textures (`unload_far_textures`) · **File:** [`FarTextures.cs`](optimizations/FarTextures.cs)

The game keeps every texture's image from load on, while much of a world's is read only near it: its biome maps, ground
materials and clutter materials while it is a view's nearby body, its volumetric clouds below their orbit transition
(Jupiter 9,000 km), its ring rocks within 20 km of the ring.

A prefix on `PlanetMeshLibrary.GenerateInUse` lets go of these images for every body but the home body when the system
loads, before its terrain, render data and planet renderer allocate and take their memory (an image freed later leaves
its memory in the driver's blocks). A texture's bindless slot and fields then point at the game's empty texture of the
same kind; a biome map's view is also written again in the body's `TextureSet` and each view's `MeshSets`.

A postfix on `Program.OnFrameCelestials` makes an image again on a worker thread, as `TextureReference.Bind` makes it,
when one of its bodies is within 200,000 km of a view's camera, and lets it go when all have been farther than 300,000
km for 5 s; a prefix on `PlanetRenderer.OnPreRender` waits for those within 100,000 km (a jump: the uploads begin at the
frame's start).

A slot is let go only when every texture bound to it is such a texture and none is also elsewhere in a body's template
(the home body's, the 2D cloud layers, the distant spheres' maps, the ring's own), so what particles and frost use
stays.

Since KSA 5949 the game can switch systems while it runs (`Program.SwapSystem`), disposing the planet renderer and the
bodies' render data before the new system loads: the old system's images are made again then without writing those sets,
and a prefix on `Program.Dispose`, not the first texture freed, marks the exit (the switch frees the streamer's
textures).

### `FreedMemory`

**Row:** Release Freed Memory (`release_freed_memory`) · **File:** [`FreedMemory.cs`](optimizations/FreedMemory.cs)

Loading leaves holes in the .NET heap where its temporary data was, and the background collections that run while the
game plays sweep them without moving objects, so they stay committed for the session (Sol: 250-300 MB of a 550 MB heap).
A postfix on `Program`'s constructor, the end of the game's load (the loading screen still shows), and one on
`UncompressedSave.ApplyLoaded`, a saved game's (since KSA 5949 the load itself: at once, or a frame later after
switching to the save's system), run one blocking collection that compacts the heap, the large object heap too: 20-300
ms. The launcher sets the row's other half ([`../launcher/`](../launcher/)).

### `SoundsOnDisk`

**Row:** Sounds Kept on Disk (`sounds_kept_on_disk`) · **File:** [`SoundsOnDisk.cs`](optimizations/SoundsOnDisk.cs)

The sounds the game doesn't stream from disk (`GameAudio.CreateFmodSound`) are FMOD samples: FMOD decodes each file into
PCM in memory of its own for the session (the engines', the wind's and the interior's loops, Ogg Vorbis at about ten
times their size). A prefix decodes such a sound once as the game does, writes its PCM to a copy in KSA Metal's cache
folder (`sounds/`, named after the file's path, size and date and FMOD's version), and creates the sound from that copy
mapped from its file (`Mode.OpenMemoryPoint` and `OpenRaw`, with its format, channels and rate), so FMOD plays the same
samples in place and macOS can let go of the pages. Later starts map the copy without decoding.

### `unlit-shadows.edits`

**Rows:** Skip Shadows on Unlit Sides (`skip_shadows_on_unlit_sides`), Shared Shadow Samples (`shared_shadow_samples`)
· **File:** [`unlit-shadows.edits`](optimizations/unlit-shadows.edits)

**Shadows skipped where there is no light.** The terrain's, the vessels' and the kitten's shaders multiply the sun's
light by its soft shadows (32 shadow-map taps a pixel) also where that light is already zero, on every surface turned
away from the sun; the cockpit's ray tracing likewise traces a shadow ray towards a light from surfaces it doesn't
light. The grass and the buildings multiply all their shadows with the planet's own, so at night they count for
nothing, and the grass's soft shadows also in a mountain's shadow. The terrain also looks up its own sun shadow, the
clouds' and the trails' shadows where its light is zero, and the ocean its cloud shadows at night; and where the
terrain lies in the planet's own shadow with no lamps around, its whole colour is zero, so it is drawn black without
its textures. The godrays' march through the air, which the clouds run too, looks up the terrain's, the trails' and the
clouds' shadows at every step, also where no sunlight reaches it.

Each edit looks the shadow up only where there is light, with the same image. The terrain's own sun shadow and its
textures take derivatives, so they are skipped only where a whole 2x2 quad of pixels is unlit; the other shadows per
pixel. On an M5 at the game's own settings, GPU time a frame:

- the soft shadows' edit: the cockpit from 44 ms to 24; the grass's, a view of grass at night from 33.5 ms to 28;
- the shadow rays' edit, with IVA Ray Tracing on: the cockpit from 36 ms to 34.5;
- the terrain's, in a view across the terminator, from 22.9 ms to 22.0; the ocean's, at sea at night, from 20.5 ms to
  19.9; a view of the night side from orbit from 11.9 ms to 10.7;
- the godrays', at sea at night, from 19.9 ms to 18.8;
- the grass's and the buildings' other shadows at night: a view of grass from 26.5 ms to 24.9, one of the launch pad
  from 23.3 ms to 22.4.

All of them test a specialization constant the edits declare, `PORT_SKIP_UNLIT_SHADOWS`, which the driver sets to
false with `skip_shadows_on_unlit_sides` off ([the driver](../driver/README.md#shaders)).

**Shared shadow samples.** The terrain's sun shadow map is filtered with 16 to 32 samples (PCSS) or a PCF kernel for
every pixel of the terrain and the grass, though its texels are metres wide. With the edits' shared samples, the pixels
of a 2x2 quad share them: each takes every fourth and the quad sums (copies of the game's filters, held to the game's
by a check), a 2-pixel blur of a shadow metres wide. On an M5 near the ground (the Tour's earth6, two games a side) the
game's own settings take 1.1 ms less of 32.8, the Quality preset 1.1 of 29.8, Balanced 0.5 of 20.6; the Mixed Test's
shots are the same, and still shots of the Tour's Earth move as between two runs of the game's own. Its constant
is `PORT_SHARED_SHADOW_TAPS`, false with `shared_shadow_samples` off.

### `cloud-noise.edits`

**Row:** none (always on) · **File:** [`cloud-noise.edits`](optimizations/cloud-noise.edits)

Two edits skip work that changes nothing, with the same image. The clouds' noise blends three lookups of a 3D texture
at every sample, weighted by where the sample lies in a triangle grid, and near a triangle's edges and corners one or
two of the weights are zero: the first edit skips those lookups. On an M5 at the game's own settings it takes about 5 %
off views over the sea and of the rocket's liftoff.

The second skips that noise deep inside a cloud, where the step that carves the cloud's edges with it gives its largest
value whatever the noise is; the samples the clouds' lighting takes towards the sun often lie there. It takes another
4-7 % off the same views.

## Features

| Hook | Tab row | What it does |
|---|---|---|
| [`PcssShadows`](#pcssshadows) | Simpler PCSS Shadows | ends the soft shadows' blocker search at 32 texels |
| [`BakedMilkyWay`](#bakedmilkyway) | Baked Milky Way | reads the Milky Way's dust clouds from a baked strip |
| [`TumblingPhysics`](#tumblingphysics) | Lighter Tumbling Physics | takes longer physics steps for spinning vehicles |
| [`CloudSteps`](#cloudsteps) | Fewer Cloud Steps | takes 1.5 times larger steps through nearby clouds |
| [`CloudLightSamples`](#cloudlightsamples) | Fewer Cloud Light Samples | takes one light sample at each cloud step |
| [`SmokeSteps`](#smokesteps) | Fewer Smoke Steps | takes larger steps through smoke and explosion gas |
| [`CloudShadows`](#cloudshadows) | Fewer Cloud Shadow Updates | refreshes a quarter of the cloud shadow slices a frame |
| [`DebrisSettle`](#debrissettle) | Debris Settles in Warp | settles pieces nobody flies, which hold warp back |
| [`SkyLighting`](#skylighting) | Fewer Sky Lighting Updates | filters the sky's light every fourth frame |
| [`WarpCloudShadows`](#warpcloudshadows) | Lighter Warp Cloud Shadows | skips the full cloud shadow rebuilds of high warp |
| [`CrewPortraits`](#crewportraits) | Skip Hidden Crew Portraits, Crew Portraits at 15 FPS | draws the crew's faces only while shown, or at 15 FPS |
| [`TrailCaches`](#trailcaches) | none (the experiment `trail_caches`) | sets the smoke's volume cache budgets |
| [`PlumeShadows`](#plumeshadows) | Lighter Plume Shadows | draws fewer, smaller shadow cascades for smoke trails |
| [`SrbFlames`](#srbflames) | Smoother SRB Flames | moves SRB flames with their vessel, for the upscaler |
| [`RenderScale`](#renderscale) | MetalFX, Render Scale, Skip Game Anti-Aliasing, Steady Frame Rate, Dynamic Resolution | renders the main view smaller and scales it up |
| [`HudFit`](#hudfit) | Fit HUD to Display | sizes the flight HUD by the display, not the window |
| [`NotchFit`](#notchfit) | Fit Below the Notch | keeps the window below the camera notch |
| [`ResolutionList`](#resolutionlist) | none (always on) | lists the Display tab's resolutions in pixels |

| Shader edit | What it does |
|---|---|
| [`baked-milky-way.edits`](features/baked-milky-way.edits) | Baked Milky Way: the dust clouds read from the strip `BakedMilkyWay` fills (with `port/BakedMilkyWay.cs`) |
| [`cloud-light-samples.edits`](features/cloud-light-samples.edits) | Fewer Cloud Light Samples: one light sample where `CloudLightSamples` asks |
| [`pcss-shadows.edits`](features/pcss-shadows.edits) | Simpler PCSS Shadows: the blocker search ends at the limit `PcssShadows` sets |
| [`smoke-steps.edits`](features/smoke-steps.edits) | Fewer Smoke Steps: the smoke's longer step where `SmokeSteps` asks |
| [`srb-flames.edits`](features/srb-flames.edits) | Smoother SRB Flames: a trail segment's motion kept near the eye, where `SrbFlames` gives the hot exhaust its vessel's |
| [`upscale.edits`](features/upscale.edits) | MetalFX Temporal: the cockpit's ray tracing seeded by the jitter's frame, which `Upscale` passes, so its light on the walls doesn't flicker |
| [`window-size.edits`](features/window-size.edits) | the render scale: the sizes that mean pixels on the window use the window's size, which `RenderScale` sets |

The MetalFX entry points are the driver's own ([`../driver/presentation/`](../driver/presentation/): `upscale.mm`,
`interpolate.mm`, `rayhistory.mm`).

### `PcssShadows`

**Row:** Simpler PCSS Shadows (`simpler_pcss_shadows`) · **File:** [`PcssShadows.cs`](features/PcssShadows.cs)

With the game's soft shadows (PCSS), each pixel searches the shadow cascades for blockers
as far as the widest penumbra the sun casts, 1 m: hundreds of texels in the cascades near the camera, 16 taps that miss
the GPU's caches. A prefix on `CascadedShadowMap.UploadCascades` puts a limit of 32 texels in the cascades' spare
`_pad1`, which the port's shader edit ([`pcss-shadows.edits`](features/pcss-shadows.edits)) reads (0: the game's
search).

On an M5 at the Quality preset, with the edit that skips shadows where there is no sunlight already in, it takes about 8
% off the GPU time of grass (fur 32.4 -> 29.7 ms) and 3 % off views with shadows near the camera; the cockpit doesn't
change. A penumbra is about 1/200 of its caster's height, so in the three nearest cascades a shadow cast from more than
about 8, 30 or 85 m above can get a sharper edge; none of the views tried showed a change.

### `BakedMilkyWay`

**Row:** Baked Milky Way (`baked_milky_way`) · **File:** [`BakedMilkyWay.cs`](features/BakedMilkyWay.cs)

`MilkyWay.frag` works out the Milky Way's dust clouds for every pixel of its band from the view direction alone, about
90 lookups of a noise texture each, 1-2 ms of a frame with much sky on an M5 (5-7 at the game's Milky Way Quality
Ultra).

The port's shader edit ([`baked-milky-way.edits`](features/baked-milky-way.edits)) moves the clouds into a function and
writes `BakedMilkyWay.comp` from the same file. A postfix on `MilkyWayRenderer.GenerateNoise` fills an 8192 x 512 strip
of the clouds over the band (8 MB) and puts it in the noise's place, so the game binds it to the shader, which reads the
clouds from it when its texture isn't square; a postfix on `BuildPipeline` fills it again when the quality (the clouds'
octaves) changes.

At the default field of view (50°) on a Retina display a texel of the strip is about 1.7 pixels, and the sky's pixels
change by at most 1 of 255 in the views tried; the clouds are sampled from the strip, so zoomed in or in a larger window
their finest grain can look softer. With the strip, at the Performance and Balanced presets, Milky Way Quality High
costs what Low and Medium do (every view within 0.1 ms; Ultra not measured).

### `TumblingPhysics`

**Row:** Lighter Tumbling Physics (`lighter_tumbling_physics`) · **File:**
[`TumblingPhysics.cs`](features/TumblingPhysics.cs)

`PhysicsStates.ComputeTimestep`'s spin limit, (pi/6)^2 / w^2, gets its square root in free flight, at most 1/60 s and
never shorter than the game's (a vehicle with ground or water contact keeps the game's step: its g-load decides whether
it breaks, and depends on the step), so from about 4 rad/s on a tumble takes steps of up to 30 degrees and not ever
shorter ones down to the 1 ms minimum (the square root alone lets falling pieces pass through the ground), and
`KinematicStates.ClampVelocities`' spin cap goes from 5236 to 200 rad/s. These two and `KinematicStates.UpdateFromBepu`
are inlined, so their callers call changed copies (reverse patches).

With four rockets launched in turn at x32, physics substeps fall from 85,000-310,000 to 36,000-39,000 and the worst
vehicle job from up to 324 ms to 71-76 ms. A rocket spun at 3, 8 or 30 rad/s falls and breaks up on landing as without
it, with no piece through the ground in 24 landings; at 1000 rad/s it loses the spin above the cap at once.

**Pieces in warp:** since KSA 5901 the parts' surface aerodynamics act on every step and barely slow the spin a blast
gives a small piece (100-200 rad/s, in thin air on the way down), so with the square root a bubble still steps every 3-5
ms while such pieces fall. From x8, a piece (as in Debris Settles in Warp) whose spin sets its step, in free flight with
no chute, takes the step it would take without the spin (free flight includes the sea contact the game finds from the
sphere a vehicle could sweep in the bubble's longest step, which in warp reads a piece falling at 4 km/s as in the water
50 km up; in the water the clearance gives none): at most 1 s and a quarter of its clearance at its speed (its height
over the ground or sea less its bounding radius and 50 m).

Transpilers on `PhysicsBubble.FullPhysicsStepUntil`, `PhysicsStates.ComputeAerodynamicLoads` and
`PhysicsBubble.RunUnconstrainedVehicleStep` swap one call each, and three guards keep such steps stable, each found as a
runaway to the spin cap: a bubble whose constraint simulation runs keeps the square root's step (the longer ones crashed
Bepu's island sleeper); on a step that turns a piece more than 1.5 rad, the panels' moment, sampled once a step, keeps
only its part along the angular momentum and against the spin (otherwise a random walk, 110 -> 262 rad/s in dense air);
and after such a step the piece's rotational energy is no higher than before it (long steps drift the attitude, and a
long piece slid onto its minor axis, the same angular momentum at many times the spin).

The Warp Test on an M5, five games a side, both rows on against the square root alone: falling x16 -> about x365,000
(500 game seconds of the part -> about 11 million), debris x260 -> about x340,000; frames over 100 ms in the falling
part 4-8 -> 12-19 a game (its worst 0.1-0.3 -> 0.3-0.5 s), in debris 9-19 -> 6-10; no crash in ten games.

### `CloudSteps`

**Row:** Fewer Cloud Steps (`fewer_cloud_steps`) · **File:** [`CloudSteps.cs`](features/CloudSteps.cs)

`RaymarchCloud.comp` steps through a cloud layer at the layer's step size plus a share of the distance from the camera,
up to its largest step (Earth's lower layer: 70 m + 0.006 x the distance, at most 1.5 km; the upper one 110 m + 0.0044
x, at most 4.5 km).

A postfix on `CloudLayerRenderData.GetStaticLayerDataToWrite` makes the first two 1.5 times as large and keeps the
largest step, so the march takes fewer steps where they stay below it: the lower layer within about 150 km of the
camera, the upper one within about 650 km.

On an M5, two games a side: at the game's own settings a launch 6 % faster, the rocket from above 4 %, Earth's cloud
views 0.5-1.7 ms (the march itself is 4-6 ms of them); at the Balanced preset a launch 4 % and Earth's clouds over the
sea 4 % faster; in still views about 0.6 % of pixels move by more than 8 of 255 against 0.2 % between two runs of the
game's own.

A larger largest step too changed the lower layer seen from orbit and saved nothing there; steps that grow once the ray
has passed most of a cloud, as the game's smoke march does, broke up the march's dither on cloud tops.

### `CloudLightSamples`

**Row:** Fewer Cloud Light Samples (`fewer_cloud_light_samples`) · **File:**
[`CloudLightSamples.cs`](features/CloudLightSamples.cs)

At each step of `RaymarchCloud.comp`'s march through a cloud, `GetDensityToLight` adds up the cloud toward the sun from
the layer's light samples a light step apart (Earth's lower layer 4 over 1.2 km, its upper layer 2 over 1.4 km; the step
shorter near the layer's top), then from the cloud shadow volume, starting one step past the last sample.

A postfix on `CloudLayerRenderData.GetStaticLayerDataToWrite` sets the layer data's spare `padding0` to 1, and the
port's shader edit ([`cloud-light-samples.edits`](features/cloud-light-samples.edits)) then takes one sample at the same
step: the near cloud's own shading and the step before the volume stay, and the cloud the other samples covered comes
from the volume, which is coarser.

On an M5 at the Balanced preset, Earth, five games a side: a launch 5 % faster (1.0 ms), Earth's cloud views 1-4 %
(0.2-0.6 ms), the rocket from above 3 %; the same brightness, the clouds' shading a little softer (from above 13 % of
pixels move by more than 8 of 255, at the pad 1.9 %), and filmed in a descent through the clouds 3.6 % more frames, no
more flicker or grain.

It acts only on layers whose light step is at most 5 km (Earth's 300 and 700 m, Venus' and Titan's 350 m, Mars' dust 3.3
km): Mars' views kept their look, Venus and Titan were not looked at; Jupiter's step is 20 km, the volume took the rest
of its 120 km, and the sunlit sides of its cloud towers went dark.

Fewer samples over the same distance left a longer gap before the volume: brighter, flatter clouds; the volume alone
from the step on, without the sample, saved a little more but lit the small edges of cloud tops.

### `SmokeSteps`

**Row:** Fewer Smoke Steps (`fewer_smoke_steps`) · **File:** [`SmokeSteps.cs`](features/SmokeSteps.cs)

`RaymarchVolumetricTrail.comp` steps through rocket smoke at 0.075 of the plume's radius plus a share of the distance,
and every step in the smoke marches toward the sun for its self-shadow.

A postfix on `VolumetricTrailShadowCascades.Fit`, which takes the frame's trail data by reference before the game writes
it to the GPU, sets its spare `padding0` to 1, and the port's shader edit
([`smoke-steps.edits`](features/smoke-steps.edits)) reads it as `fireLightPadding0` and steps 0.15 of the radius through
trails and 0.1125 through explosion gas instead of 0.075 (the distance's share stays; explosion gas is the march's own
`explosionGas`, and explosions scale the step down by their own factor). Twice the step in explosion gas too broke up a
fireball's skin at 1:1 (yellow fire through a ragged skin).

On an M5, five games a side at the Balanced preset: the explosion 6 % faster and the rocket seen from above 4 %, the
other views within noise; on KSA 5901, 0.1125 everywhere was about 1 ms slower from above and 0.3 ms slower in the
explosion. Still shots of the Mixed Test: the launch's plume moves 1.3-1.7 % of 16 px blocks against its 1 % limit (the
billows' detail), the others the same; filmed in motion at 1:1, the explosion and the rocket from above keep their look
(the game's own upscaler blocks in the trail either way).

### `CloudShadows`

**Row:** Fewer Cloud Shadow Updates (`fewer_cloud_shadow_updates`) · **File:**
[`CloudShadows.cs`](features/CloudShadows.cs)

The slices `CloudShadowVolume.UpdateVolumeDensity` refreshes per frame, 24 and 8, become 6 and 2, and since KSA 5901 a
prefix lets every fourth call of `CloudShadowVolume.UpdateLightingVolumes` through (4 of the cloud lighting volumes' 128
slices a call; a full rebuild always goes through), so the volumes follow the clouds in 128 frames instead of 32: that
pass's 0.44-0.60 ms a frame becomes 0.10-0.15 ms (KSA 5901, Mixed at the game's defaults, the frame 2 % faster in the
kitten and cockpit views, the same image).

Since KSA 5949 the cloud lighting volumes blend each slice's new light into what it held (95 % in 10 s); a transpiler
gives a call that goes through the weight of four in a row (`1 - (1 - w)^4` of `GetLightingBlendWeight`'s `w`), so the
blend keeps the game's 10 s, though each slice comes round 4 times less often. 1 slice every frame saved half as much:
each layer's pass costs mostly how long a texel's rays take.

### `DebrisSettle`

**Row:** Debris Settles in Warp (`debris_settles_in_warp`) · **File:** [`DebrisSettle.cs`](features/DebrisSettle.cs)

Time warp stops at what the slowest physics bubble can do. The rules below act on a piece: what
`PartFailure.IsExpendable` means (nobody flies it, no crew is on it, which also covers spent stages and the parts of a
breakup the game doesn't mark as debris), with no engine firing.

**Settling, x8 or more, in the bubble frame fixed to a body, not in water:** the physics engine sleeps a pile after 255
quiet steps of all its pieces, and a piece asleep on another touches no ground, so `ConstraintSim` makes it Freefall,
which `PhysicsBubble` wakes at once in the air. A postfix on `UpdateSimFromVehicle` gives a piece a sleep energy of 0.5,
not 0.005, after 32 steps; one on `UpdateVehicleFromSim` and `ReadBackFromSim` makes a piece asleep and that slow Landed
if its contacts reach the ground, and from x64 one touching the ground in this step, 6 game seconds after its first
touch (at the first touch whole rockets stay standing), Landed and asleep, unless a camera follows it or a vehicle
somebody flies touches it; a prefix on `DetectStructuralFailure` keeps that stop from reading as an impact.

**At sea, x64 or more:** the game floats a vehicle on rails only once it has stopped on the water
(`PhysicsStates.CanInstantlyFloatOnRails`), and in long steps a piece never does: it skims at hundreds of m/s, dives
under within a step, buoyancy spins it up and its bubble runs in 1 ms steps; a dense piece sinks on through the seabed.
A transpiler on `PhysicsBubble.FullPhysicsStepUntil` swaps that call: at its first touch of the water a piece is
Floating, moved to the depth it floats at, or Bottomed on the seabed if it is denser than the water, the water is too
shallow to float it or it already touches the bottom, asleep, unless a camera follows it or a vehicle somebody flies
touches it. The ground's 6 seconds would be about 6000 such steps: in the Warp Test's falling part, with Lighter
Tumbling Physics' longer steps, 66-73 frames over 100 ms a game, 12-19 with the first touch and the ground step (below).
The stop doesn't read as an impact either, but a piece that hits the water at 200 kPa of dynamic pressure or more still
breaks up.

**Settled pieces:** a prefix on `VehicleUpdateState.SetCurrentOrbit` turns off the terrain search for a piece at rest on
a surface and a postfix marks its one-orbit plan complete.

**Pairs in a bubble:** `ComputeBubbleUnconstrainedTime` holds a bubble to 1/60 s for any pair side by side, even in a
frame's step of an hour; a prefix returns no limit for pieces on rails and Landed vehicles, and from x1024 for any
vehicles on rails.

**Pairs of bubbles:** a prefix on `VehicleUpdateTask.HasValidClearance` answers yes for two bubbles of pieces or of
Landed vehicles, for a piece and anything more than 5 km away, and from 2 s steps for anything more than 50 km away,
without the width of a wide bubble beyond 5 km: the game's check, with long steps, merged every crossing of orbits, the
wider bubble reaching more, until one frame had hundreds of vehicles over 800 km in one bubble (stalls of 25-50 s).

**Falling pieces, x8 or more:** the game steps a vehicle in flight for 1-2 s whatever its height, so a piece falling at
20-50 m/s passes the ground within one step, then slides on under it in 1 ms contact steps for tens of game seconds. A
transpiler on `PhysicsBubble.FullPhysicsStepUntil` gives a piece in flight at most a quarter of its clearance (its
height over the ground or sea, in the water over the seabed, less its size) at its speed, never under 1/60 s; a bubble
whose constraint simulation runs steps against the terrain in 1/60 s anyway and keeps its step. The Warp Test on an M5,
five games a side, with Lighter Tumbling Physics: about 50 pieces under the ground a game -> 0-5, all at x1 before the
warp; the falling part's warp 6 % higher (its P99 frame 56 -> 45 ms); in debris, frames over 1 s 0-2 a game -> none (its
worst 0.7-2.0 -> 0.2-0.9 s).

**Sunk pieces:** a postfix on `Universe.ApplyVehicleSolvers` destroys a piece more than 100 m below the body's lowest
terrain: one past the ground at speed sails on inside the planet at the spin cap, in 1 ms steps, the game hanging for as
long as it lasts.

A ship in orbit, x524288 asked, on an M5, game's own -> this row with the tumbling physics and warp cloud shadows, best
5 s and worst vehicle job: 18 rockets blown up in orbit x8000, 36 s -> x550000, 0.1 s; 60 of them (about 725 pieces)
x7000, 1.3 s -> x540000, 0.6 s; 12 dropped on Luna x8 -> x530000, 0.15 s. Saved and loaded, a settled crash stays where
it lay.

### `SkyLighting`

**Row:** Fewer Sky Lighting Updates (`fewer_sky_lighting_updates`) · **File:**
[`SkyLighting.cs`](features/SkyLighting.cs)

Since KSA 5801 each view that draws an atmosphere filters its sky every frame into a prefiltered sky LUT
(`AtmosphereRenderer.RenderPrefilteredSkyLut`, 64 x 64 x 6 texels: the wide lobes summed over a 24 x 32 grid of the sky,
the narrowest, and every lobe above the atmosphere, of 128 samples), the sky light of the terrain, grass, buildings and
vessels within 10 km of the camera and the ocean's sky reflection at any distance, at the same cost at every resolution.

A prefix filters it every fourth frame, and at once for a view's new LUT, another atmosphere, or a camera more than 1 km
from where the planet's centre saw it at the last update (a cut, a jump, a vessel switch, and the planet's turning,
which moves the sun: every frame at high warp); a prefix on `RenderWithCompute` notes that place. Between updates the
sky light and the ocean's sky reflection trail by up to three frames; with the game paused and the camera still, the
image is the game's.

On an M5, five games a side at the Balanced preset, the hook saves about 0.2 ms, 1 % of the frame in the Mixed Test's
kitten and cockpit views (the others within noise).

### `WarpCloudShadows`

**Row:** Lighter Warp Cloud Shadows (`lighter_warp_cloud_shadows`) · **File:**
[`WarpCloudShadows.cs`](features/WarpCloudShadows.cs)

`CloudShadowVolume.MoveVolume` asks for a full rebuild, all 256 slices of the shadow volumes and not 24 (and since KSA
5901 all 128 of the cloud lighting volumes and not 4), when the camera is more than 75 % of the volume's reach from
where the volume was last placed; at very high warp in low orbit that is every frame, about 40 ms of GPU time on an M5
in KSA 5801 (the shadow volumes alone), and below 30 fps the game loses warp speed.

A postfix on `MoveVolume` keeps the usual slices for a rebuild asked for within 0.5 s of the last request, and swaps
back the volumes the rebuild swapped (flip and flop, not resampled), so the ones in use keep their content: in a capsule
over Earth, about 15 fps became 40-55 at x8192 and above. During warp most slices hold another place's shadows and cloud
light, which reach the ground, the clouds, godrays and vessels; after it the shadows and the cloud light are right
within about 32 frames (4 times that with `fewer_cloud_shadow_updates`).

Since KSA 5949 the cloud lighting volumes blend each slice's new light into what it held (fully only above x100 warp): a
transpiler on `CloudShadowVolume.UpdateLightingVolumes` writes each slice whole for one sweep after the last skipped
rebuild, as the rebuild would have, instead of another place's light fading for about 10 s.

### `CrewPortraits`

**Rows:** Skip Hidden Crew Portraits (`skip_hidden_crew_portraits`), Crew Portraits at 15 FPS
(`crew_portraits_at_15_fps`) · **File:** [`CrewPortraits.cs`](features/CrewPortraits.cs)

The faces in the crew panel are views of their own, drawn every frame while the vessel has crew; after
`CrewPortraitPanel.Update`, their views are hidden for the frame unless the panel was drawn in the previous one (the
panel keeps their last image). That is `skip_hidden_crew_portraits`; `crew_portraits_at_15_fps` also refreshes them at
most 15 times a second, and with both off the patch leaves the views alone. The settings change while the game runs.

### `TrailCaches`

**Row:** none (the experiment `trail_caches`) · **File:** [`TrailCaches.cs`](features/TrailCaches.cs)

With `trail_caches` set, a setting of the file's Experiments: a prefix on
`VolumetricTrailVolumeCache.CreateVolumeCacheAtlasResources` sets the atlas budgets of the smoke's 16, 8 and 4 texel
volume caches (the game's 8 MiB each) and the fewest segments a cell needs to get one (33). Which cells are baked
changes, so the smoke's pixels change.

### `PlumeShadows`

**Row:** Lighter Plume Shadows (`lighter_plume_shadows`) · **File:** [`PlumeShadows.cs`](features/PlumeShadows.cs)

With `lighter_plume_shadows` on (or `trail_shadows` set, a setting of the file's Experiments): a prefix on
`VolumetricTrailShadowCascades.CreateResources` sets the count, resolution and range of the shadow cascades the game
draws for its Plume trail shadows setting, 4 of 128^2 out to 3 km instead of 8 of 384^2 out to 20 km: on an M5, five
games a side at the Balanced preset, the Mixed Test's liftoff, view from above and explosion 2-4 % faster, the other
views within noise. The raymarch's own self-shadow samples stay, so smoke beyond the cascades is still shaded.

### `SrbFlames`

**Row:** Smoother SRB Flames (`smoother_srb_flames`) · **File:** [`SrbFlames.cs`](features/SrbFlames.cs)

The flames of engines that leave a smoke trail (the SRBs; liquid engines' flames are `VolumetricExhaust`'s) are the
trail march's emission, one dithered ray per `cloudUpscale` block, and the cloud upscaler hides the dither by blending
each pixel with its history, found through the march's motion. The game gives every exhaust segment none
(`TrailSegmentMotionData.Stationary` in `VolumetricTrailRenderer.PrepareFrame`; only explosions move), so the flames,
which ride with the nozzle, are reprojected as gas left behind and lose their history in motion.

A prefix on `VolumetricTrailRenderer.UpdateBuffers`, which uploads the frame's segments and their motion, moves the ends
of trail segments near the followed vessel with it (its assembly space last frame and now, in the body's rotating frame
the segments stand in), each by its heat against the frame's hottest (at least 0.5: fresh exhaust's is about 1, and the
warm smoke left after the engines stop falls behind) and fully within 4 bounding radii of its centre, none past 8, from
one frame to the next only: hot exhaust rides with the vessel, cool smoke stands still; a still-burning booster just
staged rides with the core at first.

The port's shader edit ([`srb-flames.edits`](features/srb-flames.edits)) keeps that motion within 60 m of the eye, where
the game fades a moving trail's motion out; explosions keep their fade, and with the hook off the result is the game's
(to float rounding).

On an M5, a launch filmed close to the nozzles at MetalFX Temporal 0.75 (Fewer Smoke Steps on): the nozzles'
frame-to-frame dither 1.73 -> 0.79, the rest of the flame the same or a little cleaner, the flicker that came with the
dither gone with it, GPU time the same (the Mixed Test at Temporal 0.75, five games a side: no part past -4..+4 %, the
same screenshots); the ground camera and a staging slightly cleaner, explosions untouched.

### `RenderScale`

**Rows:** MetalFX (`upscaling`), Render Scale (`render_scale`), Skip Game Anti-Aliasing (`skip_game_anti_aliasing`),
Steady Frame Rate (`steady_frame_rate`), Dynamic Resolution (`dynamic_resolution`) · **Files:**
[`RenderScale.cs`](features/RenderScale.cs), [`Upscale.cs`](features/Upscale.cs),
[`DynamicResolution.cs`](features/DynamicResolution.cs)

The app is marked `NSHighResolutionCapable`, so the swapchain has the display's pixels, while the window, the mouse and
the UI's layout are in points.

The main view renders at `render_scale` of the window's size in points (`Renderer.ExtentOverride`, set after every
swapchain rebuild unless a screenshot set its own), and the final composite scales it up: with MetalFX
(`vkCmdUpscaleKSA`, with a sub-pixel jitter, the game's exposure (its estimate drew faint stars as streaks),
reprojections in double, a copy of the scene before the exhausts for the reactive mask, and the clouds' and smoke
trails' own colour and motion from `CloudRenderer.PerformUpscaling`'s images of the frame; its history starts again when
the camera mode or the followed vessel changes), or with its own stretch, filtered.

The cameras keep the window's size; the camera data, the light clustering, the UI coverage mask and the sun's radius use
the render size, the bloom (`KawaseBloomRenderer`) blurs over a chain sized from the window as the game does without a
render scale (its glow was a third wider at 75 % and twice as wide at 50 %), the port's shader edits
([`window-size.edits`](features/window-size.edits)) get the window's height in the camera data's spare int, and the
panels the game places from its main view get the window's size ([`UiViewSize`](#uiviewsize)).

Under MetalFX temporal, `skip_game_anti_aliasing` gives the game one sample (its MSAA x2 cost 1-3 ms on an M5 and left
dark specks on Earth's views); CMAA2 is off with either upscaler.

The cockpit's ray tracing (`RaytracingRenderer.RunRaytracePass`) gets the jittered projection too: it finds each pixel's
surface from the prepass depth, and with the camera's own its points landed off their surfaces, differently every frame,
and its lighting flickered. Its random seed is the jitter's frame (`RaytracePipeline.Dispatch`, the uniforms' spare
`Margin`, [`upscale.edits`](features/upscale.edits)): the game's rays are fixed to each pixel, so with its seed the
jitter moves them across the window's glass and the sunlight on the walls flickers in blobs. After the game smooths them
(`RaytracingRenderer.ApplyDenoise`), its lighting images get a history of their own (`vkCmdRayHistoryKSA`): with a new
seed and new starting points every frame, the sun's patches crawled with speckles, the window's rim sparkled and the
indirect light's blotches moved, which MetalFX can't settle on.

With frame interpolation, `UiCoverageMaskSystem.RecordMaskGeneration` reads the game's UI pixel culling as off: culling
leaves the scene black under opaque UI, which MetalFX smeared into the HUD's labels in the frames it made (and probably
warped out beside it: the boxes players saw).

With Dynamic Resolution (or the experiment `dynamic_level`), the driver draws the main view at a level of the render
size each frame ([dynamic resolution](../driver/resources/dynamicresolution.mm)), and `DynamicResolution` gives that
size to what the game works out itself: the clouds' upscaling data, the ambient occlusion's constants, the exhausts'
pass sizes, the atmosphere's start pixel, the screen-space particles' grid, the cockpit's ray tracing's image sizes, the
bloom's last step (if one of them can't, no level is drawn); without it, nothing changes. Steady Frame Rate's rate steps
at the frame's start too, with or without MetalFX.

On a display without Retina at a render scale of 1 the game draws as it does without the patch. Skipped, it draws
everything at the display's pixels: about 2-3 times the GPU work on a Retina display, and the Vehicle Editor's panels
off the screen. The files' headers have the whole mechanism.

### `HudFit`

**Row:** Fit HUD to Display (`fit_hud_to_display`) · **File:** [`HudFit.cs`](features/HudFit.cs)

The game lays out its flight HUD in fractions of the window's height, and since KSA 5901 the text of the hosted panels
(resources, staging, crew, burn) in proportion to the window's height too: a window shrinks the HUD, and its panels
overlap on a display narrower than 16:9.

With `fit_hud_to_display` the sizes belong to the display the window is on (`NSWindow.screen`, read every 0.25 s; below
the camera notch, the part below it: `NotchFit`) and the positions to the window: the panels' reads of
`GameSettings.GetGaugeScale` (patched at the callers: the JIT inlines it) are multiplied by the display's height / the
window's and by min(1, the display's aspect / (16/9)), the conversions inside the panels use the display's height (but
for `ImGauge`'s window offset), and with the HUD scale the hosted text follows the display's height (the resources panel
takes its height from its text through the same scale). The setting changes while the game runs; the file's header has
the whole mechanism.

### `NotchFit`

**Row:** Fit Below the Notch (`fit_below_the_notch`) · **File:** [`NotchFit.cs`](features/NotchFit.cs)

On a display with a camera notch, Borderless and Fullscreen put the window's top row beside the camera, where the game's
menu and the HUD's top panels lose their middle. The [GLFW shim](../shims/glfw/cover.m) places a window that covers its
screen; with `fit_below_the_notch` it takes the screen below the notch (`NSScreen.safeAreaInsets`, 32 points on a 14"
MacBook Pro: 1512 x 950) and a black window of the same level fills the screen behind it and takes the clicks beside the
notch.

A prefix on `ImGuiBackendGlfwImpl.NewFrame` passes the setting to the shim (`glfwShimFitBelowNotch`) on the first frame
after Apply changes it, and `HudFit` fits the HUD to the part below the notch (`glfwShimNotchInset`).

A fresh install has no Resolution, and `GameSettings.ApplyTo` saves the window's size as one: a prefix gives it the
selected screen's mode first, not the size below the notch, which no display mode has. The benchmark's fixed settings
leave it off, so its runs keep the display's whole size.

### `ResolutionList`

**Row:** none (always on) · **File:** [`ResolutionList.cs`](features/ResolutionList.cs)

The Display tab's Resolution lists sizes in points (`ScreenResolution`, from GLFW's video modes), so on a 14" MacBook
Pro its largest size reads 1512 x 982. A transpiler on `GameSettings.OnDrawUi` swaps its
`DrawLiveValueCombo<ScreenResolution>` call for the same combo whose labels are in pixels, from the desktop mode of the
list's display ([`Displays.cs`](../hooks/Displays.cs)), whose kind of mode the shim lists, and marks the size that fills
the display's own pixels, which the shim reads from its native modes (3024 x 1964 native); the game still matches and
saves the sizes in points.

Picking another Screen kept the old one's Resolution and Refresh Rate, which the new list may not have: the same
transpiler swaps `UpdateScreenSelection` for a call that runs it and then sets a size or rate the new screen lacks to
its native size (else its desktop's) and its highest rate at that size. The [GLFW shim](../shims/glfw/glfw_shim.c)
decides which sizes are listed.

## The shader edits' format

A file starts with its comment (`#` lines). Then steps, each started by a line `@@ <kind> <id> <shader>`, the shader's
path under `Content/Core/Shaders/`, and followed by its parts, each a line `@@ <part> [<value>]`. A part with text takes
the lines after it up to the next `@@` line, verbatim, without their trailing empty lines: no text ends with a line
break, and one that starts with an empty line starts with one. A comment between steps is a line `@@ # <text>`.

```text
@@ edit light-cluster-inverted-range Lighting/LightFineClusterCompact.comp
@@ what skipped tiles with an inverted depth range
@@ find
    uint binCount = maxBin - minBin + 1u;
@@ replace
    if (maxBin < minBin) return;  // macOS port: an inverted depth range would loop for billions of bins
    uint binCount = maxBin - minBin + 1u;
```

| Part | Of | Means |
|---|---|---|
| `@@ what <text>` | every step | what the edit did, as its `[FIXED]` line says; for a check, what is left out when it fails |
| `@@ needs <id>...` | every step | made only when those steps held (`[FIXED]` or `[OK]`); otherwise skipped (`[SKIP]`, which a check doesn't print) |
| `@@ find` | edit | the text to replace: exactly once in the shader |
| `@@ replace` | edit | its replacement; a `// macOS port:` comment says why, unless the change speaks for itself |
| `@@ earlier` | edit | what an earlier version of the port made of `find`: replaced too, in an app ported with it; one per earlier version (the longest found is replaced) |
| `@@ done-if <text>` | edit | the shader holds this already (the game fixed it, or another wording of the edit): `[OK]` |
| `@@ done-if-line <text>` | edit | as `done-if`, for a line that starts with this text (after its indentation): not in a comment |
| `@@ contains [<shader>]` | check | text the shader, or another one, must contain |
| `@@ counts [<shader>] <word>=<n>[,<n>...]...` | check | how often each word may appear: the first number in the game's file, any of them once the file holds the shadow edits (`!PORT_SKIP_UNLIT_SHADOWS`) |

An edit goes, in this order: its replacement there already is `[OK]`; an earlier version's replacement there once is
replaced (`[FIXED] updated:`); `done-if` (or `done-if-line`) there is `[OK]`; `find` there once is replaced (`[FIXED]`);
anything else is `[WARN]`. Edits keep a shader's line endings (CRLF) and every other byte. A **check** makes sure the
code that uses what an edit skips still reads as it does here; it prints only when it fails (`[WARN]`), and the edits
that need it are then skipped. A **code** step (`@@ code <id> <shader>`) is an edit the port's program makes in code:
`baked-milky-way` ([`features/port/BakedMilkyWay.cs`](features/port/BakedMilkyWay.cs)) moves a whole block of the
shader.

## Writing a shader edit

1. Find the smallest text that identifies the place, exactly once in the shader.
2. For an edit that skips work, add a check of the code that uses what it skips, and make the edit need it: a KSA
   version that changed that code keeps the game's image.
3. For an edit that needs another (a declaration), make it need that one: without it the shader would not compile.
4. Port the game into a test app and run it again: the first run prints `[FIXED]`, the second only `[OK]`.
5. When an edit's replacement changes, keep the old one as another `@@ earlier`, so an app ported with any of them
   gets the new one.
