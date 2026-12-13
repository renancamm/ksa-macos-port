# The changes to the game

Everything the port changes in KSA itself, sorted by what it does for the player. A change is a hook, a class that
KSA Metal Hooks ([`../hooks/`](../hooks/)) apply to the game's C# code in memory when the game starts, a shader edit,
an `.edits` file the port's program ([`../../player/port-cli/`](../../player/port-cli/)) makes in the game's shader
sources when it makes the app, or both: a hook and the edit it needs sit side by side, named alike (`PcssShadows.cs`,
`pcss-shadows.edits`). The changes KSA Metal's driver makes itself are in its README
([`../driver/`](../driver/)).

| Folder | Holds | Without them |
|---|---|---|
| [`fixes/`](fixes/) | what the game needs on the port: bugs fixed, and the port's part of the game (Restart, the documents folder, HDR, windows and UI coordinates); no row in the Mac Port tab | the game breaks: GPU hangs, crashes, clutter striped, windows and panels misplaced |
| [`optimizations/`](optimizations/) | faster or in less memory, and the SRB flames' smoother image at the same GPU time: most rows of the tab's Optimizations and Memory, the Memory rows tagged trade-off at a cost | the game's own code and shaders: slower, and the SRB flames grainier in motion |
| [`features/`](features/) | a player's choice: the rows of Upscaling and Extra Performance, most of Frame Rate and Interface, one of Optimizations (the hidden crew portraits), the file's Experiments, the Resolution list | the game's own behaviour; with its row off, a feature's edit changes nothing |

The hooks' project compiles every `.cs` here but `port/`, the code the port's program runs to write an edit
([`features/port/BakedMilkyWay.cs`](features/port/BakedMilkyWay.cs)). The port's program takes every `.edits` file, the
folders in the order fixes, features, optimizations, and in a folder the files in the order of their names; an edit that
can't be made (the code around it changed in a KSA update) prints `[WARN]` and leaves the game's code. How a hook finds
what it changes and what happens when a KSA update moved it is in the hooks' README ([The rule every hook
follows](../hooks/README.md#the-rule-every-hook-follows)).

Each chapter below starts with a table of its changes, then has a section for each hook: what the game does, what the
change does about it, what was measured and what it costs. How a hook does it, patch by patch, is in the comment above
its class, in the file its section links. [The shader edits' format](#the-shader-edits-format) and [Writing a shader
edit](#writing-a-shader-edit) are at the end.

## Fixes

Always on: no fix has a row in the Mac Port tab.

| Hook | What it fixes |
|---|---|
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
| [`aurora-blend.edits`](fixes/aurora-blend.edits) | the aurora's image, at the Aurora Quality's fraction of the render size, is blended up bilinearly: where the aurora is a thin line (the oval from high orbit) its texel grid shows as stair steps that crawl as it moves; a cubic B-spline blend makes the line smooth and a little softer (not at Ultra, where a texel is a pixel) |
| [`cloud-edges.edits`](fixes/cloud-edges.edits) | the clouds' upscaler counts a pixel's history only when its last place lies between the outermost pixels' centres: with the camera moving, those pixels start again each frame, a pixel's line flickering along the screen's edges over clouds |
| [`ground-clutter.edits`](fixes/ground-clutter.edits) | the ground clutter's depth pre-pass and colour pass need `invariant` positions (black stripes) |
| [`light-clusters.edits`](fixes/light-clusters.edits) | a light cluster tile whose depth range comes out inverted loops about 4 billion times: the GPU hangs |
| [`ocean-refraction.edits`](fixes/ocean-refraction.edits) | the ocean's refraction accepts a place where nothing was drawn, and there the image it copies before drawing holds the starfield: shallow water shows a dark band of "deep" sea with stair-stepped edges, and notches beside a vessel |

### `DescriptorRefresh`

**File:** [`DescriptorRefresh.cs`](fixes/DescriptorRefresh.cs)

A game bug: renderers rewrite a descriptor when `LastFrameUpdated < DeviceVector.FullLastFrameMoved`, comparing frame
numbers, so a move of the vector or a new buffer for the shared pool after the rewrite in the same frame goes unseen,
and that frame slot keeps an address inside a disposed buffer. The pool grows six times while part thumbnails are
collected: with Loading Screen FPS Cap that is about 21 ms after the glow's first rewrite and the first present about 15
ms after it, so about 1 session in 10 misses it and every other frame comes out white. The hook stamps a move of the
vector and a new buffer of the pool with a version that rises with every change, in place of the frame number, so no
change compares equal.

### `CascadeCount`

**File:** [`CascadeCount.cs`](fixes/CascadeCount.cs)

A game bug since KSA 5909: `GameSettings.GraphicsSettings`' copy constructor leaves out the shadow cascade count (the
start popup's Cascade Count, 3 to 6). The settings window edits a copy and its APPLY makes the copy current and saves
it, so any change applied there, a Mac Port tab preset too, saves the count as 6, which the next start uses. The
window's restart check (`RequiresRestartOnApply`) leaves the count out too.

The hook copies the count with the rest and asks for the restart when it changes (the Performance preset sets 4). Each
half is left out once the game's own code does it, and the hook skips when both do.

### `Restart`

**File:** [`Restart.cs`](fixes/Restart.cs)

The popup's Restart starts the game's own executable again (in the app, the launcher), without the game's arguments or
the mod loader that started it, as a process of the game's, which macOS ends when the game quits if the app was started
from the Finder.

The hook starts the app again through macOS (`open -n`) while this game still runs, and the new launcher waits until
this game has quit (`KSA_PORT_WAIT`). A game a mod loader started (Borea's StarMap) comes back through it, with its
arguments, and the new game reads the port settings as any start does. When `open` fails, the game's own restart runs.

Since KSA 5949 the game also restarts itself into another star system when switching to a save's or a joined host's
system won't fit in memory (`SaveSystemRestart.RestartInto`, with `-load <save>` for a save): that start takes the same
path, with the arguments the game made.

### `Hdr`

**File:** [`Hdr.cs`](fixes/Hdr.cs)

The driver shows the game's HDR output with its HDR UI Brightness (Display) at the display's SDR white and tells macOS
its HDR Peak Brightness ([HDR](../driver/README.md#hdr)); the game keeps UI brightness to itself and sends the peak only
when it changes. The hook passes both to the driver (`ksaMtlHdrNits`) when the game starts, at every Apply, and each
frame the Display settings are open, so the UI stays at SDR white while a slider moves. Without it, the driver takes the
game's defaults, 200 and 1000 nits, and the peak the swapchain was built with.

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
zero: the path then names no file (seen as a stray 0x01 after the 56-byte paths of the parts' texture atlases). The hook
gives both the same bytes with a zero after them.

### `Documents`

**File:** [`Documents.cs`](fixes/Documents.cs)

`STARMAP_INSTANCE_PATH` moves the game's documents folder, as StarMap does, also without StarMap (the benchmark's runs).

## Optimizations

| Hook | Tab row | What it does |
|---|---|---|
| [`TerrainCache`](#terraincache) | Terrain Cache | skips the terrain's height passes while nothing changed |
| [`OverlaySkip`](#overlayskip) | Skip Unused Overlays | skips the gizmo pass and its MSAA copy when unused |
| [`HiddenPartsSkip`](#hiddenpartsskip) | Skip Hidden Vessel Parts | tests depth before shading vessels' hidden parts |
| [`OceanBlendingSkip`](#oceanblendingskip) | Skip Unused Ocean Blending | draws the ocean without blending below 9 km |
| [`GodrayTerrainShadowsSkip`](#godrayterrainshadowsskip) | Skip Godray Terrain Shadows | gives the godrays the terrain's top, above which they skip the terrain's shadow |
| [`EmptyCloudSpaceSkip`](#emptycloudspaceskip) | Skip Empty Cloud Space | builds a map of where cloud can be, where the clouds' march skips its density |
| [`OrbitCloudShadows`](#orbitcloudshadows) | Lighter Orbit Cloud Shadows | refreshes the cloud volumes less often in orbit, not at all deep in the night |
| [`UnlitCloudsSkip`](#unlitcloudsskip) | Skip Unlit Clouds | skips the clouds over the deep night side |
| [`UnseenSunBloomSkip`](#unseensunbloomskip) | Skip Unseen Sun Bloom | skips the sun's glow and lens flare with the sun behind the camera |
| [`SrbFlames`](#srbflames) | Smoother SRB Flames | moves SRB flames with their vessel, for the upscaler |
| [`IdleThreadSleep`](#idlethreadsleep) | Idle Thread Sleep | lets idle job workers sleep after 0.25 ms |
| [`LoadingScreenCap`](#loadingscreencap) | Loading Screen FPS Cap | draws the loading screen at most every 33 ms |
| [`TexturesOnce`](#texturesonce) | Load Textures Once | binds one GPU image for a file named twice |
| [`FarTextures`](#fartextures) | Unload Far Textures | frees the images of worlds far from the camera |
| [`FreedMemory`](#freedmemory) | Release Freed Memory | compacts the .NET heap once the game has loaded |
| [`SoundsOnDisk`](#soundsondisk) | Sounds Kept on Disk | plays decoded sounds from files in the cache folder |

| Shader edit | What it does |
|---|---|
| [`cloud-noise.edits`](#cloud-noiseedits) | the clouds' noise: the same image, fewer lookups |
| [`opaque-ocean.edits`](#opaque-oceanedits) | the ocean's refraction only where light comes through the water: the same image |
| [`empty-cloud-space.edits`](optimizations/empty-cloud-space.edits) | Skip Empty Cloud Space: the map's passes (`Clouds/PortEmptyCloudSpace.comp`, `.glsl`) and the march's skip, which `EmptyCloudSpaceSkip` builds and points the march at |
| [`far-terrain.edits`](#far-terrainedits) | the terrain's materials skipped where their detail has faded out: the same image |
| [`godray-terrain-shadows.edits`](optimizations/godray-terrain-shadows.edits) | Skip Godray Terrain Shadows: the godrays' march skips the terrain's shadow where the sun's ray stays above the terrain's top, which `GodrayTerrainShadowsSkip` gives it |
| [`srb-flames.edits`](optimizations/srb-flames.edits) | Smoother SRB Flames: a trail segment's motion kept near the eye, where `SrbFlames` gives the hot exhaust its vessel's |
| [`terrain-cache.edits`](optimizations/terrain-cache.edits) | a build of the terrain's finalize pass that keeps the vertex colours as they are, which Terrain Cache binds when it reuses them |
| [`unlit-clouds.edits`](optimizations/unlit-clouds.edits) | Skip Unlit Clouds: the march skips a pixel whose ray lies deep in the night, past the bound `UnlitCloudsSkip` writes |
| [`unlit-shadows.edits`](#unlit-shadowsedits) | Skip Shadows on Unlit Sides and Shared Shadow Samples, which the driver turns off with `skip_shadows_on_unlit_sides` and `shared_shadow_samples` |

### `TerrainCache`

**Row:** Terrain Cache (`terrain_cache`) · **File:** [`TerrainCache.cs`](optimizations/TerrainCache.cs)

Every frame, `PlanetRenderer.GenerateMeshData` recomputes the heights of the nearby body's terrain mesh on the GPU: a
prepare pass, one pass per terrain modifier (noise, craters, erosion), then a finalize and a normals pass. The first two
depend on the body, the mesh's level of detail, its snapped texture rotation and the streamed height and normal maps
they sample, which change only now and then.

The hook skips the prepare and modifier passes while the frame slot's height buffer holds the result for the same
inputs, and then the normals pass too while the mesh's rotation has turned less than 1e-4 rad; every 2 s the passes run
anyway, a safety net. The finalize pass always runs, on a skip as a build that leaves the modifiers' vertex colours as
they are ([`terrain-cache.edits`](optimizations/terrain-cache.edits)); without that edit the hook fails. Same image.

### `OverlaySkip`

**Row:** Skip Unused Overlays (`skip_unused_overlays`) · **File:** [`OverlaySkip.cs`](optimizations/OverlaySkip.cs)

Every frame, after the bloom, `GizmoPass.Run` clears an image of its own and blends it over the whole view, twice, also
without gizmos. With MSAA, the main view is first copied into its multisampled image for the orbit lines and gizmos
(`SingleToMultisamplePass`) and resolved back after them.

The hook skips the gizmo passes while there are no gizmos. In the main view, when there are no orbit lines either, it
also skips the copy, and the resolve that follows resolves depth only. Other views (the crew portraits) keep both: they
draw their translucent meshes in between. Same image; with MSAA x2 about 0.2-0.5 ms less GPU time a frame on an M5.

### `HiddenPartsSkip`

**Row:** Skip Hidden Vessel Parts (`skip_hidden_vessel_parts`) · **File:**
[`HiddenPartsSkip.cs`](optimizations/HiddenPartsSkip.cs)

With IVA Ray Tracing on, the cockpit view draws its parts with a shader that marks selected parts in the selection
outline's mask, a store from the fragment shader, so it runs before the depth test and shades every hidden fragment
too. The driver keeps a second state of such pipelines that tests depth first ([Shaders](../driver/README.md#shaders));
the hook has each frame drawn with it while no part is selected, when the stores never run. Same image; on an M5 with
the Balanced preset the Mixed Test's cockpit takes about 2 % less GPU time a frame. Elsewhere only the outline's own
mask pass stores, drawn only for selected parts, and the hook changes nothing.

### `OceanBlendingSkip`

**Row:** Skip Unused Ocean Blending (`skip_unused_ocean_blending`) · **File:**
[`OceanBlendingSkip.cs`](optimizations/OceanBlendingSkip.cs)

The ocean blends into the image behind it with its alpha, which its shader writes as 0 unless the shore filter fades the
ocean out, above 10 km only. Below that the blend changes nothing, but it still reads every sample behind the ocean and
keeps the GPU's hidden-surface removal off for the overlapping waves.

With the camera less than 9 km above the ocean, the hook draws the solid ocean with twins of its two pipelines that
don't blend. Same image; at sea level with MSAA about 10 % less GPU time on an M5. It checks the shader lines it rests
on and skips when they changed.

### `GodrayTerrainShadowsSkip`

**Row:** Skip Godray Terrain Shadows (`skip_godray_terrain_shadows`) · **File:**
[`GodrayTerrainShadowsSkip.cs`](optimizations/GodrayTerrainShadowsSkip.cs)

The godrays (`Godrays.comp`) march 50 steps along each ray and look up the terrain's sun shadow map at every step, which
is most of the pass's time: scattered reads of a depth map up to 8192 x 8192. Most steps are high in the air, where no
mountain can shade them. The hook gives the godrays the terrain's top, with a wide margin, and
[`godray-terrain-shadows.edits`](optimizations/godray-terrain-shadows.edits) skips the lookup at a step whose ray to the
sun stays above it. Off, the top is 0 and every lookup is made, as in the game. The clouds' own godray march
(`RaymarchCloud.comp`) shares the code but looks up as before.

Measured on an M5 at the full display, the game's settings for a fresh install: the pass alone, replayed from two
captured frames, 2.51 -> 1.39 ms (clouds in view) and 2.60 -> 1.93 ms (low sun beside five SRB columns), the same image
bit for bit. In the game, 5 games a side: 0.2-0.4 ms a frame less in five of six SRB views, every game faster in four;
the Mixed Test the same image and no change shown, the godrays there a small part of the frame. Same image. The hook
skips when the godrays' data or `RenderGodrays` changed.

### `EmptyCloudSpaceSkip`

**Row:** Skip Empty Cloud Space (`skip_empty_cloud_space`) · **File:**
[`EmptyCloudSpaceSkip.cs`](optimizations/EmptyCloudSpaceSkip.cs)

The clouds' march (`RaymarchCloud.comp`) takes 50 to 180 steps a ray through a layer, each asking the cloud's density,
and in a view across open sky over 90 % of them find none. Most of those end at the density's first test, where the
layer's coverage and its shape at that height rule cloud out: a test a map can make ahead of the march.

For each cloud layer more than 3 km deep (Earth's low one), the hook builds such a map before the cloud volumes' update,
with [`empty-cloud-space.edits`](optimizations/empty-cloud-space.edits)' passes: a grid of 1024 x 1024 columns round
the camera, each with the heights cloud can reach there, from the coverage map's and the detail map's most cover over
the column and the shape table, and a pyramid of them. It builds it again once the camera is 5 km from the grid's
centre, and writes the map's bindless handle + 1 into the layer's per-frame data (`padding1`, which the game leaves
at 0; 0 is no map).
In the march, each SIMD group of rays asks the map once, for 64 stretches of the distance they cross: a ball round the
group's rays in each stretch, tested against the pyramid's cells under it. A step in a stretch the map rules out
skips its density call, and goes on as the game's empty steps do. Every bound is on the safe side (the gathers spaced
by the maps' own texel sizes, a column that would need too many counted as cloud anywhere), so the same steps find the
same cloud. The maps take about 25 MB a layer and 9 MB shared (about 35 MB on Earth), held for the world in view: a
map no volume update has asked for in 600 frames (the camera in another world's clouds, or above them) is freed, and
made again on return; the map, its handle and its pipelines also go with the layer's own.

Measured on an M5 at the full display, the game's settings for a fresh install: the march alone, replayed from five
captured cloud views, the same image bit for bit, 0.3-1.1 ms faster in four views and 0.4 ms slower inside dense
cloud. In the game, 5 games a side: 3-7 % faster frames in four cloud views (the deck from above 28.4 -> 26.5 ms),
the view inside cloud unchanged; the Mixed Test the same image and no change shown. Same image. The edits are skipped
when the march's steps or the density's tests changed. The specialization constant `PORT_SKIP_EMPTY_CLOUD_SPACE` (id
904), which no setting changes, set to 0 with the driver's `spec` gives the game's march in the same pipeline, for a
captured march replayed both ways.

### `OrbitCloudShadows`

**Row:** Lighter Orbit Cloud Shadows (`lighter_orbit_cloud_shadows`) · **File:**
[`OrbitCloudShadows.cs`](optimizations/OrbitCloudShadows.cs)

Below 1,500 km (700 with [Flat Clouds in High Orbit](#flatclouds)) the game refreshes its cloud volumes every frame,
as near the ground: 24 of each layer's 256 shadow
volume slices, 8 of its ambient volume's and 4 of the cloud lighting volume's 128 (`CloudShadowVolume`). What they
hold follows the clouds and the sun, not the camera: the volumes turn with the clouds and are resampled only once the
camera has moved a fifth of their reach (`MoveVolume`, about once a minute in low orbit), and from orbit a texel is
kilometres wide.

With the camera more than 100 km up and warp at most x10, the hook refreshes 2 and 1 slices a frame and the lighting
volume's 4 slices once in 16 calls, its blend weight standing for 16 (as `CloudShadows` does for 4). While the whole
region the volumes cover, out to the camera's horizon and the clouds' beyond it, is so deep in the night that neither
the sun nor a sunlit sky reaches it, only a full rebuild is: the volumes hold no light there. After a resample or a
rebuild asked for in orbit (`WarpCloudShadows` may skip it), and on coming into orbit from the night, from lower down
or from faster warp, the game's own counts come back for one sweep of each volume, so a region newly covered fills as
fast as the game fills it; a full rebuild ends the sweep. While it leads, `CloudShadows` leaves the counts and the
lighting calls to it.

### `UnlitCloudsSkip`

**Row:** Skip Unlit Clouds (`skip_unlit_clouds`) · **File:** [`UnlitCloudsSkip.cs`](optimizations/UnlitCloudsSkip.cs)

Below the clouds' orbit transition (Earth's 1,500 km, 700 with [Flat Clouds in High Orbit](#flatclouds)) the clouds' march (`RaymarchCloud.comp`) and their upscaling
run whatever the light, also over the night side, where the clouds come out black: the sun's light reaches no cloud past the planet's shadow line, and deep
in the night neither the sky around a cloud nor the air between it and the eye is lit. What a cloud there hides is
the night side, as dark, but for the stars beyond the planet's edge, which the clouds along it dim, and what glows
under them: the game's lights (a vessel's lights, an engine's plume and the light it casts, an explosion) and vessels'
own glowing parts (windows, status lights).

While the camera is above the clouds and every light of the view, with its range, and every vessel stays 10 km
above the cloud tops (seen from there the game draws the aurora and the airglow after the clouds), the hook hands the
march a bound past the shadow line: the highest cloud's or the atmosphere top's horizon and twice the atmosphere's,
with 5 degrees to spare, beyond which neither the sun nor a sunlit sky reaches the air, the ground or the clouds
(`CloudNight`, which `OrbitCloudShadows` shares). It writes the bound into the layer's per-frame data (`padding0`,
which the game leaves at 0; 0 is none), and the port's shader edit
([`unlit-clouds.edits`](optimizations/unlit-clouds.edits)) skips the march for each pixel whose ray, from where it
enters the atmosphere to the ground, lies past it, but not within four upscaling blocks of the planet's edge, which
the upscaler builds the pixels beyond it from. When the whole view is past the bound (the rays through the view's
four corners meet the planet and the whole cap within the camera's horizon is past it), the hook skips the layers' march
(`CloudRenderer.RenderCloudLayers`) itself: the game's own path for a frame without clouds, which skips their
upscaling and their place on the screen too. Their data moves on each frame, and the upscaler's history starts again
on the first frame drawn. Neither while rocket smoke is drawn, which shares the clouds' upscaler. The edits are skipped
when the clouds' light or outputs changed.

On an M5 at Quality under the sun's antipode, 4 sessions a side: 2.2 ms (23 %) a frame looking down from 400 km,
2.3 ms at 40 km just above the clouds; GPU energy down as much; the same image, bit for bit. With the planet's edge in
view, 0.4 ms (3 %) deep in the night, where the clouds along the edge are most of the march, and 1.5 ms (12 %) at
135 degrees from the sun; the pixels along the edge differ only as much as from run to run. The terminator
unchanged.

### `UnseenSunBloomSkip`

**Row:** Skip Unseen Sun Bloom (`skip_unseen_sun_bloom`) · **File:**
[`UnseenSunBloomSkip.cs`](optimizations/UnseenSunBloomSkip.cs)

The sun bloom draws the sun's glow, its spokes and the lens flare's orbs over each view in four passes, three of them
over the whole screen, wherever the sun is. Every colour they add is a multiple of how much the camera looks toward the
sun (the flare data's `SunDot`, a cosine clamped at 0), so with the sun 90 degrees or more from where the camera looks
they add zeros. The hook skips the passes then, reading `SunDot` where the GPU reads it. Nothing else reads what they
write, and with the sun ahead of the camera, even off the screen, the game's glow and orbs are drawn as before. Only
with the game's own blur option (the others are a debug window's); the hook skips when the shader lines the
equivalence rests on changed.

On an M5 at Quality, 5 sessions a side: 0.6-0.8 ms (3-8 %) a frame in every orbit view with the sun behind the camera,
the same image; the views with the sun ahead unchanged.

### `SrbFlames`

**Row:** Smoother SRB Flames (`smoother_srb_flames`) · **File:** [`SrbFlames.cs`](optimizations/SrbFlames.cs)

The flames of engines that leave a smoke trail (the SRBs; liquid engines' flames are `VolumetricExhaust`'s) are the
trail march's emission, one dithered ray per `cloudUpscale` block, and the cloud upscaler hides the dither by blending
each pixel with its history, found through the march's motion. The game gives every exhaust segment none
(`TrailSegmentMotionData.Stationary`; only explosions move), so the flames, which ride with the nozzle, are reprojected
as gas left behind and lose their history in motion.

The hook moves the ends of trail segments near the followed vessel with it, each by its heat against the frame's
hottest: hot exhaust rides with the vessel, cool smoke stands still. The port's shader edit
([`srb-flames.edits`](optimizations/srb-flames.edits)) keeps that motion within 60 m of the eye, where the game fades a
moving trail's motion out. Explosions keep their fade, and with the hook off the result is the game's (to float
rounding). A still-burning booster just staged rides with the core at first.

On an M5, a launch filmed close to the nozzles at MetalFX Temporal 0.75 (Fewer Smoke Steps on): the nozzles'
frame-to-frame dither 1.73 -> 0.79, the rest of the flame the same or a little cleaner, the flicker that came with the
dither gone with it; the ground camera and a staging slightly cleaner, explosions untouched. GPU time is the same (the
Mixed Test at Temporal 0.75, five games a side: no part past -4..+4 %, the same screenshots).

### `IdleThreadSleep`

**Row:** Idle Thread Sleep (`idle_thread_sleep`) · **File:** [`IdleThreadSleep.cs`](optimizations/IdleThreadSleep.cs)

The game sets its job pools' park timeout to half the frame time every frame, so idle workers spin about 1.5 cores
between jobs. The hook caps the timeout at 0.25 ms, after which a worker sleeps until work arrives. The game draws the
same frames as fast.

### `LoadingScreenCap`

**Row:** Loading Screen FPS Cap (`loading_screen_fps_cap`) · **File:**
[`LoadingScreenCap.cs`](optimizations/LoadingScreenCap.cs)

While the game loads, `Loading.OnFrame` draws the loading screen after every step it reports (`Loading.Task`,
`Loading.State`), and each frame waits for the display (the previous present, then a drawable): with Vsync, steps
shorter than a refresh wait for one each. The hook lets the main thread's frames through at most every 33 ms, and a call
in between returns at once; a new `Loading.State` label always draws. On an M5 the game loads in 9 s instead of 11.

### `TexturesOnce`

**Row:** Load Textures Once (`load_textures_once`) · **File:** [`TexturesOnce.cs`](optimizations/TexturesOnce.cs)

`TextureReference.Bind` makes a GPU image for each texture the game's files name, and some files are named more than
once under other ids: the Moon's rock material also as Saturn's ring rocks, the ground textures of the Moon, Mars's snow
and Pan's ice also as particles and frost (about 85 MB in the solar system).

With the hook, a texture whose file is already bound with the same size cap and manifest takes the image, view and
bindless slot of the first one bound; they are freed once, at exit. Height maps (`HeightReference`) and the maps the
celestial streamer makes keep their own. With a Terrain texture cap below the rocks' 4096, the Moon's rocks are a
smaller image than the rings' and both stay.

### `FarTextures`

**Row:** Unload Far Textures (`unload_far_textures`) · **File:** [`FarTextures.cs`](optimizations/FarTextures.cs)

The game keeps every texture's image from load on, while much of a world's is read only near it: its biome maps, ground
materials and clutter materials while it is a view's nearby body, its volumetric clouds below their orbit transition
(Jupiter 9,000 km), its ring rocks within 20 km of the ring.

The hook lets go of these images for every body but the home body when the system loads (about 0.25 GB in the solar
system). It makes an image again on a worker thread when one of its bodies comes within 200,000 km of a view's camera,
and lets it go when all have been farther than 300,000 km for 5 s. After a jump to within 100,000 km, the frame waits
for the images before the views are prepared. A body keeps its images, wherever the cameras are, while the game checks
a vessel near its ground for collisions with its clutter. A texture also used by particles, frost or a far-seen layer
stays.

### `FreedMemory`

**Row:** Release Freed Memory (`release_freed_memory`) · **File:** [`FreedMemory.cs`](optimizations/FreedMemory.cs)

Loading leaves holes in the .NET heap where its temporary data was, and the background collections that run while the
game plays sweep them without moving objects, so they stay committed for the session (Sol: 250-300 MB of a 550 MB heap).
At the end of the game's load and of a saved game's, the hook runs one blocking collection that compacts the heap, the
large object heap too: 20-300 ms. The launcher sets the row's other half ([`../launcher/`](../launcher/)).

### `SoundsOnDisk`

**Row:** Sounds Kept on Disk (`sounds_kept_on_disk`) · **File:** [`SoundsOnDisk.cs`](optimizations/SoundsOnDisk.cs)

The sounds the game doesn't stream from disk (`GameAudio.CreateFmodSound`) are FMOD samples: FMOD decodes each file into
PCM in memory of its own for the session, about 145 MB in all (the engines', the wind's and the interior's loops, Ogg
Vorbis at about ten times their size).

The hook decodes such a sound once as the game does, writes its PCM to a copy in KSA Metal's cache folder (`sounds/`),
and has FMOD play that copy mapped from its file: the same samples, in pages macOS can let go of. Later starts map the
copy without decoding. A sound whose copy can't be used loads as the game loads it.

### `unlit-shadows.edits`

**Rows:** Skip Shadows on Unlit Sides (`skip_shadows_on_unlit_sides`), Shared Shadow Samples (`shared_shadow_samples`)
· **File:** [`unlit-shadows.edits`](optimizations/unlit-shadows.edits)

**Shadows skipped where there is no light.** The vessels' and the kitten's shaders multiply the sun's light by its soft
shadows (32 shadow-map taps a pixel) also where that light is already zero, on every surface turned away from the sun;
the cockpit's ray tracing likewise traces a shadow ray towards a light from surfaces it doesn't light. The grass and the
buildings multiply all their shadows with the planet's own, so at night they count for nothing, and the grass's soft
shadows also in a mountain's shadow. The ocean looks up its cloud shadows at night; and where the terrain lies in the
planet's own shadow with no lamps around, its whole colour is zero, so it is drawn black without its textures or its
shadows. The godrays' march through the air, which the clouds run too, looks up the terrain's, the trails' and the
clouds' shadows at every step, also where no sunlight reaches it. The terrain and the vessels look up their shadows in
passes of their own, whose value only dims the sun's direct light: on the terrain's night side and on a vessel's side
turned from the sun it counts for nothing, and on a vessel also in a planet's shadow. The night and turned-away sides
are skipped only with one sample a pixel (the game's Anti-Aliasing off or CMAA2, or MetalFX Temporal, which turns it
off): multisampled, the game averages a pixel's samples, so a skipped one would change the lit pixels next to it.

Each edit looks the shadow up only where there is light, with the same image. The terrain shadow's lookups and the
terrain's textures take derivatives, so they are skipped only where a whole 2x2 quad of pixels is unlit; the other
shadows per pixel. On an M5 at the game's own settings, GPU time a frame (measured on KSA 2026.11.25, before the game
moved the terrain's shadows into their own pass):

- the soft shadows' edit: the cockpit from 44 ms to 24; the grass's, a view of grass at night from 33.5 ms to 28;
- the shadow rays' edit, with IVA Ray Tracing on: the cockpit from 36 ms to 34.5;
- the ocean's, at sea at night, from 20.5 ms to 19.9;
- the godrays', at sea at night, from 19.9 ms to 18.8;
- the grass's and the buildings' other shadows at night: a view of grass from 26.5 ms to 24.9, one of the launch pad
  from 23.3 ms to 22.4.

On KSA 2026.12.7, with one sample a pixel, all of them together take a view of Earth's night side from 400 km from
17.3 ms to 13.1.

All of them test a specialization constant the edits declare, `PORT_SKIP_UNLIT_SHADOWS`, which the driver sets to
false with `skip_shadows_on_unlit_sides` off ([the driver](../driver/README.md#shaders)).

**Shared shadow samples.** The terrain's sun shadow map is filtered with 16 to 32 samples (PCSS) or a PCF kernel for
every pixel of the terrain and the grass, though its texels are metres wide. With the edits' shared samples, the pixels
of a 2x2 quad share them: each takes every fourth and the quad sums (copies of the game's filters, held to the game's
by a check), a 2-pixel blur of a shadow metres wide. On an M5 low over the Moon (the Tour's moon2) at the game's own
settings, the terrain's shadow pass takes 5.8 ms instead of 10.5, the frame 19.8 ms of GPU time instead of 24.6. Its
constant is `PORT_SHARED_SHADOW_TAPS`, false with `shared_shadow_samples` off.

### `cloud-noise.edits`

**Row:** none (always on) · **File:** [`cloud-noise.edits`](optimizations/cloud-noise.edits)

Two edits skip work that changes nothing, with the same image. The clouds' noise blends three lookups of a 3D texture
at every sample, weighted by where the sample lies in a triangle grid, and near a triangle's edges and corners one or
two of the weights are zero: the first edit skips those lookups. On an M5 at the game's own settings it takes about 5 %
off views over the sea and of the rocket's liftoff.

The second skips that noise deep inside a cloud, where the step that carves the cloud's edges with it gives its largest
value whatever the noise is; the samples the clouds' lighting takes towards the sun often lie there. It takes another
4-7 % off the same views.

### `far-terrain.edits`

**Row:** none (always on) · **File:** [`far-terrain.edits`](optimizations/far-terrain.edits)

The terrain blends up to four materials a pixel from their textures, a height and three maps each read on two planes,
and fades that detail in with the camera's distance: on Earth it is gone from 3,000 km out. There each material's
colour is the planet's colour map and its normal and maps go in times zero, yet every texture was still read. The edit
skips the reads where the detail is gone and adds the colour map at each material's weight, with the same image. On
an M5 at Quality, 5 sessions a side: 0.8 ms (7 %) a frame at 10,000 km, 0.1 ms at 36,000 km, nearer views unchanged.

### `opaque-ocean.edits`

**Row:** none (always on) · **File:** [`opaque-ocean.edits`](optimizations/opaque-ocean.edits)

The ocean adds what lies behind the water times its transmittance, which its depth sets and which the shore filter
takes to 0 from 10 to 20 km up, where the depth is unreliable. The refraction still read the scene's depth five or six
times and the colour behind once wherever the transmittance is 0: every pixel of the ocean seen from 20 km or higher,
and deep water from anywhere. The edit makes the search and the read only where some light comes through, with the
same image. On an M5 at Quality, 5 sessions a side: 0.3-0.5 ms (2-4 %) a frame wherever the sea is in view from 200 to
36,000 km, 0.6 ms (3 %) over the open sea from 1 km and from 15 km.

## Features

| Hook | Tab row | What it does |
|---|---|---|
| [`PcssShadows`](#pcssshadows) | Simpler PCSS Shadows | ends the soft shadows' blocker search at 32 texels |
| [`BakedMilkyWay`](#bakedmilkyway) | Baked Milky Way | reads the Milky Way's dust clouds from a baked strip |
| [`TumblingPhysics`](#tumblingphysics) | Lighter Tumbling Physics | takes longer physics steps for spinning vehicles |
| [`CloudSteps`](#cloudsteps) | Fewer Cloud Steps | takes 1.5 times larger steps through nearby clouds |
| [`CloudLightSamples`](#cloudlightsamples) | Fewer Cloud Light Samples | takes one light sample at each cloud step |
| [`FlatClouds`](#flatclouds) | Flat Clouds in High Orbit | draws Earth's clouds flat from 700 km up |
| [`SmokeSteps`](#smokesteps) | Fewer Smoke Steps | takes larger steps through smoke and explosion gas |
| [`SmokeShading`](#smokeshading) | Simpler Smoke Shading | works out the smoke's self-shadow once a cell of a coarse grid |
| [`OrbitAmbientOcclusion`](#orbitambientocclusion) | No Orbit Ambient Occlusion | leaves out ambient occlusion in orbit with no vessel close by |
| [`CloudShadows`](#cloudshadows) | Fewer Cloud Shadow Updates | refreshes a quarter of the cloud shadow slices a frame |
| [`DebrisSettle`](#debrissettle) | Debris Settles in Warp | settles pieces nobody flies, which hold warp back |
| [`SkyLighting`](#skylighting) | Fewer Sky Lighting Updates | filters the sky's light every fourth frame |
| [`WarpCloudShadows`](#warpcloudshadows) | Lighter Warp Cloud Shadows | skips the full cloud shadow rebuilds of high warp |
| [`CrewPortraits`](#crewportraits) | Skip Hidden Crew Portraits, Crew Portraits at 15 FPS | draws the crew's faces only while shown, or at 15 FPS |
| [`TrailCaches`](#trailcaches) | none (the experiment `trail_caches`) | sets the smoke's volume cache budgets |
| [`PlumeShadows`](#plumeshadows) | Lighter Plume Shadows | draws fewer, smaller shadow cascades for smoke trails |
| [`RenderScale`](#renderscale) | MetalFX, Render Scale, Skip Game Anti-Aliasing, Steady Frame Rate, Dynamic Resolution | renders the main view smaller and scales it up |
| [`HudFit`](#hudfit) | Fit HUD to Display | sizes the flight HUD by the display, not the window |
| [`NotchFit`](#notchfit) | Fit Below the Notch | keeps the window below the camera notch |
| [`ResolutionList`](#resolutionlist) | none (always on) | lists the Display tab's resolutions in pixels |

| Shader edit | What it does |
|---|---|
| [`baked-milky-way.edits`](features/baked-milky-way.edits) | Baked Milky Way: the dust clouds read from the strip `BakedMilkyWay` fills (with `port/BakedMilkyWay.cs`) |
| [`cloud-light-samples.edits`](features/cloud-light-samples.edits) | Fewer Cloud Light Samples: one light sample where `CloudLightSamples` asks |
| [`distant-clutter.edits`](#distant-clutteredits) | Simpler Distant Clutter: the ground clutter's mesh levels picked by half their size on screen, where the driver asks |
| [`light-under-clouds.edits`](#light-under-cloudsedits) | Simpler Light Under Clouds: the light under clouds in one trilinear lookup a volume, where the driver asks |
| [`pcss-shadows.edits`](features/pcss-shadows.edits) | Simpler PCSS Shadows: the blocker search ends at the limit `PcssShadows` sets |
| [`smoke-shading.edits`](features/smoke-shading.edits) | Simpler Smoke Shading: the grid's passes and the march that reads it, which `SmokeShading` builds and dispatches |
| [`smoke-steps.edits`](features/smoke-steps.edits) | Fewer Smoke Steps: the smoke's longer step where `SmokeSteps` asks |
| [`upscale.edits`](features/upscale.edits) | MetalFX Temporal: the cockpit's ray tracing seeded by the jitter's frame, which `Upscale` passes, so its light on the walls doesn't flicker |
| [`window-size.edits`](features/window-size.edits) | the render scale: the sizes that mean pixels on the window use the window's size, which `RenderScale` sets |

The MetalFX entry points are the driver's own ([`../driver/presentation/`](../driver/presentation/): `upscale.mm`,
`interpolate.mm`, `rayhistory.mm`).

### `PcssShadows`

**Row:** Simpler PCSS Shadows (`simpler_pcss_shadows`) · **File:** [`PcssShadows.cs`](features/PcssShadows.cs)

With the game's soft shadows (PCSS), each pixel searches the shadow cascades for blockers as far as the widest penumbra
the sun casts, 1 m: hundreds of texels in the cascades near the camera, 16 taps that miss the GPU's caches. The hook
ends the search at 32 texels, a limit the port's shader edit ([`pcss-shadows.edits`](features/pcss-shadows.edits))
reads; cascades whose texels are 3 cm or more search as before.

On an M5 at the Quality preset, with the edit that skips shadows where there is no sunlight already in, it takes about 8
% off the GPU time of grass (fur 32.4 -> 29.7 ms) and 3 % off views with shadows near the camera; the cockpit doesn't
change. A penumbra is about 1/200 of its caster's height, so in the three nearest cascades a shadow cast from more than
about 8, 30 or 85 m above can get a sharper edge; none of the views tried showed a change.

### `BakedMilkyWay`

**Row:** Baked Milky Way (`baked_milky_way`) · **File:** [`BakedMilkyWay.cs`](features/BakedMilkyWay.cs)

`MilkyWay.frag` works out the Milky Way's dust clouds for every pixel of its band from the view direction alone, about
90 lookups of a noise texture each, 1-2 ms of a frame with much sky on an M5 (5-7 at the game's Milky Way Quality
Ultra).

The hook bakes the clouds once into an 8192 x 512 strip over the band (8 MB), and again when the game's Milky Way
Quality changes; with the port's shader edit ([`baked-milky-way.edits`](features/baked-milky-way.edits)) the shader
reads the clouds from the strip.

At the default field of view (50°) on a Retina display a texel of the strip is about 1.7 pixels, and the sky's pixels
change by at most 1 of 255 in the views tried; zoomed in or in a larger window the clouds' finest grain can look softer.
With the strip, at the Performance and Balanced presets, Milky Way Quality High costs what Low and Medium do (every view
within 0.1 ms; Ultra not measured).

### `TumblingPhysics`

**Row:** Lighter Tumbling Physics (`lighter_tumbling_physics`) · **File:**
[`TumblingPhysics.cs`](features/TumblingPhysics.cs)

`PhysicsStates.ComputeTimestep` limits a vehicle's step so that it turns at most 30 degrees, but computes the limit as
(pi/6)^2 / w^2, the square of the time that turn takes: above 16.5 rad/s every step is the 1 ms minimum, for the whole
physics bubble. `KinematicStates.ClampVelocities` caps a spin at 5236 rad/s, which a piece of a breaking booster can
reach.

In free flight the hook gives the limit its square root, at most 1/60 s and never shorter than the game's, so from about
4 rad/s up, a tumble takes steps of up to 30 degrees; the spin cap becomes 200 rad/s. A vehicle with ground or water
contact keeps the game's step: its g-load decides whether it breaks, and depends on the step.

With four rockets launched in turn at x32, physics substeps fall from 85,000-310,000 to 36,000-39,000 and the worst
vehicle job from up to 324 ms to 71-76 ms. A rocket spun at 3, 8 or 30 rad/s falls and breaks up on landing as without
it, with no piece through the ground in 24 landings; at 1000 rad/s it loses the spin above the cap at once.

**Pieces in warp.** A blast gives a small piece a spin of 100-200 rad/s, which the thin air on the way down barely
slows, so with the square root a bubble still steps every 3-5 ms while such pieces fall. From x8, a piece (as in
[`DebrisSettle`](#debrissettle)) whose spin sets its step, in free flight with no chute, takes the step it would take
without the spin: at most 1 s, and a quarter of its clearance (its height over the ground or sea, less its bounding
radius and 50 m) at its speed. Three guards keep such steps stable: a bubble whose constraint simulation runs keeps the
square root's step; on a step that turns a piece more than 1.5 rad, the panels' moment can only slow the spin; and after
a longer step the piece's rotational energy is no higher than before it.

The Warp Test on an M5, five games a side, with Lighter Tumbling Physics and Debris Settles in Warp on, the pieces'
longer steps against the square root alone: falling x16 -> about x365,000 (500 game seconds of the part -> about 11
million), debris x260 -> about x340,000; frames over 100 ms in the falling part 4-8 -> 12-19 a game (its worst 0.1-0.3
-> 0.3-0.5 s), in debris 9-19 -> 6-10; no crash in ten games.

### `CloudSteps`

**Row:** Fewer Cloud Steps (`fewer_cloud_steps`) · **File:** [`CloudSteps.cs`](features/CloudSteps.cs)

`RaymarchCloud.comp` steps through a cloud layer at the layer's step size plus a share of the distance from the camera,
up to its largest step (Earth's lower layer: 70 m + 0.006 x the distance, at most 1.5 km; the upper one 110 m + 0.0044
x, at most 4.5 km). The hook makes the step size and the distance's share 1.5 times as large and keeps the largest step,
so the march takes fewer steps where they stay below it: the lower layer within about 150 km of the camera, the upper
one within about 650 km.

On an M5, two games a side: at the game's own settings a launch 6 % faster, the rocket from above 4 %, Earth's cloud
views 0.5-1.7 ms (the march itself is 4-6 ms of them); at the Balanced preset a launch 4 % and Earth's clouds over the
sea 4 % faster. In still views about 0.6 % of pixels move by more than 8 of 255, against 0.2 % between two runs of the
game's own.

### `CloudLightSamples`

**Row:** Fewer Cloud Light Samples (`fewer_cloud_light_samples`) · **File:**
[`CloudLightSamples.cs`](features/CloudLightSamples.cs)

At each step of `RaymarchCloud.comp`'s march through a cloud, `GetDensityToLight` adds up the cloud toward the sun from
the layer's light samples a light step apart (Earth's lower layer 4 over 1.2 km, its upper layer 2 over 1.4 km), then
from the cloud shadow volume, starting one step past the last sample. With the hook, the port's shader edit
([`cloud-light-samples.edits`](features/cloud-light-samples.edits)) takes one sample at the same step: the near cloud's
own shading and the step before the volume stay, and the cloud the other samples covered comes from the volume, which is
coarser.

On an M5 at the Balanced preset, Earth, five games a side: a launch 5 % faster (1.0 ms), Earth's cloud views 1-4 %
(0.2-0.6 ms), the rocket from above 3 %. The brightness is the same and the clouds' shading a little softer (from above
13 % of pixels move by more than 8 of 255, at the pad 1.9 %); filmed in a descent through the clouds, 3.6 % more frames,
no added flicker or grain.

It acts only on layers whose light step is at most 5 km (Earth's 300 and 700 m, Venus' and Titan's 350 m, Mars' dust 3.3
km): Mars' views kept their look, Venus and Titan were not looked at. Jupiter's step is 20 km: with one sample the
sunlit sides of its cloud towers went dark.

### `FlatClouds`

**Row:** Flat Clouds in High Orbit (`flat_clouds_in_high_orbit`) · **File:** [`FlatClouds.cs`](features/FlatClouds.cs)

Seen from orbit, a world's clouds change from the volumetric march to a flat 2D layer across a band of altitudes set in
its data, with both drawn inside it. Earth's band is 500-1,500 km, so the frame pays for both from 500 km up and is at
its slowest there. The hook gives Earth the band 600-700 km: below 500 km the clouds are as they were, from 500 to
600 km the volumetric clouds alone (without the part of the 2D layer the game blends in there), from 700 km the 2D
layer alone. The 2D layer was looked at from 400 to 800 km: from 400-500 km it is visibly blurred, loses the small
clouds and shows seams. Other worlds keep their bands.

On an M5 at Quality, 5 sessions a side: 6-8 ms (28-33 %) a frame from 700 to 800 km, about 1 ms (4-5 %) at 600 km,
nothing below 500 km. From 700 km the clouds are softer and wispier, with a little more cover, than the volumetric
ones, and the shadows they cast on the ground and sea lose their fine detail, as the game's do from 1,500 km.

### `SmokeSteps`

**Row:** Fewer Smoke Steps (`fewer_smoke_steps`) · **File:** [`SmokeSteps.cs`](features/SmokeSteps.cs)

`RaymarchVolumetricTrail.comp` steps through rocket smoke at 0.075 of the plume's radius plus a share of the distance,
and every step in the smoke marches toward the sun for its self-shadow. With the hook, the port's shader edit
([`smoke-steps.edits`](features/smoke-steps.edits)) steps 0.15 of the radius through trails and 0.1125 through explosion
gas; the distance's share stays.

On an M5, five games a side at the Balanced preset: the explosion 6 % faster and the rocket seen from above 4 %, the
other views within noise. Still shots of the Mixed Test: the launch's plume moves 1.3-1.7 % of 16 px blocks against its
1 % limit (the billows' detail), the others the same; filmed in motion at 1:1, the explosion and the rocket from above
keep their look (the game's own upscaler blocks in the trail either way).

### `SmokeShading`

**Row:** Simpler Smoke Shading (`simpler_smoke_shading`) · **File:** [`SmokeShading.cs`](features/SmokeShading.cs)

At every step with gas, `RaymarchVolumetricTrail.comp` marches toward the sun for the shadow the smoke casts on itself
(`DensityToLight`), about half the march's cost. The port's shader edit
([`smoke-shading.edits`](features/smoke-shading.edits)) adds six passes that lay a grid over the smoke each frame (2048
columns over the screen rectangle the smoke covers, 64 slices over its distances) and work out that shadow once a cell,
with the game's own `DensityToLight`, only where there is gas in front of where the view turns opaque; the march reads
it there instead. A cell takes one light ray at a step's middle, and three in all, spread over the step, where the first
finds deep shadow (the smoke's, the plume's or the clouds'): in thick gas one fixed ray makes broad patches of light
jump from frame to frame. The hook builds the passes from the march's shader and dispatches them before the march; the
rest of the march (the gas, its steps, the flames' glow) is the game's. If the passes or the march fail to build or
record, the game's own march takes over; if the driver leaves out a pass it can't translate, the march shades the smoke
without its self-shadow.

On an M5 at a fresh install's settings, five games a side, with four light rays where three now run (as fast or faster):
the ground cloud of a launch about 4.5 ms (7 %) faster, the explosion at 15 and 40 s 1.3 and 1.9 ms (3-4 %), the plume
at 30 s 0.3 ms; the young plume at 15 s up to 0.9 ms (3 %) slower, the extra light rays' cost. The smoke's shape and
glow are the game's; its shading is a little smoother (the billows' fine self-shadow). Filmed at 1:1, the explosion and
the plume change from frame to frame as much as the game's own films do, the ground cloud's light 0-11 % more over its
stretches.

### `OrbitAmbientOcclusion`

**Row:** No Orbit Ambient Occlusion (`no_orbit_ambient_occlusion`) · **File:**
[`OrbitAmbientOcclusion.cs`](features/OrbitAmbientOcclusion.cs)

The game's ambient occlusion (FidelityFX CACAO, five passes over the screen) runs wherever the camera is, also from
orbit, where all it reaches is terrain hundreds of kilometres below. With the camera between 100 km and 80,000 km
above the body it is near (past that the game names no nearby body) and no vessel within 5 km of it, the hook takes
the game's own path for a frame without ambient occlusion (its orthographic case): the output marked invalid, so the
shaders read the neutral texture, and no passes. A vessel close by keeps its shading.

On an M5 at Quality, 5 sessions a side: 0.8-1.0 ms (4-11 %) a frame from 400 km to 36,000 km, the GPU's energy a frame
14-15 % lower from 10,000 km out; at 200 km, where the cloud volumes take the frame, no change measured. The image
changes very little: 0.05-0.1 % of the pixels at 400 km, small creases in the land a little lighter, and none to see
from 2,000 km out.

### `CloudShadows`

**Row:** Fewer Cloud Shadow Updates (`fewer_cloud_shadow_updates`) · **File:**
[`CloudShadows.cs`](features/CloudShadows.cs)

`CloudShadowVolume.UpdateVolumeDensity` refreshes 24 slices of the cloud shadow volume per frame (8 for ambient light),
and since KSA 5901 `UpdateLightingVolumes` refreshes 4 of the cloud lighting volumes' 128 slices. The hook lowers the
shadow volume's slices to 6 and 2 and lets only every fourth call of `UpdateLightingVolumes` through (a full rebuild
always goes through), so the lighting volumes follow the clouds in 128 frames instead of 32. A call that goes through
blends with the weight four calls in a row would add up to, which keeps the 10 s the game's blend takes (since KSA
5949).

The lighting volumes' pass goes from 0.44-0.60 ms a frame to 0.10-0.15 ms (KSA 5901, Mixed at the game's defaults: the
frame 2 % faster in the kitten and cockpit views). Both volumes converge to the same image; the shadows take about 4
times longer to follow moving clouds and the sun. In orbit, Lighter Orbit Cloud Shadows decides the refresh instead
([`OrbitCloudShadows`](#orbitcloudshadows)).

### `DebrisSettle`

**Row:** Debris Settles in Warp (`debris_settles_in_warp`) · **File:** [`DebrisSettle.cs`](features/DebrisSettle.cs)

Time warp stops at what the slowest physics bubble can do, and pieces nobody flies decide that more than anything else:
a pile that hasn't come to rest holds warp at about x70-100 whatever is asked, and a pair coasting in orbit stalls the
game for tens of seconds. A piece is what `PartFailure.IsExpendable` means (nobody flies it, no crew is on it, which
also covers spent stages and the parts of a breakup the game doesn't mark as debris), with no engine firing.

The hook brings pieces to rest and keeps them from limiting the physics step, with one rule for each thing measured to
hold warp back. The rules act from x8, some from a higher warp, and the last at any speed:

- **Settling:** a piece over a body, not in water, sleeps sooner than the game's 255 quiet steps of its whole pile, and
  one asleep whose contacts reach the ground is Landed.
- **Touching, from x64:** a piece still touching the ground 6 game seconds after its first touch is Landed and asleep.
- **At sea, from x64:** at its first touch of the water a piece is Floating, or Bottomed on the seabed if it is denser
  than the water or the water is too shallow to float it.
- **Settled pieces:** a piece at rest on a surface gets no terrain search for its orbit.
- **Pairs in a bubble:** pieces on rails and Landed vehicles don't hold their bubble to 1/60 s steps, and from x1024 no
  vehicles on rails do.
- **Pairs of bubbles:** two bubbles of pieces or of Landed vehicles don't merge, a piece's bubble merges only with what
  is within 5 km, and from 2 s steps any bubble only with what is within 50 km.
- **Falling pieces:** a piece in flight steps at most a quarter of its clearance at its speed, never under 1/60 s, so it
  doesn't pass the ground within one step.
- **Sunk pieces, at any speed:** a piece more than 100 m below the body's lowest terrain is removed.

A piece a camera follows, or one a vehicle somebody flies touches, isn't stopped on the ground or at sea. A stop doesn't
read as an impact, but a piece that hits the water at 200 kPa of dynamic pressure or more still breaks up. Saved and
loaded, a settled crash stays where it lay.

Measured:

- A ship in orbit, x524288 asked, on an M5, the game's own -> this row with the tumbling physics and warp cloud shadows,
  best 5 s and worst vehicle job: 18 rockets blown up in orbit x8000, 36 s -> x550000, 0.1 s; 60 of them (about 725
  pieces) x7000, 1.3 s -> x540000, 0.6 s; 12 dropped on Luna x8 -> x530000, 0.15 s.
- The Warp Test's falling part, with Lighter Tumbling Physics: 66-73 frames over 100 ms a game when a piece at sea is
  stopped only after 6 game seconds, as on the ground; 12-19 when it is stopped at its first touch and falling pieces
  take the shorter step.
- The Warp Test on an M5, five games a side, with Lighter Tumbling Physics, without -> with the falling pieces' step:
  about 50 pieces under the ground a game -> 0-5, all at x1 before the warp; the falling part's warp 6 % higher (its P99
  frame 56 -> 45 ms); in debris, frames over 1 s 0-2 a game -> none (its worst 0.7-2.0 -> 0.2-0.9 s).

### `SkyLighting`

**Row:** Fewer Sky Lighting Updates (`fewer_sky_lighting_updates`) · **File:**
[`SkyLighting.cs`](features/SkyLighting.cs)

Since KSA 5801 each view that draws an atmosphere filters its sky every frame into a prefiltered sky LUT
(`AtmosphereRenderer.RenderPrefilteredSkyLut`, 64 x 64 x 6 texels): the sky light of the terrain, grass, buildings and
vessels within 10 km of the camera and the ocean's sky reflection at any distance, at the same cost at every resolution.

The hook filters it every fourth frame, and at once for a view's new LUT, another atmosphere, or a camera that has moved
more than 1 km, relative to the planet's centre, since the last update (a cut, a jump, a vessel switch, and the planet's
turning, which moves the sun: every frame at high warp). Between updates the sky light and the ocean's sky reflection
trail by up to three frames; with the game paused and the camera still, the image is the game's.

On an M5, five games a side at the Balanced preset, it saves about 0.2 ms, 1 % of the frame in the Mixed Test's kitten
and cockpit views (the others within noise).

### `WarpCloudShadows`

**Row:** Lighter Warp Cloud Shadows (`lighter_warp_cloud_shadows`) · **File:**
[`WarpCloudShadows.cs`](features/WarpCloudShadows.cs)

`CloudShadowVolume.MoveVolume` asks for a full rebuild, all 256 slices of the shadow volumes and not 24 (and since KSA
5901 all 128 of the cloud lighting volumes and not 4), when the camera is more than 75 % of the volume's reach from
where the volume was last placed. At very high warp in low orbit that is every frame, about 40 ms of GPU time on an M5
in KSA 5801 (the shadow volumes alone), and below 30 fps the game loses warp speed.

When a rebuild is asked for within 0.5 s of the last request, the hook refreshes the usual slices instead; a single jump
of the camera still gets its full rebuild. In a capsule over Earth, about 15 fps became 40-55 at x8192 and above. During
warp most slices hold another place's shadows and cloud light, which reach the ground, the clouds, godrays and vessels;
after it the shadows and the cloud light are right within about 32 frames (4 times that with
`fewer_cloud_shadow_updates`).

### `CrewPortraits`

**Rows:** Skip Hidden Crew Portraits (`skip_hidden_crew_portraits`), Crew Portraits at 15 FPS
(`crew_portraits_at_15_fps`) · **File:** [`CrewPortraits.cs`](features/CrewPortraits.cs)

The faces in the crew panel are two 128 x 128 views of their own (0.4 to 0.8 ms a frame), drawn every frame while the
vessel has crew, also when the panel isn't on screen (UI hidden, map view). With `skip_hidden_crew_portraits`, the hook
hides a portrait's view for the frame unless the panel was drawn in the previous one; the panel keeps the view's last
image. `crew_portraits_at_15_fps` also refreshes the portraits at most 15 times a second. With both off the game draws
them as it does without the hook. The settings change while the game runs.

### `TrailCaches`

**Row:** none (the experiment `trail_caches`) · **File:** [`TrailCaches.cs`](features/TrailCaches.cs)

With `trail_caches` set, a setting of the file's Experiments, the hook sets the atlas budgets of the smoke's 16, 8 and 4
texel volume caches (the game's 8 MiB each) and the fewest segments a cell needs to get one (33). Which cells are baked
changes, so the smoke's pixels change.

### `PlumeShadows`

**Row:** Lighter Plume Shadows (`lighter_plume_shadows`) · **File:** [`PlumeShadows.cs`](features/PlumeShadows.cs)

With its Plume trail shadows setting on, the game draws the smoke's density as seen from the sun into 8 shadow cascades
of 384^2 out to 20 km. With `lighter_plume_shadows` on, the hook makes them 4 of 128^2 out to 3 km; `trail_shadows`, a
setting of the file's Experiments, sets them directly.

On an M5, five games a side at the Balanced preset, the Mixed Test's liftoff, view from above and explosion are 2-4 %
faster, the other views within noise. The smoke's shadows on the ground are coarser and end 3 km from the camera; the
raymarch's own self-shadow samples stay, so smoke beyond the cascades is still shaded.

### `RenderScale`

**Rows:** MetalFX (`upscaling`), Render Scale (`render_scale`), Skip Game Anti-Aliasing (`skip_game_anti_aliasing`),
Steady Frame Rate (`steady_frame_rate`), Dynamic Resolution (`dynamic_resolution`) · **Files:**
[`RenderScale.cs`](features/RenderScale.cs), [`Upscale.cs`](features/Upscale.cs),
[`DynamicResolution.cs`](features/DynamicResolution.cs)

The app is marked `NSHighResolutionCapable`, so the swapchain has the display's pixels, while the window, the mouse and
the UI's layout are in points. Without the hook the game draws everything at the display's pixels: about 2-3 times the
GPU work on a Retina display, and the Vehicle Editor's panels off the screen. The hook is three files, whose headers
have the whole mechanism:

- **[`RenderScale.cs`](features/RenderScale.cs)** renders the main view at `render_scale` of the window's size in
  points, and the final composite scales it up to the swapchain: with MetalFX, or with its own stretch, filtered. The
  cameras keep the window's size, and what the shaders see as the screen size is the render size. Pixel sizes measured
  on the window (the sun's glow, the bloom's blur, star and planet discs, ground clutter's level of detail) are
  converted: the sun's radius and the bloom by the hook, the rest by the port's shader edits
  ([`window-size.edits`](features/window-size.edits)). UI code sees the window's size ([`UiViewSize`](#uiviewsize)).
- **[`Upscale.cs`](features/Upscale.cs)** calls the driver's MetalFX entry points
  ([MetalFX](../driver/README.md#metalfx)): the upscale before the final composite, with a sub-pixel jitter, the game's
  exposure and reprojections computed in double; a history for the cockpit's ray-traced lighting, whose rays take the
  jittered projection and the jitter's frame as their seed ([`upscale.edits`](features/upscale.edits)); and, with frame
  interpolation, the mark where the UI starts. Under MetalFX temporal, `skip_game_anti_aliasing` gives the game one
  sample (its MSAA x2 cost 1-3 ms on an M5 and left dark specks on Earth's views); CMAA2 is off with either upscaler.
- **[`DynamicResolution.cs`](features/DynamicResolution.cs)** serves Dynamic Resolution (or the experiment
  `dynamic_level`): the driver draws the main view at a level of the render size each frame ([dynamic
  resolution](../driver/resources/dynamicresolution.mm)), and the file gives that level's size to what the game works
  out from the view's size itself: the clouds' upscaling data, the ambient occlusion's constants, the exhausts' pass
  sizes, the atmosphere's start pixel, the screen-space particles' grid, the cockpit's ray tracing's image sizes, the
  bloom's last step. If one of them can't take it, no level is drawn. The driver picks the level when the frame starts;
  Steady Frame Rate's rate steps there too, with or without MetalFX.

On a display without Retina at a render scale of 1 the game draws as it does without the hook.

### `HudFit`

**Row:** Fit HUD to Display (`fit_hud_to_display`) · **File:** [`HudFit.cs`](features/HudFit.cs)

The game lays out its flight HUD in fractions of the window's height, and since KSA 5901 the text of the hosted panels
(resources, staging, crew, burn) in proportion to the window's height too: a window shrinks the HUD, and its panels
overlap on a display narrower than 16:9 (a MacBook's is 16:10).

With `fit_hud_to_display`, the HUD's sizes belong to the display the window is on (with Fit Below the Notch on, the part
of the display below the notch: [`NotchFit`](#notchfit)) and its positions to the window; on a display narrower than
16:9 the sizes also shrink by the display's aspect / (16/9). Fullscreen, the HUD is the 16:9 layout scaled to the
display's width. A window has the same panels at the same places in proportion to it, and a small one overlaps them. The
setting changes while the game runs.

### `NotchFit`

**Row:** Fit Below the Notch (`fit_below_the_notch`) · **File:** [`NotchFit.cs`](features/NotchFit.cs)

On a display with a camera notch, Borderless and Fullscreen put the window's top row beside the camera, where the game's
menu and the HUD's top panels lose their middle. The [GLFW shim](../shims/glfw/cover.m) places a window that covers its
screen; with `fit_below_the_notch` the window takes the screen below the notch (`NSScreen.safeAreaInsets`, 32 points on
a 14" MacBook Pro: 1512 x 950), and a black window of the same level fills the screen behind it and takes the clicks
beside the notch. The hook passes the setting to the shim, when the game starts and after an Apply that changes it, and
[`HudFit`](#hudfit) fits the HUD to the part below the notch.

A fresh install has no Resolution, and `GameSettings.ApplyTo` saves the window's size as one: the hook first gives such
settings the selected screen's mode, not the size below the notch, which no display mode has. The benchmark's fixed
settings leave the row off, so its runs keep the display's whole size.

### `ResolutionList`

**Row:** none (always on) · **File:** [`ResolutionList.cs`](features/ResolutionList.cs)

The Display tab's Resolution lists sizes in points (`ScreenResolution`, from GLFW's video modes), so on a 14" MacBook
Pro its largest size reads 1512 x 982. The hook shows each size in pixels and marks the one that fills the display's own
pixels (3024 x 1964 native); the game still matches and saves the sizes in points. The [GLFW
shim](../shims/glfw/glfw_shim.c) decides which sizes are listed.

In the game, picking another Screen keeps the old one's Resolution and Refresh Rate, which the new list may not have:
the hook sets a size or rate the new screen lacks to its native size (else its desktop's) and its highest rate at that
size.

### `light-under-clouds.edits`

**Row:** Simpler Light Under Clouds (`simpler_light_under_clouds`) · **File:**
[`light-under-clouds.edits`](features/light-under-clouds.edits)

Every lit surface under the clouds (the terrain, the sea, vessels, buildings) reads the light the clouds give it from
three cloud lighting volumes in `ApplyCloudLighting` (`Common/CloudLighting.glsl`), each with a smooth tricubic filter
of 8 trilinear taps: 24 lookups a pixel. The edit reads each with one trilinear lookup where
`PORT_SIMPLER_LIGHT_UNDER_CLOUDS` is true, which the driver leaves true only with the row on
([the driver](../driver/README.md#shaders)); off, the game's filter, without porting the game again.

On an M5 at a fresh install's settings, Earth's cloud views, five games a side: the frame 1.1-1.7 ms (4-5 %) faster
looking along the cloud deck and flying over it, 0.3 ms from orbit, nothing in a view of nearby clouds; GPU energy a
frame 4-6 % lower. Filmed in the clouds against two films of the game, the light under the clouds differs by about 1.5
times what separates the game's own films, with the same brightness and no added flicker.

### `distant-clutter.edits`

**Row:** Simpler Distant Clutter (`simpler_distant_clutter`) · **File:**
[`distant-clutter.edits`](features/distant-clutter.edits)

The ground clutter's cull (`Planet/GroundClutter/CullInstances.comp`) picks each object's level of detail by its
projected radius in pixels against its levels' `MinScreenSize`, for the main view and, by shadow texels, for the
shadow cascades. The pixels are the window's, also under render scale
([`window-size.edits`](features/window-size.edits)), so on a Retina display the detailed meshes reach twice as far as
on a non-Retina display of the same size in points. Earth's trees have three leaf meshes (512, 316 and 256 pixels),
then cards (96 and below); grass and rocks have meshes at all five levels. The edit picks among levels 0-2 by half the
size on screen where `PORT_SIMPLER_DISTANT_CLUTTER` is true, which the driver leaves true only with the row on ([the
driver](../driver/README.md#shaders)); the switch past level 2, to the trees' cards, stays the game's. A check skips
the edit when the game's clutter has other than five levels.

On an M5 at Balanced with Dynamic Resolution off, KSA 6067, the Mixed Test, five games a side: the liftoff 45.0 ->
41.2 ms on the GPU (8 %; one game with the row on had a pass at 54 ms while the Mac swapped, the others 39.7-43.2
against 42.0-45.7), its ground clutter 16.0 -> 13.1 ms (a profile), the same image; the other views within 1 %. In
earth6's forest at ground level the clutter 12.3 -> 11.9 ms, the frame within noise, the trees some 50-150 m away with
slightly thinner leaves (3 % of pixels changed). Filmed flying through the forest and over its canopy against two
films of the game: no popping, and about 3 % more change from frame to frame in the canopy, where the game's two films
differ by under 0.5 %.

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
| `@@ needs <id>...` | every step | made only when those steps held (`[FIXED]` or `[OK]`); otherwise skipped (`[SKIP]`, which a check doesn't print). A group's files are read by name, each after the files whose steps it needs |
| `@@ find` | edit | the text to replace: exactly once in the shader |
| `@@ replace` | edit | its replacement; a `// macOS port:` comment says why, unless the change speaks for itself |
| `@@ earlier` | edit | what an earlier version of the port made of `find`: replaced too, in an app ported with it; one per earlier version (the longest found is replaced) |
| `@@ done-if <text>` | edit | the shader holds this already (the game fixed it, or another wording of the edit): `[OK]` |
| `@@ done-if-line <text>` | edit | as `done-if`, for a line that starts with this text (after its indentation): not in a comment |
| `@@ contains [<shader>]` | check | text the shader, or another one, must contain |
| `@@ counts [<shader>] <word>=<n>[,<n>...]...` | check | how often each word may appear: the first number in the game's file, any of them once the file reads the shadow edits' switch (`!PORT_SKIP_UNLIT_SHADOWS` or `(PORT_SKIP_UNLIT_SHADOWS &&`) |
| `@@ text` | file | the whole file |

An edit goes, in this order: its replacement there already is `[OK]`; an earlier version's replacement there once is
replaced (`[FIXED] updated:`); `done-if` (or `done-if-line`) there is `[OK]`; `find` there once is replaced (`[FIXED]`);
anything else is `[WARN]`. Edits keep a shader's line endings (CRLF) and every other byte. A **check** makes sure the
code that uses what an edit skips still reads as it does here; it prints only when it fails (`[WARN]`), and the edits
that need it are then skipped. A **code** step (`@@ code <id> <shader>`) is an edit the port's program makes in code:
`baked-milky-way` ([`features/port/BakedMilkyWay.cs`](features/port/BakedMilkyWay.cs)) moves a whole block of the
shader. A **file** step (`@@ file <id> <path>`) writes a shader of the port's own, which no KSA version has, whole:
`[FIXED]` where it was missing or differed (a newer port's), `[OK]` where it already holds the text.

## Writing a shader edit

1. Find the smallest text that identifies the place, exactly once in the shader.
2. For an edit that skips work, add a check of the code that uses what it skips, and make the edit need it: a KSA
   version that changed that code keeps the game's image.
3. For an edit that needs another (a declaration), make it need that one: without it the shader would not compile.
4. Port the game into a test app and run it again: the first run prints `[FIXED]`, the second only `[OK]`.
5. When an edit's replacement changes, keep the old one as another `@@ earlier`, so an app ported with any of them
   gets the new one.
