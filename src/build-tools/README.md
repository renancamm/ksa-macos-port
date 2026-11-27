# The build's generators

Two small .NET programs the build runs before it compiles what they make. Neither is part of the app or of the port
folder. Each writes its files into the build tree (`deps/build/`), only when they differ, so that what is compiled from
them is compiled again only then; [`CONTRIBUTING.md`](../../CONTRIBUTING.md#the-build) lists the files.

| Generator | Makes | From | Described in |
|---|---|---|---|
| [`settings-generator/`](settings-generator/) (`KsaPort.Tools.SettingsGenerator`) | `port-settings.h` for the native code, `Settings.Generated.cs` for the hooks and the template of `port-settings.toml`; it also checks the repository against the table | the settings table, [`port-settings.txt`](../shared/settings/port-settings.txt) | [The generator](../shared/settings/README.md#the-generator) |
| [`entries-generator/`](entries-generator/) (`KsaPort.Tools.EntriesGenerator`) | `entries.inc`, the names the driver's `vkGetInstanceProcAddr` and `vkGetDeviceProcAddr` answer | Vulkan's registry (`vk.xml`), the driver's sources and [`setup/aliases.txt`](../game/driver/setup/aliases.txt) | [Source files](../game/driver/README.md#source-files) |

Each one's commands and arguments are in the comment at the top of its `Generate.cs`. Both exit with 1 on a problem (a
check that fails, a function the registry doesn't know), which stops the build.
