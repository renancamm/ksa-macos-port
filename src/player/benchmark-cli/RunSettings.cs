// A run's documents folder and settings (BenchmarkRun, Run.cs): your settings.toml with the start and the preset on
// top, --tab-preset, --settings, --set, --defaults, and the port settings with --tab-preset and --port.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using KsaPort.Common;

namespace KsaMetal.Benchmark.Cli;

public static partial class Program
{
    private sealed partial class BenchmarkRun
    {
        // 1. The game's documents folder for the run, made fresh: the game alone (none of your mods, so they neither change
        //    the numbers nor stop the game from starting; the director adds the benchmark's vehicles from the app)
        private void Prepare()
        {
            if (Directory.Exists(_instance))
                Directory.Delete(_instance, true);
            Directory.CreateDirectory(_instance);
            File.WriteAllText(Path.Combine(_instance, "manifest.toml"), "[[mods]]\nid = \"Core\"\nenabled = true\n");

            // The run's settings: yours, with the preset on top
            _settings = Path.Combine(_instance, "settings.toml");
            File.Copy(Path.Combine(Yours, "settings.toml"), _settings);
            // The game starts straight into a new game of the chosen system, without its system menu, update popup,
            // changelog or name labels, with the camera on the game's test vessel in orbit (a testing start, the one that
            // keeps the system's vehicles), with the game's rules of a new game: radiation, life support and the need of a
            // signal on, and time warp stopping at every warning
            var start = new List<string> { "selectSystemOnStart=false", $"lastSystemId=\"{SystemId}\"", "startGameType=\"Testing\"",
                "startVehicle=\"Rocket\"", "startParent=\"Earth\"", "startSituation=\"RocketStartingSituation\"", "checkForUpdates=false",
                "displayChangelogOnChange=false", "celestialNames=false", "locationNames=false", "system.startRadiation=true",
                "system.startLifeSupport=true", "system.startRequireSignal=true", "simulation.warpStopProbePowerLow=true",
                "simulation.warpStopProbeControlLost=true", "simulation.warpStopSignalLostBeforeBurn=true",
                "simulation.warpStopBurnWontUpload=true", "simulation.warpStopLifeSupportLow=true",
                "simulation.warpStopKittenCondition=true", "simulation.warpStopNearLethalRadiation=true" };
            if (Uncapped)
                start.Add("vsync=false");
            if (_preset.Length > 0)
                start.AddRange(PresetCommon.Concat(Presets[_preset]));
            // --defaults is a fresh install's first start, with Auto Memory Saving on: with 8 GB or less, the game's
            // textures and shadow maps at most 2048 pixels wide, texture streaming at most 512 MB (the hooks do it on
            // a player's first start)
            else if (_defaults && AutoMemorySaving.ThisMac() == AutoMemorySaving.Tier.Small)
                start.AddRange(AutoMemorySaving.SmallGame.Select(g => $"{g.Key}={g.AtMost}"));
            foreach (var kv in start)
                SetSetting(kv[..kv.IndexOf('=')], kv[(kv.IndexOf('=') + 1)..]);
            // --tab-preset: the Mac Port tab's card, its game settings with Auto Memory Saving's limits where the tab gives
            // them; Game Defaults' are the game's own, which the file then leaves out
            if (TabPresets.Find(_tabPreset) is { } tab)
            {
                bool small = AutoMemorySaving.ThisMac() == AutoMemorySaving.Tier.Small && MemorySavingOn();
                if (TabPresets.GameValues(tab, small) is { } game)
                    foreach (var (field, value) in game)
                        SetSetting(TabPresets.KeyOf(field), TomlValue(value));
                else
                {
                    foreach (var key in TabPresets.Keys.Values.Where(k => !small || AutoMemorySaving.SmallGame.All(g => g.Key != k)))
                        RemoveSetting(key);
                    if (small)
                        foreach (var (_, key, atMost) in AutoMemorySaving.SmallGame)
                            SetSetting(key, atMost.ToString(CultureInfo.InvariantCulture));
                }
            }
            // --settings: its "key = value" lines
            if (_settingsFile.Length > 0)
            {
                foreach (var line in File.ReadLines(_settingsFile))
                {
                    if (line.Length == 0 || line[0] is '#' or '[')
                        continue;
                    int eq = line.IndexOf('=');
                    var key = eq < 0 ? "" : Regex.Replace(line[..eq], "[ \t]", "");
                    if (key.Length == 0)
                        Die($"{_settingsFile}: not a 'key = value' line: {line}");
                    SetSetting(key, TomlValue(line[(eq + 1)..].Trim()));
                }
            }
            // --set
            foreach (var kv in _sets)
            {
                if (!kv.Contains('='))
                    Die($"--set needs key=value, not '{kv}'.");
                SetSetting(kv[..kv.IndexOf('=')], TomlValue(kv[(kv.IndexOf('=') + 1)..]));
            }
            // --defaults and presets: only the lines set above, in their sections. The game gives every setting the file
            // leaves out its default, as on a fresh install, and saves the whole file when it starts: a preset plays the
            // same on every Mac, none of your own settings under it
            if (_defaults || _preset.Length > 0)
            {
                var kept = new StringBuilder();
                string section = "";
                int n = 0;
                foreach (var line in File.ReadAllLines(_settings))
                {
                    if (line.StartsWith('['))
                    {
                        section = line;
                        continue;
                    }
                    var f = Fields(line);
                    if (f.Length >= 2 && f[1] == "=" && _setKeys.Contains($" {f[0]} "))
                    {
                        if (section.Length > 0)
                        {
                            kept.Append(n++ > 0 ? "\n" : "").Append(section).Append('\n');
                            section = "";
                        }
                        kept.Append(line).Append('\n');
                    }
                }
                File.WriteAllText(_settings, kept.ToString());
            }

            // The run's port settings (the app's port-settings.toml template): yours unless a preset is played or
            // --defaults, Fit Below the Notch off with fixed settings, --port on top
            var portSettings = Path.Combine(_instance, "port-settings.toml");
            var yours = Path.Combine(Yours, "port-settings.toml");
            var template = Path.Combine(_res, "port-settings.toml");
            if (_preset.Length == 0 && !_defaults && File.Exists(yours))
                File.Copy(yours, portSettings);
            else if (File.Exists(template))
                File.Copy(template, portSettings);
            else
                File.WriteAllText(portSettings, "");
            if (Uncapped && !GameHas("vsync"))
                SaidWithoutVsync(portSettings);
            if (_ports.Count == 0 && _ab.Length == 0 && !_defaults && _preset.Length == 0 && _tabPreset.Length == 0)
                return;
            // --port: checked against the app's table (a key or value the game doesn't take would run an unchanged
            // game that looks like an A/B test), and written as the Mac Port tab writes them
            try
            {
                PortSettings.LoadTable(_res);
            }
            catch (Exception e) when (e is IOException or FormatException)
            {
                Die($"--port: the app's table of the port settings can't be read: {e.Message}");
            }
            PortSettings.FilePath = portSettings;
            // --defaults is a fresh install's first start, with Auto Memory Saving on: this Mac's Memory rows, under
            // --port. A preset's run gets them too (without them an 8 GB Mac runs out of memory), not the game's
            // limits, which change the image
            if (_defaults || _preset.Length > 0)
                PortSettings.Save(AutoMemorySaving.Port(AutoMemorySaving.ThisMac()));
            // --tab-preset: the card's port settings, and the card picked last, as the tab keeps it
            if (TabPresets.Find(_tabPreset) is { } tabPort)
                PortSettings.Save(new Dictionary<string, string>(TabPresets.Port(tabPort)) { [TabPresets.Key] = tabPort.Id });
            // Fixed settings draw the display's whole size on every Mac, the camera notch's strip too, so runs on Macs
            // with and without one, and older runs, compare (--port can still set it)
            if (_defaults || _preset.Length > 0 || _tabPreset.Length > 0)
                PortSettings.Save(new Dictionary<string, string> { [NotchKey] = "false" });
            if (_ports.Count == 0 && _ab.Length == 0)
                return;
            var values = new Dictionary<string, string>();
            foreach (var kv in _ab.Length > 0 ? _ports.Prepend(_ab) : _ports)
            {
                if (!kv.Contains('='))
                    Die($"--port needs key=value, not '{kv}'.");
                string key = kv[..kv.IndexOf('=')], value = kv[(kv.IndexOf('=') + 1)..];
                if (PortSettings.Get(key) is not { } setting)
                    Die($"--port: there is no setting '{key}' in port-settings.toml.");
                else if (key == AutoMemorySaving.Key)
                    Die($"--port {key}: Auto Memory Saving sets other rows when the game first starts, which a run's game never is; " +
                        $"set the Memory rows themselves ({string.Join(", ", AutoMemorySaving.Rows.Select(r => r.Key))}).");
                else if (!setting.Valid(value))
                    Die($"--port {key}={value}: it takes {setting.Values()}.");
                values[key] = value;
            }
            // --ab's setting is B's alone (its own variant's --port): checked here. A plays it as --port gives it, or the run's
            // settings have it, or its default, and that must differ from B's
            string abKey = _ab.Length > 0 ? _ab[.._ab.IndexOf('=')] : "";
            if (_ab.Length > 0 && !_ports.Any(kv => kv.StartsWith(abKey + "=", StringComparison.Ordinal)))
                values.Remove(abKey);
            PortSettings.Save(values);
            if (_ab.Length == 0)
                return;
            // As the game plays them: a setting whose needs the run's settings don't meet plays its default on both
            // sides
            var abSetting = PortSettings.Get(abKey)!;
            var file = PortSettings.ReadFile();
            string ValueOf(PortSetting s) => file.GetValueOrDefault(s.Key) ?? s.Default;
            string a = ValueOf(abSetting), b = _ab[(abKey.Length + 1)..];
            if (!PortSettings.Met(abSetting, ValueOf, GameHas))
                Die($"--ab {_ab}: {abKey} needs {string.Join<Need>(" and ", abSetting.Needs)}, which the run's settings don't have, so A " +
                    $"and B would play the same. {(abSetting.Needs.Contains(Vsync) && !GameHas("vsync") ? "This run plays without Vsync: add --capped." : "Add it with --port.")}");
            if (SameValue(abSetting, a, b))
                Die($"--ab {_ab}: A has {abKey} = {a} too, so A and B would play the same. Give A another value with " +
                    $"--port {abKey}=<value>, or B another with --ab.");
        }

        // The rows of the run's port settings that need Vsync and are set, which do nothing in a run without it: said
        private void SaidWithoutVsync(string portSettings)
        {
            try
            {
                PortSettings.LoadTable(_res);
                PortSettings.FilePath = portSettings;
                var file = PortSettings.ReadFile();
                foreach (var row in PortSettings.All.Where(r => r.Needs.Contains(Vsync) && file.TryGetValue(r.Key, out var v) && !SameValue(r, v, r.Default)))
                    Output.Info($"{row.Key} needs Vsync, which this run plays without: --capped plays it.");
            }
            catch (Exception e) when (e is IOException or FormatException)
            {
            }
        }

        private static readonly Need Vsync = Need.Parse("game:vsync");
        private const string NotchKey = "fit_below_the_notch";

        // Whether the run's game settings have one of the game's own a port setting needs (game:vsync: Vsync on)
        private bool GameHas(string what) => what switch
        {
            "vsync" => File.ReadLines(_settings).Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("vsync = ", StringComparison.Ordinal)) is not "vsync = false",
            _ => true,
        };

        // Whether two values of a setting are the same to the game: numbers by their value ("1" and "1.0")
        private static bool SameValue(PortSetting setting, string a, string b) => setting.Kind switch
        {
            "int" or "scale" or "number" => double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                                            double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) && x == y,
            "numbers" => PortSetting.Numbers(a) is { } na && PortSetting.Numbers(b) is { } nb && na.SequenceEqual(nb),
            _ => a == b,
        };

        // One line of settings.toml (keys are unique across its sections). As <section>.<key>, the key in that section,
        // added when the file lacks it (one a newer KSA added), with the section too when that is missing
        private void SetSetting(string name, string value)
        {
            int dot = name.LastIndexOf('.');
            string key = name[(dot + 1)..], section = dot < 0 ? "" : name[..dot];
            var lines = File.ReadAllLines(_settings).ToList();
            var line = $"{key} = {value}";
            if (section.Length == 0)
            {
                // One of the keys --tab-preset's Game Defaults leaves out: back in its section
                if (!lines.Any(l => l.StartsWith(key + " = ")) &&
                    TabPresets.Keys.Values.Concat(AutoMemorySaving.SmallGame.Select(g => g.Key)).FirstOrDefault(k => k.EndsWith("." + key, StringComparison.Ordinal)) is { } known)
                {
                    SetSetting(known, value);
                    return;
                }
                if (!lines.Any(l => l.StartsWith(key + " = ")))
                    Die($"settings.toml has no '{key}' (does this KSA version still match?).");
                lines = lines.Select(l => l.StartsWith(key + " = ") ? line : l).ToList();
            }
            else
            {
                int header = lines.IndexOf($"[{section}]");
                int end = header < 0 ? -1 : lines.FindIndex(header + 1, l => l.StartsWith('['));
                if (end < 0)
                    end = lines.Count;
                var inside = header < 0 ? [] : Enumerable.Range(header + 1, end - header - 1).Where(i => lines[i].StartsWith(key + " = ")).ToList();
                if (inside.Count > 0)
                {
                    foreach (var i in inside)
                        lines[i] = line;
                }
                else
                {
                    Output.Info($"settings.toml has no {key} in [{section}]: added");
                    if (header < 0)
                        lines.AddRange([$"[{section}]", line]);
                    else
                        lines.Insert(header + 1, line);
                }
            }
            File.WriteAllText(_settings, string.Join('\n', lines) + "\n");
            _setKeys += key + " ";
        }

        // Whether the run plays with Auto Memory Saving on: a fresh install's (--defaults, or no file of yours) is, yours
        // unless it says off
        private bool MemorySavingOn()
        {
            var yours = Path.Combine(Yours, "port-settings.toml");
            if (_defaults || !File.Exists(yours))
                return true;
            // Read from the player's file, and the path back: a Save after it must not write there
            var path = PortSettings.FilePath;
            try
            {
                PortSettings.LoadTable(_res);
                PortSettings.FilePath = yours;
                return PortSettings.ReadFile().GetValueOrDefault(AutoMemorySaving.Key) != "false";
            }
            catch (Exception e) when (e is IOException or FormatException)
            {
                return true;
            }
            finally
            {
                PortSettings.FilePath = path;
            }
        }

        // A line of settings.toml gone, <section>.<key> in that section, so that the game gives it its default
        private void RemoveSetting(string name)
        {
            int dot = name.LastIndexOf('.');
            string key = name[(dot + 1)..], section = dot < 0 ? "" : $"[{name[..dot]}]";
            var kept = new List<string>();
            string at = "";
            foreach (var line in File.ReadAllLines(_settings))
            {
                if (line.StartsWith('['))
                    at = line;
                if (!(line.StartsWith(key + " = ", StringComparison.Ordinal) && (section.Length == 0 || at == section)))
                    kept.Add(line);
            }
            File.WriteAllText(_settings, string.Join('\n', kept) + "\n");
        }

        // A bare word is a string, quoted as TOML wants it (Pcf -> "Pcf"); anything else as written
        private static string TomlValue(string value) =>
            Regex.IsMatch(value, "^[A-Za-z_][A-Za-z0-9_-]*$") && value is not ("true" or "false" or "inf" or "nan") ? $"\"{value}\"" : value;
    }
}
