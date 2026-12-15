# KSA Metal Hooks

The hooks are the part of KSA Metal that changes the game's C# code, in memory, when the game starts, with
[Harmony](https://github.com/pardeike/Harmony). `KSA.dll` stays as it is on disk, and the repository holds only the
hooks' own code. Most of them are patches that make drawing cheaper; the others add the port's part of the game: the
Mac Port tab in the game's settings, a Restart button that works in the app, and the benchmark's runs.

The main README says what the hooks are, in short ([The hooks](../../../README.md#the-hooks)). This file has the
detail: how they load, the rule every hook follows, the hooks' own parts, the settings they read, and how to build
and test a change. What each hook changes in the game is in [`../changes/`](../changes/), with the shader edits.

| Path | What it holds |
|---|---|
| `Hooks.cs` | how the hooks apply: `[Hook]`, which marks one, the phases that order them, and the rule they follow: `Skip`, `Find`, `Fail`, `Guard` |
| `Settings.cs` | the settings as the hooks read them, a typed property each, with `Settings.Generated.cs`, which the build makes from the settings table ([Settings](#settings)) |
| `BenchmarkRun.cs`, `Displays.cs` | the benchmark's runs in the game; a display's desktop mode and pixels, for the Resolution list and the presets |
| `Views.cs`, `TextureImages.cs` | what hooks share: which views the game prepares terrain for, with the flight camera behind a map; a texture's image as `TextureReference.Bind` makes it |
| [`detours/`](detours/) | Harmony patches on generic methods, fixed for arm64, and on methods the hooks' patched methods call |
| [`tab/`](tab/) | the Mac Port tab and its presets |
| [`loader/`](loader/) | the startup hook, which applies the settings and loads the hooks ([How they load](#how-they-load)) |
| [`../changes/`](../changes/) | the changes to the game they apply: fixes, optimizations and features, with their own README |

Each folder of the hooks' assembly is a namespace of its own: `KsaMetal.Hooks.Detours`, `KsaMetal.Hooks.Tab`, and
those of the changes, `KsaMetal.Hooks.Fixes`, `KsaMetal.Hooks.Optimizations`, `KsaMetal.Hooks.Features`; the files
here are `KsaMetal.Hooks`, the root, where the loader finds `KsaMetal.Hooks.Hooks`. The settings table,
`port-settings.toml` and the environment are read by the port settings in the port's shared library
([`../../shared/settings/`](../../shared/settings/)), which the loader and the hooks share.

## How they load

The launcher names `KsaMetal.Hooks.Loader.dll` in `DOTNET_STARTUP_HOOKS`, so .NET runs it before the program it
starts: KSA itself, or a mod loader such as StarMap, which loads KSA into a load context of its own. It runs only in
KSA or the program the launcher started (`KSA_PORT_PROGRAM`), not in .NET programs the game starts. The loader
([`loader/Loader.cs`](loader/Loader.cs)) references nothing of the game. First it applies the port settings
([Settings](#settings)). Then it waits until `KSA.dll` is loaded, loads `KsaMetal.Hooks.dll` into the same load
context and applies it; with the `hooks` setting off it stops after the settings, except for a benchmark run. It loads
no Harmony itself: under StarMap, the hooks use the copy StarMap has already loaded; without StarMap, they find the
app's copy next to them, in `Contents/Resources/Hooks/`, with the port's shared library. The benchmark's director,
which the hooks give every frame, is in `Contents/Resources/Benchmark/`.

## The rule every hook follows

A hook is a class marked `[Hook]` ([`Hooks.cs`](Hooks.cs)), and it goes by the class's name, in the log and in the
settings table. The mark gives its phase and, when a setting turns it on, that setting (`Switch`). The hooks apply
phase by phase, and in a phase in the order of their names; a rule of order between hooks is a phase, which says why
(`Phase`). A hook finds its targets by name and the code it changes by pattern: an instruction it expects exactly
once, or the call that follows a field it knows. Its patches are undone if it stops, and anything else it changes in
the game comes after its last lookup. When something isn't where it expects it, typically after a KSA update, the hook
throws `Skip`; `GenericDetours` and `ModPatchesReachable`, which change Harmony's own code, also do when the Harmony a
mod loader brings isn't the one they know. Everything that hook had changed is undone, and `console.log`, which has a
line for every hook, says so. Some of its lines:

```text
[hooks] Documents: off
[hooks] CloudShadows: off
[hooks] CrewPortraits: on, when shown
[hooks] IdleThreadSleep: on, 0.25 ms
[hooks] LoadingScreenCap: on
[hooks] OceanBlendingSkip: on
[hooks] OverlaySkip: on
[hooks] PcssShadows: off
[hooks] RenderScale: skipped, the game's code changed (the sun's radius not found)
[hooks] TerrainCache: on
[hooks] HiddenPartsSkip: on
[hooks] BenchmarkRun: ready
[hooks] Hdr: on
[hooks] MacPortTab: on
[hooks] Presets: on, Apple M5, 16 GB, memory 16 GB or less
[hooks] Restart: on
```

A hook that throws anything else has a bug of its own: it is undone the same way, and `console.log` says `failed`,
followed by the error and where it happened. While the game runs, the code the game calls of these hooks catches its own
errors the same way (`Hooks.Fail`: the terrain cache, the ocean blending skip, the overlay skip, the godray terrain
shadows skip, the empty cloud space skip, the orbit cloud shadows, the unlit clouds skip, the unseen sun bloom skip, the
orbit ambient occlusion, the smoke shading, the textures loaded once, the far textures, the sounds kept on disk, the
crew portraits, the HUD fit, the notch fit, the SRB flames, the baked Milky Way, the Resolution list, the Mac Port tab's
patches and its presets): the hook says `failed while the game ran`, once, also from a worker thread, and hands the game
its own behaviour from then on. The render scale changes the whole frame and can't hand it back halfway: an error there
reaches the game. The game then runs as it would without that hook; the Mac Port tab shows the settings it does as
unavailable, and a benchmark run fails, so a release can't pass its test with a hook skipped or failed. The patches
change what is drawn and how much work drawing it takes; only the tumbling physics and the debris settling, off by
default, change what the game simulates: a piece that settled stays settled in a save, and one sunk inside a planet is
gone.

A part of a hook that the hook runs on without (`Hooks.Part`: the render scale's bloom and sun glow, MetalFX's cloud
motion, dynamic resolution and its parts, the restart into another system, the debris settling's ground step, the warp
cloud shadows' cloud light sweep) says `off` in the log when the game's code doesn't fit it, and `failed` on an error
of its own, which a benchmark run counts too; the hook stays on.

`Guard` skips a game method's work inside the method, not the call: the hook's condition runs first in the method's
body, after every prefix, and the body returns at once when it says no. Mods' prefixes and postfixes on the method all
run, and their transpilers see the game's own code. A prefix that returns false would skip a mod's prefix too: a mod
that draws from a prefix on the sun bloom would lose its drawing whenever the hook skips the bloom. Several hooks can
guard one method (`TextureReference.Dispose`: Unload Far Textures and Load Textures Once): their conditions run in the
order the hooks apply, and the first that says no skips the rest and the body.

## The hooks' own parts

| Hook | What it is |
|---|---|
| [`Presets`](#presets) | the tab's preset cards, and Auto Memory Saving's part in the game's settings |
| [`MacPortTab`](#macporttab) | the Mac Port tab in the game's settings window |
| [`GenericDetours`](#genericdetours) | mods' Harmony patches on generic methods, fixed for arm64 |
| [`ModPatchesReachable`](#modpatchesreachable) | Harmony patches also run where the methods the hooks patch call them |
| [`BenchmarkRun`](#benchmarkrun) | gives the benchmark's runs every frame |

### `Presets`

**File:** [`Presets.cs`](tab/Presets.cs)

The tab's Performance, Balanced and Quality, and Game Defaults with the same settings at their defaults (a new
`GameSettings`, as the game's Reset makes; the table's defaults): each gives every game setting any of them sets (fields
of `GameSettings` and `GameSettings.Graphics`, found by name when the game starts, each value checked against its type)
and its port settings, the settings table's presets column.

Performance caps the game's terrain textures at 2048 (`TerrainTextureCap`: the planets' textures loaded whole, the
streamed colour maps' finest level, ground clutter; about 0.3 GB less graphics memory in the solar system).

Auto Memory Saving, the second preset ([Auto Memory Saving](../../shared/settings/README.md#auto-memory-saving)), is
drawn with them and is independent of them: its values become pending as a card's do, with 8 GB of memory or less its
limits on the game's texture and shadow sizes apply on top of any card, and a postfix on `GameSettings.LoadFromFile`
applies them on a fresh install's first start (`KSA_PORT_FRESH`).

In Fullscreen each also sets the Resolution to the size of the screen's desktop ([`Displays.cs`](Displays.cs): the GLFW
shim's answer, the display's current mode or, while the game's Fullscreen has it switched, the one it had before), so
the render scale alone sizes the 3D view and the display keeps its mode; Windowed and Borderless keep theirs.

A preset's button sets them on the game's pending copy of its settings and as the tab's pending values, so the game's
pending marks, Apply, Discard and restart popup handle them as any change. The card picked last is kept in the file
(`preset`, saved with Apply, and set to a preset the settings come to match): a * on its name and a footnote under the
cards count the settings that differ from it, and Auto Memory Saving's banner does the same while it is on.

### `MacPortTab`

**Files:** [`MacPortTab.cs`](tab/MacPortTab.cs), [`MacPortWidgets.cs`](tab/MacPortWidgets.cs)

The settings window's rail gets a tab first, in a group of its own (its arrays are read-only fields, so the methods that
read them read longer copies, and `OnDrawUi`'s `NavRail` call draws two groups), whose rows are drawn with the game's
own widgets once the content's body has begun.

The rows come from the table of the port settings (`Contents/Resources/port-settings.txt`), their values from
`port-settings.toml`, and what the game runs with from the environment the loader set.

The tab's pending values go with the game's pending copy of its settings, so the game's pending marks, Apply, Discard,
Reset and Close, and its "restart required on apply" popup, all count them. Apply writes the changed lines into the
file; live settings take effect at once. Under the MetalFX row two boxes give the 3D view's size in pixels, as drawn and
as shown, with the upscaling and render scale shown, worked out as
[`RenderScale.cs`](../changes/features/RenderScale.cs) does.

### `GenericDetours`

**File:** [`GenericDetours.cs`](detours/GenericDetours.cs)

Mods' Harmony patches on generic methods over reference types: on arm64, MonoMod stops at the method's instantiating
stub, so the arguments arrive shifted by one or the patch never runs, and it crashes the game when a mod reads them.

The first hook, so before any mod patches: each detour starts from the shared method, read from the stub's jump. It
changes nothing in the game. It also keeps these patches running after tiered compilation, which x64 doesn't. As on x64,
a patch on `M<string>` also runs for `M<object>`, and of patches on both only the last one runs.

Limits: with arguments on the stack, direct calls skip the patch (the log says so); a shared method returning a struct
through a return buffer, or a virtual method of a generic struct over a reference type, can't be patched (MonoMod's
errors, with or without this); constructors aren't covered; a mod with its own copy of Harmony isn't covered; with the
hooks off, it isn't applied.

### `ModPatchesReachable`

**File:** [`ModPatchesReachable.cs`](detours/ModPatchesReachable.cs)

Harmony patches on the game's methods, a mod's or a hook's, also run where the methods the hooks patch call them.
Harmony compiles a patched method at once, and the JIT inlines the small methods it calls; a mod patches one of those
later, when it loads, and without this its patch doesn't run from there (Sky Fawkes' re-entry gas, built from a postfix
on a method `Program.RenderGame` calls, isn't built). The first patch on such a method builds the hooks' methods that
call it again, once: about 1-30 ms each, while the game loads, and the log names each one. The hooks' own patches build
theirs after the last hook. With no such patch nothing changes, and the game's code stays inlined.

Limits: a method is taken as inlinable at 128 bytes of IL or less, or marked AggressiveInlining; calls a transpiler adds
aren't read, a patch on a generic method may not match its calls, and one on an interface's method misses the calls
through the interface; a mod with its own copy of Harmony isn't covered; with the hooks off, it isn't applied.

### `BenchmarkRun`

**File:** [`BenchmarkRun.cs`](BenchmarkRun.cs)

A postfix on `Program.OnFrame` gives the benchmark's runs every frame ([`../benchmark/Runs.cs`](../benchmark/Runs.cs)),
with the hooks' log, the summary of what they applied and the game's restart: a run starts from the game's first frame
when the game starts with `KSA_BENCH_OUT` naming a run's folder, whose `plan.json` holds the run's plan (`RunPlan`,
written by the benchmark's program), or from the Mac Port tab.

A run in the game that is open saves it (to disk and in memory), sets the world to a new game's through the game's own
loading (`Universe.DeserializeSave`), and loads the saved game again at the end; the run then writes its record and
report in the game's process, as the benchmark's program does for a run it starts
([`Finish.cs`](../../shared/benchmark/Finish.cs)).

## Settings

The hooks, the driver and the shims read environment variables, which the loader sets from `port-settings.toml` when
the game starts ([`loader/PortEnvironment.cs`](loader/PortEnvironment.cs), with the port settings in the shared
library, [`../../shared/settings/`](../../shared/settings/)): a setting's variable is `KSA_MTL_` and its key in
capitals, with 0 for off and 1 for on. One set before the game starts wins over the file, and the Mac Port tab shows
its row as set outside. The loader sets each variable twice, for .NET, which keeps its own copy of the environment,
and with `setenv` for the driver and the shims, which read theirs when the game first uses them. It also sends the
game's output to `console.log` and copies the file's template for a new player. The hooks read their settings through
the library, each as a typed property of [`Settings`](Settings.cs) named after its key (`terrain_cache`:
`Settings.TerrainCache`): a variable that is unset, holds none of the setting's values (`console.log` says which), or
belongs to a setting whose needs aren't met means the default. The table
[`../../shared/settings/port-settings.txt`](../../shared/settings/port-settings.txt) says which hook does each
setting; those of the hooks:

| Setting | Effect |
|---|---|
| `upscaling` | `off`, `metalfx` or `spatial` |
| `render_scale` | 0.5 to 2: a fraction of the window's size in points (it needs `upscaling`) |
| `frame_interpolation` | on: frame interpolation (the driver reads it too) |
| `skip_game_anti_aliasing` | off: with MetalFX, the game's anti-aliasing setting applies (but CMAA2) |
| `steady_frame_rate` | `30`, `40` or `60`: the frame's start calls the driver, which steps the rate, also without MetalFX (the driver paces the frames) |
| `dynamic_resolution`, `dynamic_level` | on, or a level: with MetalFX, the game's own sizes for the main view follow the driver's level each frame (none drawn if one of them can't) |
| `fewer_cloud_steps`, `fewer_cloud_light_samples`, `flat_clouds_in_high_orbit`, `fewer_smoke_steps`, `fewer_cloud_shadow_updates`, `fewer_sky_lighting_updates`, `lighter_warp_cloud_shadows`, `lighter_plume_shadows`, `simpler_pcss_shadows`, `simpler_smoke_shading`, `no_orbit_ambient_occlusion`, `baked_milky_way`, `crew_portraits_at_15_fps`, `lighter_tumbling_physics`, `debris_settles_in_warp` | on: the Extra Performance rows |
| `skip_hidden_crew_portraits`, `fit_hud_to_display`, `fit_below_the_notch` | off: the game's own crew portraits, flight HUD and window beside the camera notch; they change while the game runs |
| `terrain_cache`, `skip_unused_overlays`, `skip_hidden_vessel_parts`, `skip_unused_ocean_blending`, `skip_godray_terrain_shadows`, `skip_empty_cloud_space`, `lighter_orbit_cloud_shadows`, `skip_unlit_clouds`, `skip_unseen_sun_bloom`, `idle_thread_sleep`, `loading_screen_fps_cap`, `smoother_srb_flames` | off: leave out that patch |
| `load_textures_once`, `unload_far_textures`, `release_freed_memory`, `sounds_kept_on_disk` | on: that patch; off, the default: the game's own ([Auto Memory Saving](../../shared/settings/README.md#auto-memory-saving) sets them) |
| `cache_dir` | a folder: KSA Metal's cache, where Sounds Kept on Disk keeps its copies in `sounds/` (default: `~/Library/Caches/Kitten Space Agency`) |
| `idle_thread_sleep_ms` | milliseconds: how long an idle job worker spins before it sleeps (0.25) |
| `trail_caches` | `<large>,<small>,<tiny>[,<segments>]`: the smoke's volume cache budgets in MiB (Experiments; unset: the game's) |
| `trail_shadows` | `<cascades>,<resolution>,<metres>`: the smoke's sun shadow cascades (Experiments; wins over `lighter_plume_shadows`; unset: the game's) |
| `harmony_generic_detours` | off: without generic detours, to tell whether a mod's problem comes from them (Troubleshooting) |
| `keep_mod_patches_reachable` | off: the methods the hooks patch aren't built again when a mod or a hook patches a method they call, to tell whether a mod's problem comes from this (Troubleshooting) |
| `hooks` | off: the game starts without the hooks, but for a benchmark run, which they start |

To find out which patch causes a problem, turn it off in the Mac Port tab (Optimizations, Memory), or set it in the
file.

## Build and test

`./build.sh` builds both assemblies against the KSA it is given, with the shared library and the benchmark
([`../../../cmake/port-folder.cmake`](../../../cmake/port-folder.cmake)): `KSA.dll` and the benchmark's director are
references only. Harmony comes from the `Lib.Harmony` package on nuget.org, pinned in
[`../../../cmake/dependencies.cmake`](../../../cmake/dependencies.cmake).

Before them, the build runs the port settings' generator's checks of the table against the hooks
([`../../shared/settings/`](../../shared/settings/)): the hooks it names exist and read the settings it says
they do; the build stops when they don't.

For the patches, the benchmark is the test. `--port` changes a port setting for one run, and the report lists the port
settings and what the hooks did:

```bash
./benchmark.sh --defaults --port hooks=false              # without the patches
./benchmark.sh --defaults --compare last                  # with them: faster, the same screenshots
./benchmark.sh measure --ab terrain_cache=false           # one of them against its absence, part by part
./benchmark.sh --port upscaling=metalfx --port render_scale=0.5 --set antialiasing=Disabled
```

To see the game's code a patch works on, Harmony's `PatchProcessor.GetOriginalInstructions` lists a method's IL.
