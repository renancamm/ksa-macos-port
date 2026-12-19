using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KsaPort.Common;

// The tests of the port settings in the shared library: the table (src/shared/settings/port-settings.txt) and the rules
// its lines keep, reading and writing port-settings.toml, the needs, the values read back from the environment, and the
// variables the loader sets. The build runs them (ctest); a failure stops it. The generator checks the
// table against the rest of the repository (the hooks it names, the settings the hooks read).
//
// Usage: dotnet KsaPort.Common.Tests.dll <repository>
internal static class Tests
{
    private static string _repo = "", _test = "", _scratch = "";
    private static readonly List<string> Failures = new();

    // The kinds of setting the Mac Port tab draws (MacPortTab.DrawRow); the others are the file's only
    private static readonly string[] TabKinds = ["bool", "choice", "scale"];

    // The characters a value can have before a control runs out of room for it
    private const int ValueWidth = 18;

    // The words a row's tooltip has at most: the game's own run 10-25
    private const int HelpWords = 25;
    private static int Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    private static int Main(string[] args)
    {
        _repo = Path.GetFullPath(args.Length > 0 ? args[0] : ".");
        _scratch = Path.Combine(Path.GetTempPath(), $"ksa-settings-tests-{Environment.ProcessId}");
        var tests = new (string Name, Action Run)[]
        {
            ("the table's lines", TableRules),
            ("the names the by column gives", Names),
            ("a malformed table", MalformedTable),
            ("reading the file", ReadFile),
            ("writing the file", Save),
            ("needs", Needs),
            ("values from the environment", FromEnvironment),
            ("the hooks' view of the settings", HooksLoad),
            ("what the loader sets", LoaderPlan),
            ("Auto Memory Saving", Memory),
            ("the tab's presets", TabPresetValues),
        };
        foreach (var (name, run) in tests)
        {
            _test = name;
            Directory.CreateDirectory(_scratch);
            try
            {
                LoadTable();
                run();
            }
            catch (Exception e)
            {
                Failures.Add($"{name}: {e}");
            }
            finally
            {
                Directory.Delete(_scratch, true);
            }
        }
        foreach (var failure in Failures)
            Console.WriteLine($"FAILED {failure}");
        Console.WriteLine(Failures.Count == 0
            ? $"    The port settings' tests: {tests.Length} passed."
            : $"    The port settings' tests: {Failures.Count} failures.");
        return Failures.Count == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string what)
    {
        if (!ok)
            Failures.Add($"{_test}: {what}");
    }

    private static void Equal<T>(T expected, T actual, string what) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected '{expected}', got '{actual}'");

    private static void LoadTable() => PortSettings.LoadTable(SettingsFolder);

    private static PortSetting Setting(string key) => PortSettings.Get(key) ?? throw new Exception($"no setting {key}");

    // The table's folder in the repository
    private static string SettingsFolder => Path.Combine(_repo, "src", "shared", "settings");

    // Each line of the table: its key and variable are its own, its default is one of its values, its needs name
    // settings that exist (or the game's that the tab checks) with values they take, without a loop, its presets'
    // values are three of its own (every Extra Performance row on in Performance; down the section, no row is on in
    // more presets than the one above it), its Auto Memory Saving values are three of its own, the last its default
    // (every Memory row has them, and no row has both), the tab draws its kind, its values and its help fit, its tag is
    // a Memory row's trade-off, an Extra Performance row's warp or an Optimizations row's image, and its help can be
    // read back. Each of the tab's sections has a caption.
    private static void TableRules()
    {
        var all = PortSettings.All;
        Check(all.Count > 30, $"only {all.Count} settings read");
        foreach (var variable in all.Where(s => s.Variable.Length > 0).GroupBy(s => s.Variable).Where(g => g.Count() > 1))
            Check(false, $"{variable.Key} is the variable of {string.Join(" and ", variable.Select(s => s.Key))}");
        var sections = PortSettings.Sections.Select(s => s.Key).ToHashSet();
        foreach (var (key, _, caption, _) in PortSettings.Sections)
            Check(caption.Length > 0, $"section {key} has no caption");
        foreach (var s in all)
        {
            Check(s.Valid(s.Default), $"{s.Key}'s default '{s.Default}' is none of its values ({s.Type})");
            Check(sections.Contains(s.Section), $"{s.Key} is in no section");
            Check(!s.Help.Contains('|'), $"{s.Key}'s help holds |, the table's separator");
            if (s.InTab)
            {
                Check(TabKinds.Contains(s.Kind), $"{s.Key}'s kind, {s.Kind}, isn't one the Mac Port tab draws");
                Check(s.Label.Length > 0, $"{s.Key} has no label for its row in the tab");
                foreach (var (_, label) in s.Choices.Where(c => c.Label.Length > ValueWidth))
                    Check(false, $"{s.Key}'s value '{label}' is longer than the tab's {ValueWidth} characters");
                foreach (var help in s.OptionHelp.Values.Prepend(s.Help).Where(h => Words(h) > HelpWords))
                    Check(false, $"{s.Key}'s help has {Words(help)} words, more than a tooltip's {HelpWords}: {help}");
            }
            foreach (var need in s.Needs)
            {
                if (need.Game)
                    Check(Need.GameNeeds.ContainsKey(need.Key), $"{s.Key} needs {need}, which the tab doesn't check");
                else if (PortSettings.Get(need.Key) is not { } other)
                    Check(false, $"{s.Key} needs {need.Key}, which isn't a setting");
                else if (need.Value != null)
                    Check(other.Valid(need.Value), $"{s.Key} needs {need}, which isn't one of {need.Key}'s values");
                Check(Need.Parse(need.ToString()) == need, $"{s.Key}'s need {need} doesn't read back");
            }
            Check(!NeedsLoop(s, []), $"{s.Key}'s needs lead back to it");
            // The presets: Performance, Balanced and Quality's values, every Extra Performance row on in Performance
            Check(s.Presets.Length is 0 or 3, $"{s.Key} has {s.Presets.Length} presets' values, not 3");
            foreach (var value in s.Presets.Where(v => !s.Valid(v)))
                Check(false, $"{s.Key}'s preset value '{value}' is none of its values");
            if (s.Section == "performance")
                Check(s.Presets.FirstOrDefault() is { } performance && performance != s.Default,
                    $"{s.Key} is an Extra Performance row, but Performance doesn't turn it on");
            Check(s.Presets.Length == 0 || s.InTab, $"{s.Key} is the file's only, and the presets leave those alone");
            // Auto Memory Saving: a value per tier, the last the default; every row of the Memory section has them
            Check(s.Memory.Length is 0 or 3, $"{s.Key} has {s.Memory.Length} Auto Memory Saving values, not 3");
            foreach (var value in s.Memory.Where(v => !s.Valid(v)))
                Check(false, $"{s.Key}'s Auto Memory Saving value '{value}' is none of its values");
            Check(s.Memory.Length == 0 || s.InTab, $"{s.Key} is the file's only, and Auto Memory Saving leaves those alone");
            Check(s.Memory.Length != 3 || s.Memory[2] == s.Default, $"{s.Key}: with more than 16 GB Auto Memory Saving gives it {s.Memory.LastOrDefault()}, not its default");
            Check((s.Section == "memory") == (s.Memory.Length == 3), $"{s.Key}: Auto Memory Saving sets the Memory rows, and only those");
            Check(s.Memory.Length == 0 || s.Presets.Length == 0, $"{s.Key} has presets and Auto Memory Saving values: the graphics presets leave the Memory rows alone");
            Check(s.Tag.Length == 0 || s.Tag == "trade-off" && s.Section == "memory" || s.Tag == "warp" && s.Section == "performance"
                    || s.Tag == "image" && s.Section == "optimizations",
                $"{s.Key}'s tag '{s.Tag}' isn't a Memory row's trade-off, an Extra Performance row's warp or an Optimizations row's image");
        }
        // Extra Performance is ordered by the presets that turn a row on: the rows of every card first, Performance's
        // own last
        int presetsAbove = 3;
        foreach (var s in all.Where(s => s.Section == "performance"))
        {
            int on = s.Presets.Count(v => v != s.Default);
            Check(on <= presetsAbove, $"{s.Key} is on in {on} presets, more than a row above it: Extra Performance goes by the presets");
            presetsAbove = on;
        }
    }

    private static bool NeedsLoop(PortSetting s, HashSet<string> seen)
    {
        if (!seen.Add(s.Key))
            return true;
        return s.Needs.Where(n => !n.Game).Any(n => PortSettings.Get(n.Key) is { } other && NeedsLoop(other, [.. seen]));
    }

    // A setting's variable is KSA_MTL_ and its key, or Apple's (metal:), or none (tab); its hooks the classes hooks:
    // names; its needs as the table writes them
    private static void Names()
    {
        Equal("KSA_MTL_SHADER_CONSTANT_MEMORY", Setting("shader_constant_memory").Variable, "a variable");
        Equal("MTL_HUD_ENABLED", Setting("metal_performance_hud").Variable, "Apple's variable");
        Equal("", Setting("restart_for_a_clean_run").Variable, "the tab's own");
        Equal("TerrainCache", string.Join(',', Setting("terrain_cache").Hooks), "a hook");
        Equal("RenderScale", string.Join(',', Setting("frame_interpolation").Hooks), "a hook with the driver");
        Equal("", string.Join(',', Setting("shader_cache").Hooks), "the driver's");
        Equal(new Need("upscaling", "off", Differs: true), Need.Parse("upscaling!=off"), "a need of another value");
        Equal(new Need("upscaling", "metalfx"), Need.Parse("upscaling=metalfx"), "a need of a value");
        Equal(new Need("ray_queries"), Need.Parse("ray_queries"), "a need of a switch");
        Equal(new Need("vsync", Game: true), Need.Parse("game:vsync"), "a need of the game's");
        Equal("upscaling!=off,steady_frame_rate!=off", string.Join<Need>(',', Setting("dynamic_resolution").Needs), "needs written back");
    }

    // A table with a mistake: an error that names its line
    private static void MalformedTable()
    {
        const string header = "[upscaling] Upscaling | The 3D view.\n";
        const string row = " | | restart | hooks:RenderScale | | | | Label | Help.\n";
        void Refused(string table, int line, string what)
        {
            File.WriteAllText(Path.Combine(_scratch, "port-settings.txt"), header + table);
            try
            {
                PortSettings.LoadTable(_scratch);
                Check(false, $"{what} was read");
            }
            catch (FormatException e)
            {
                Check(e.Message.Contains($"line {line}"), $"{what}: the error doesn't say which line: {e.Message}");
            }
        }
        Refused("upscaling | choice:off=Off | off\n", 2, "a line of 3 columns");
        Refused("upscaling | choise:off=Off | off" + row, 2, "an unknown type");
        Refused("upscaling | choice:off | off" + row, 2, "a choice without its label");
        Refused("render_scale | scale:0.5 | 1.0" + row, 2, "a scale without its maximum");
        Refused("upscaling | bool | false" + row + "upscaling | bool | false" + row, 3, "a key twice");
    }

    private static void ReadFile()
    {
        PortSettings.FilePath = Path.Combine(_scratch, "port-settings.toml");
        File.WriteAllLines(PortSettings.FilePath,
        [
            "# Port settings", "", "[upscaling]", "upscaling = \"metalfx\"   # a comment", "render_scale = 0.75",
            "skip_game_anti_aliasing = false", "unknown_setting = 1", "fit_hud_to_display = \"sideways\"", "trail_shadows = \"4,128\"",
            "trail_caches = \"0, 0, 16\"", "log_file = \"~/a#b \\\"q\\\".log\"  # a comment", "shot_dir = '/tmp/x#y'",
            "dump_msl = /tmp/msl # a comment",
        ]);
        var warnings = new List<string>();
        var values = PortSettings.ReadFile(warnings.Add);
        Equal("metalfx", values.GetValueOrDefault("upscaling"), "upscaling");
        Equal("0.75", values.GetValueOrDefault("render_scale"), "render_scale");
        Equal("false", values.GetValueOrDefault("skip_game_anti_aliasing"), "skip_game_anti_aliasing");
        Equal("0, 0, 16", values.GetValueOrDefault("trail_caches"), "trail_caches");
        Equal("~/a#b \"q\".log", values.GetValueOrDefault("log_file"), "a string with # and an escaped quote");
        Equal("/tmp/x#y", values.GetValueOrDefault("shot_dir"), "a string in single quotes");
        Equal("/tmp/msl", values.GetValueOrDefault("dump_msl"), "a value without quotes, before a comment");
        Check(!values.ContainsKey("fit_hud_to_display") && !values.ContainsKey("trail_shadows"), "an invalid value was read");
        Equal(3, warnings.Count, "warnings");
        Check(warnings.Any(w => w.Contains("unknown_setting")), "no warning for the unknown setting");
    }

    private static void Save()
    {
        PortSettings.FilePath = Path.Combine(_scratch, "port-settings.toml");
        PortSettings.TemplatePath = Path.Combine(_scratch, "template.toml");
        File.WriteAllLines(PortSettings.TemplatePath,
            ["# Port settings", "", "[upscaling]", "", "# upscaling: help", "upscaling = \"off\"", "", "[interface]", "fit_hud_to_display = true", ""]);
        PortSettings.Save(new Dictionary<string, string>
        {
            ["upscaling"] = "metalfx", ["render_scale"] = "0.5", ["skip_hidden_crew_portraits"] = "false", ["trail_shadows"] = "4,128,3000",
            ["log_file"] = "~/logs #1/\"ksa\" \\ metal.log",
        });
        var lines = File.ReadAllLines(PortSettings.FilePath);
        Equal("upscaling = \"metalfx\"", lines[5], "the changed line");
        Equal("render_scale = 0.5", lines[6], "the line added to its section, before its blank lines");
        Equal("# upscaling: help", lines[4], "the comment kept");
        Check(lines.Contains("[optimizations]") && Array.IndexOf(lines, "skip_hidden_crew_portraits = false") > Array.IndexOf(lines, "[optimizations]"),
            "the setting of a section the file lacks, in a new section");
        Check(lines.Contains("trail_shadows = \"4,128,3000\""), "numbers written as a string");
        Equal("metalfx", Setting("upscaling").Saved, "the saved value");
        var values = PortSettings.ReadFile();
        Equal("false", values.GetValueOrDefault("skip_hidden_crew_portraits"), "read back");
        Equal("4,128,3000", values.GetValueOrDefault("trail_shadows"), "numbers read back");
        Equal("~/logs #1/\"ksa\" \\ metal.log", values.GetValueOrDefault("log_file"), "a string with #, quotes and a backslash read back");
    }

    private static void Needs()
    {
        var values = new Dictionary<string, string>();
        string Value(PortSetting s) => values.TryGetValue(s.Key, out var v) ? v : s.Default;
        bool Met(string key, bool game = true) => PortSettings.Met(Setting(key), Value, _ => game);
        Check(!Met("render_scale"), "render_scale without upscaling");
        Check(!Met("skip_game_anti_aliasing"), "skip_game_anti_aliasing without upscaling");
        values["upscaling"] = "spatial";
        Check(Met("render_scale"), "render_scale with spatial upscaling");
        values["upscaling"] = "metalfx";
        Check(Met("skip_game_anti_aliasing"), "skip_game_anti_aliasing with MetalFX");
        Check(Met("ray_tracing"), "ray_tracing with ray queries");
        values["ray_queries"] = "false";
        Check(!Met("ray_tracing"), "ray_tracing without ray queries");
        Check(!Met("watch_white"), "watch_white without watch");
        values["watch"] = "~/watch";
        Check(Met("watch_white"), "watch_white with watch");
        Check(!Met("lighter_plume_shadows", game: false), "lighter_plume_shadows without the game's plume trail shadows");
        // The Frame Rate rows: the rate needs only Vsync, its helpers the rate, Dynamic Resolution MetalFX too,
        // Interpolate Above the Limit the rate at 60 and MetalFX Temporal
        values["upscaling"] = "off";
        Check(Met("steady_frame_rate") && !Met("steady_frame_rate", game: false), "steady_frame_rate without upscaling, with Vsync only");
        Check(!Met("dynamic_resolution") && !Met("lower_rate_under_heavy_load"), "dynamic_resolution, lower_rate_under_heavy_load without steady_frame_rate");
        values["steady_frame_rate"] = "60";
        Check(!Met("dynamic_resolution"), "dynamic_resolution without upscaling");
        Check(Met("lower_rate_under_heavy_load"), "lower_rate_under_heavy_load with steady_frame_rate");
        Check(!Met("frame_interpolation"), "frame_interpolation without upscaling");
        values["upscaling"] = "spatial";
        Check(Met("dynamic_resolution"), "dynamic_resolution with upscaling and steady_frame_rate");
        Check(!Met("frame_interpolation"), "frame_interpolation with Spatial");
        values["upscaling"] = "metalfx";
        Check(Met("frame_interpolation"), "frame_interpolation with Temporal at 60");
        values["steady_frame_rate"] = "40";
        Check(!Met("frame_interpolation"), "frame_interpolation at 40");
    }

    private static void FromEnvironment()
    {
        void Is(string key, string? env, string expected, bool valid = true)
        {
            Equal(expected, Setting(key).FromEnvironment(env, out bool v), $"{key} from '{env}'");
            Equal(valid, v, $"{key} from '{env}' valid");
        }
        Is("terrain_cache", null, "true");
        Is("terrain_cache", "", "true");
        Is("terrain_cache", "0", "false");
        Is("terrain_cache", "1", "true");
        Is("strict_sync", "1", "true");
        Is("strict_sync", "strict", "false", valid: false);
        Is("fit_hud_to_display", "0", "false");
        Is("fit_hud_to_display", "game", "true", valid: false);
        Is("fewer_cloud_shadow_updates", "off", "false", valid: false);
        Is("upscaling", "Metalfx", "off", valid: false);
        Is("render_scale", "0.75", "0.75");
        Is("render_scale", "0.3", "1.0", valid: false);
        Is("idle_thread_sleep_ms", "abc", "0.25", valid: false);
        Is("trail_shadows", "4,128,3000", "4,128,3000");
        Is("trail_shadows", "4,128", "", valid: false);
        Is("trail_shadows", "4,128,3km", "", valid: false);
        Is("trail_caches", "0,0,16", "0,0,16");
        Is("trail_caches", "0,0,16,33", "0,0,16,33");
        Is("log_file", "~/ksa.log", "~/ksa.log");
    }

    // PortSettings.Load, as the hooks call it: the file, the environment, the variables set outside, and needs not met
    private static void HooksLoad()
    {
        var file = Path.Combine(_scratch, "port-settings.toml");
        File.WriteAllLines(file, ["[interface]", "fit_hud_to_display = false", "[upscaling]", "upscaling = \"metalfx\""]);
        var variables = new Dictionary<string, string?>
        {
            ["KSA_PORT_SETTINGS"] = file, ["KSA_PORT_OUTSIDE"] = "KSA_MTL_RENDER_SCALE", ["KSA_MTL_RENDER_SCALE"] = "Always",
            ["KSA_MTL_FIT_HUD_TO_DISPLAY"] = "0", ["KSA_MTL_UPSCALING"] = "metalfx", ["KSA_MTL_TERRAIN_CACHE"] = "0", ["KSA_MTL_WATCH_WHITE"] = "0",
        };
        var before = variables.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        foreach (var (name, value) in variables)
            Environment.SetEnvironmentVariable(name, value);
        try
        {
            var warnings = new List<string>();
            PortSettings.Load(SettingsFolder, warnings.Add);
            Equal(file, PortSettings.FilePath, "the file");
            Equal("false", Setting("fit_hud_to_display").Saved, "saved");
            Equal("false", Setting("fit_hud_to_display").Running, "running");
            Equal("false", Setting("terrain_cache").Running, "a switch off");
            Equal("1.0", Setting("render_scale").Running, "an invalid variable: the default");
            Equal("KSA_MTL_RENDER_SCALE=Always", Setting("render_scale").Outside, "set outside");
            Equal(null, Setting("fit_hud_to_display").Outside, "set from the file");
            Equal("30", Setting("watch_white").Running, "a variable whose setting's needs aren't met: the default");
            Equal(1, warnings.Count, "warnings");
        }
        finally
        {
            foreach (var (name, value) in before)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    // Auto Memory Saving: the tiers, the rows' values on and off, the small tier's limits
    private static void Memory()
    {
        Equal(AutoMemorySaving.Tier.Large, AutoMemorySaving.TierOf(0), "unknown memory");
        Equal(AutoMemorySaving.Tier.Small, AutoMemorySaving.TierOf(8), "8 GB");
        Equal(AutoMemorySaving.Tier.Medium, AutoMemorySaving.TierOf(9), "9 GB");
        Equal(AutoMemorySaving.Tier.Medium, AutoMemorySaving.TierOf(16), "16 GB");
        Equal(AutoMemorySaving.Tier.Large, AutoMemorySaving.TierOf(17), "17 GB");
        var rows = AutoMemorySaving.Rows.Select(s => s.Key).ToList();
        Check(rows.Count >= 5 && rows.Contains("unload_far_textures"), $"the rows: {string.Join(", ", rows)}");
        var small = AutoMemorySaving.Port(AutoMemorySaving.Tier.Small);
        Check(small.Count == rows.Count && small.Values.All(v => v == "true"), "with 8 GB every row on");
        var medium = AutoMemorySaving.Port(AutoMemorySaving.Tier.Medium);
        Equal("true", medium.GetValueOrDefault("unload_far_textures"), "far textures with 16 GB");
        var large = AutoMemorySaving.Port(AutoMemorySaving.Tier.Large);
        Check(large.Count == rows.Count && large.All(kv => kv.Value == Setting(kv.Key).Default), "with more than 16 GB: the defaults");
        var off = AutoMemorySaving.Off();
        Check(off.Count == rows.Count && off.All(kv => kv.Value == Setting(kv.Key).Default), "Off: the defaults");
        Equal(2048, AutoMemorySaving.Limit(0, 2048), "automatic takes the limit");
        Equal(2048, AutoMemorySaving.Limit(4096, 2048), "above the limit");
        Equal(1024, AutoMemorySaving.Limit(1024, 2048), "below the limit");
    }

    // The tab's presets: every one gives every game setting (Game Defaults the game's), each with its key, their ids the
    // preset setting's values, their port values the table's, and Auto Memory Saving's limits on top with 8 GB or less
    private static void TabPresetValues()
    {
        Check(TabPresets.All.Select(p => p.Id).ToHashSet().SetEquals(Setting(TabPresets.Key).Choices.Select(c => c.Value)),
            $"the presets' ids aren't the values of {TabPresets.Key}");
        Equal("game_defaults", TabPresets.All[^1].Id, "Game Defaults last");
        foreach (var preset in TabPresets.All)
        {
            var game = TabPresets.GameValues(preset, false);
            Check(preset.Game == null == (preset.Index < 0), $"{preset.Id}: game values only with a column of the table");
            if (game != null)
                Check(game.Keys.ToHashSet().SetEquals(TabPresets.Keys.Keys), $"{preset.Id} doesn't give every game setting with a key");
            foreach (var (key, value) in TabPresets.Port(preset))
                Check(Setting(key).Valid(value), $"{preset.Id}: {key} has no value {value}");
            Check(TabPresets.Port(preset).Count > 10, $"{preset.Id}: only {TabPresets.Port(preset).Count} port settings");
        }
        var quality = TabPresets.Find("quality")!;
        Equal("off", TabPresets.Port(quality)["upscaling"], "Quality's upscaling");
        Check(!TabPresets.Port(quality).ContainsKey("render_scale"), "no render scale without upscaling");
        Equal("1.0", TabPresets.Port(TabPresets.Find("balanced")!)["render_scale"], "Balanced's render scale");
        var small = TabPresets.GameValues(quality, true)!;
        foreach (var (field, key, atMost) in AutoMemorySaving.SmallGame)
        {
            Check(int.Parse(small[field], CultureInfo.InvariantCulture) is var v && v > 0 && v <= atMost, $"Quality with 8 GB: {field} = {small[field]}");
            Equal(key, TabPresets.KeyOf(field), $"{field}'s key");
        }
        Equal("4096", quality.Game!["TerrainShadowMapSize"], "Quality's own terrain shadows, without the limits");
        Check(TabPresets.Find("high") == null, "a benchmark preset isn't a tab preset");
    }

    private static void LoaderPlan()
    {
        var env = new Dictionary<string, string>();
        (List<(string Name, string Value)> Set, List<string> Changed, List<string> Outside) Plan(Dictionary<string, string> saved) =>
            PortSettings.Plan(saved, v => env.GetValueOrDefault(v), "/home/kitten");

        var plan = Plan([]);
        Check(plan.Set.Count == 0 && plan.Changed.Count == 0, "the defaults set something");
        plan = Plan(new() { ["render_scale"] = "0.5" });
        Check(plan.Set.Count == 0, "render_scale set without upscaling");
        Check(plan.Changed.Any(c => c.Contains("off: needs upscaling!=off")), "no note that render_scale needs upscaling");

        plan = Plan(new()
        {
            ["upscaling"] = "metalfx", ["render_scale"] = "0.5", ["terrain_cache"] = "false", ["strict_sync"] = "true",
            ["log_file"] = "~/ksa.log", ["fit_hud_to_display"] = "true", ["restart_for_a_clean_run"] = "true",
        });
        var set = plan.Set.ToDictionary(v => v.Name, v => v.Value);
        Equal("metalfx", set.GetValueOrDefault("KSA_MTL_UPSCALING"), "a choice");
        Equal("0.5", set.GetValueOrDefault("KSA_MTL_RENDER_SCALE"), "a scale whose need is met");
        Equal("0", set.GetValueOrDefault("KSA_MTL_TERRAIN_CACHE"), "a switch off");
        Equal("1", set.GetValueOrDefault("KSA_MTL_STRICT_SYNC"), "a switch on");
        Equal("/home/kitten/ksa.log", set.GetValueOrDefault("KSA_MTL_LOG_FILE"), "a path from ~");
        Check(!set.ContainsKey("KSA_MTL_FIT_HUD_TO_DISPLAY"), "a setting at its default set");
        Equal(5, set.Count, "variables set");

        env["KSA_MTL_UPSCALING"] = "spatial";
        plan = Plan(new() { ["upscaling"] = "metalfx" });
        Check(plan.Set.Count == 0, "a variable set outside overwritten");
        Check(plan.Outside.Contains("KSA_MTL_UPSCALING"), "the variable set outside not noted");
        Check(plan.Changed.Any(c => c.Contains("but KSA_MTL_UPSCALING=spatial is set")), "the log doesn't say the variable wins");
    }
}
