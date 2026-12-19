# The port settings

One table, [`port-settings.txt`](port-settings.txt), holds every port setting: its key, type and default, what it needs,
when it applies, what does it (the driver, the KTX shim, a hook), its values in the Mac Port tab's presets and with Auto
Memory Saving on, and its row in the tab with its tag and help. The table's header explains its columns. Everything else
that knows about a setting reads the table or is made from it. Three of its sections are only in `port-settings.toml`,
not in the tab: Troubleshooting, Diagnostics and Experiments.

A setting has one name, its key, and its environment variable is `KSA_MTL_` and the key in capitals:
`shader_constant_memory` is `KSA_MTL_SHADER_CONSTANT_MEMORY`. Only two settings set Apple's own variable instead, which
Metal reads: `metal_performance_hud` (`MTL_HUD_ENABLED`) and `frame_capture` (`MTL_CAPTURE_ENABLED`). A hook goes by
its class's name, in the table as in the log.

| Path | What it holds |
|---|---|
| [`port-settings.txt`](port-settings.txt) | the table |
| [`AutoMemorySaving.cs`](AutoMemorySaving.cs) | Auto Memory Saving, the second preset ([below](#auto-memory-saving)): the rows the table's `memory` column marks, the tiers, the game's limits with 8 GB or less |
| [`PortSettings.cs`](PortSettings.cs), [`PortSetting.cs`](PortSetting.cs) | the settings in the port's shared library, `KsaPort.Common.dll` ([`../`](../)): the table, `port-settings.toml`, the needs, and the environment the game runs with |
| [`../../build-tools/settings-generator/`](../../build-tools/settings-generator/) | the generator: the file's template, the native code's and the hooks' typed settings, and the checks that keep the repository in step with the table |
| [`../tests/`](../tests/) | the settings' tests |

## The library

`KsaPort.Common.dll` is in the app's `Contents/Resources/Hooks/`, next to the hooks, in its `Benchmark/`, next to the
benchmark's program, and in the port folder's `lib/port-cli/`. Who reads the settings with it:

| Reader | How |
|---|---|
| the hooks' loader ([`../../game/hooks/loader/`](../../game/hooks/loader/)) | reads the table and `port-settings.toml` when the game starts, and sets each setting the file changes as its variable (`PortSettings.Plan`) |
| the hooks ([`../../game/hooks/Settings.cs`](../../game/hooks/Settings.cs)) | read each setting back from its variable (`PortSettings.Load`) |
| the Mac Port tab ([`../../game/hooks/tab/`](../../game/hooks/tab/)) | draws its rows from the table, and writes the values it changes into the file (`PortSettings.Save`) |
| the benchmark's program ([`../../player/benchmark-cli/`](../../player/benchmark-cli/)) | checks `--port` against the table and writes it into the run's file, and `--tab-preset`'s values (`TabPresets`) into the run's files |

A variable already set when the game starts wins over the file. A variable that is unset, holds none of its setting's
values, or belongs to a setting whose needs aren't met means the default.

## The tab's presets

[`TabPresets.cs`](TabPresets.cs) holds the Presets section's cards as data: each one's game settings, by the field
the hooks set and by its key in `settings.toml`, and its column of the table's `presets` (Game Defaults: the game's
own values and the table's defaults). The tab reads it
([`../../game/hooks/tab/Presets.cs`](../../game/hooks/tab/Presets.cs), which checks each key against the game's own
when the game starts), and so does `benchmark.sh --tab-preset`, which writes the same values into a run's files.

## Auto Memory Saving

Auto Memory Saving (`auto_memory_saving`, [`AutoMemorySaving.cs`](AutoMemorySaving.cs)) is the Presets section's
second preset, beside the graphics presets. The Memory section's rows are its own, which the graphics presets never
touch. On, it gives the rows with values in the table's `memory` column the values for this Mac's memory, in three
tiers by `hw.memsize` (`KSA_PORT_MEMORY_GB` stands in for it, to try another tier): 8 GB or less, 16 GB or less, more.
With 8 GB or less it also limits the game's own settings, the terrain and vessel texture caps and both shadow map
sizes to 2048 and the texture streaming budget to 512 MB (`AutoMemorySaving.SmallGame`; on automatic the budget follows
the GPU budget the driver reports, every frame, and with an 8 GB Mac's the solar system tour's footprint is 60-550 MB
higher than at 512). Off, it gives the
rows their defaults, the game's own, and the budget back (`OffRestores`); the texture and shadow sizes stay as they
are, the game's tabs change those.

It acts as a preset does: when switched on or off in the Mac Port tab (its values become pending changes, kept by the
game's Apply), on a fresh install's first start (the loader writes the rows as it makes `port-settings.toml`, and the
hooks' presets limit the game's settings just loaded), on the game's Reset, and in a benchmark run with `--defaults`.
A row changed by hand afterwards keeps its value; while it is on, the tab says how many differ. The launcher, which
runs before the file exists, applies the tier rule to its one setting itself
([`../../game/launcher/`](../../game/launcher/)).

A row Auto Memory Saving sets has three values in the `memory` column, one per tier, the last its default. The tests
check them, that the Memory section's rows are the ones that have them, and that none of those has presets' values.
A Memory row with a cost a player can see (a pause, an effect not shown) has `trade-off` in the `tag` column, an
Extra Performance row that changes time warp has `warp`, and an Optimizations row that improves the picture rather than
the speed has `image`; the tab shows the tag after the row's label.

## Rows that wait

A row whose needs aren't met does nothing, and the tab draws it greyed out, with its tooltip saying what it needs. A row
that needs the row above it in its section (with any rows between them needing it too) is drawn indented under it, on a
line from it: Render Scale and Skip Game Anti-Aliasing under MetalFX, Dynamic Resolution, Lower Rate Under Heavy Load and
Interpolate Above the Limit under Steady Frame Rate, Ray Tracing under Ray Queries. What else a row waits for, one of the game's settings or a row
elsewhere, gets a lock after its label, whose tooltip says what unlocks it.

## Typed settings

The code reads a setting by a name made from its key, typed as the table says, so a setting that isn't in the table
doesn't compile. Two files are made from the table, where they are compiled: the native build makes the header in its
build tree ([`CMakeLists.txt`](../../../CMakeLists.txt)), the hooks' build the C# in their `obj/`
([`KsaMetal.Hooks.csproj`](../../game/hooks/KsaMetal.Hooks.csproj)). Each is written only when it differs, so the code
that reads it is compiled again only then.

| File | Holds |
|---|---|
| `port-settings.h` | `PortSettings`, a field per setting the driver or the KTX shim does (`shaderConstantMemory`, a `bool`), and `portSettingsRead()`, which reads them from their variables with the values the library takes (it doesn't apply needs to a variable set outside the game); the driver keeps them in `kmtlConfig()` ([`../../game/driver/setup/config.mm`](../../game/driver/setup/config.mm)) |
| `Settings.Generated.cs` | a property of the hooks' `Settings` per setting the hooks do (`Settings.TerrainCache`, a `bool`; `Settings.RenderScale`, a `double`): read once when the hooks load, or each time for a live setting |

## The generator

`KsaPort.Tools.SettingsGenerator`
([`../../build-tools/settings-generator/Generate.cs`](../../build-tools/settings-generator/Generate.cs)) is a build
tool, not part of the app, which makes the two typed files and the template. Every build runs its checks before the
.NET projects ([`../../../cmake/port-folder.cmake`](../../../cmake/port-folder.cmake)): it checks the repository
against the table, and the build stops when it isn't in step:

- each setting's `by` column is what the code does: the driver and the KTX shim use the field of each setting it
  names for them and of no other, the hooks the property, and the hook it names is a class marked `[Hook]` and reads
  it (in its class's file, in a class it applies, or as the hook's switch);
- each setting is named by its key in a table row of the README of every component that reads it;
- the code names no `KSA_MTL_` variable the table doesn't have, and every `KSA_*` or `MTL_*` variable a README names
  is in the table or in some code (or is one of Apple's that Metal reads);
- a live setting is read by the hooks, since the tab's Apply only changes what they read;
- every class with a hook's `Apply` is marked `[Hook]`, and the `by` column names only readers the generator knows.

| Command | Does |
|---|---|
| `KsaPort.Tools.SettingsGenerator template <table>` | writes `port-settings.toml`'s template to standard output |
| `KsaPort.Tools.SettingsGenerator header <table> <file>` | writes `port-settings.h` when it differs |
| `KsaPort.Tools.SettingsGenerator hooks <table> <file>` | writes `Settings.Generated.cs` when it differs |
| `KsaPort.Tools.SettingsGenerator check <repository>` | the checks |

## Changing a setting

Edit its line in the table, then build: `./build.sh` makes the typed files and the template, the generator checks the
repository, and the library's tests check the table's rules (values, needs, presets, the kinds the tab draws, a
tooltip's 25 words at most). A new Extra Performance row gets its presets' values in the same line (on in Performance,
the tests check) and goes into its group by them: the rows every preset turns on first, those only Performance does last
(the tests check the order). A row Auto Memory Saving sets its three tier values in the `memory` column, and its key
goes into the README of the code that reads it.
