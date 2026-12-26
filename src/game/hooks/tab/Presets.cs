using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using KSA;
using KsaPort.Common;

namespace KsaMetal.Hooks.Tab;

// The Mac Port tab's presets: Performance, Balanced and Quality, and Game Defaults, whose values are the shared
// library's (TabPresets, which benchmark.sh's --tab-preset reads too): here they become the game's fields, found by
// name, and the cards. Auto Memory Saving (AutoMemorySaving, in the shared library) is the second preset beside them:
// the Memory rows are its own, which these leave alone. A preset's card in the tab makes its values pending changes, in
// the game's tabs and in this one, as if the player had set each row; the game's Apply keeps them, Discard drops them.
// Nothing else changes a setting, but a fresh install's first start, where Auto Memory Saving, on by default, sets its
// rows (the loader). The card picked last is kept in the file (preset): the tab counts the settings that differ from
// it, unless they are another preset's.
//
// Every preset gives every setting any preset sets, so a preset after another leaves nothing of the first, except
// the port rows the tab can't change (set outside, their hook unavailable) and the render scale without upscaling,
// which does nothing then: those keep their values. The game's fields are found by name when the game starts: a field
// that moved leaves the presets out (skipped). Each one's key in settings.toml is checked against the shared library's
// too, for benchmark.sh, and a key that differs is said in the log.
//
// In Fullscreen, every preset also sets the Resolution to the size the screen's desktop has (Displays), so the render
// scale alone decides the 3D view's size and the display keeps its mode. Windowed, the Resolution is the window's size,
// and Borderless doesn't use it: those keep it. The card reads the Mode as it is then: a Mode set to Fullscreen after it
// keeps the Resolution, and unless that is the desktop's size (or 0 x 0, the window's) it counts as a setting that
// differs. An error reading
// the display makes the presets unavailable, as any (Hooks.Fail), without taking the tab with them.
[Hook(Phase.PortParts)]
internal static class Presets
{
    // A preset of the shared library's, with its values for this Mac: game fields by name, port settings by key
    public sealed class Preset(TabPresets.Preset data)
    {
        public string Name => data.Name;
        // Its value of the port setting that keeps the card picked last (Game Defaults: game_defaults)
        public string Id => data.Id;
        // What its card says, and its tooltip
        public string Short => data.Short;
        public string Help => data.Help;
        // The values, from when the game starts
        public IReadOnlyDictionary<string, string> Game { get; private set; } = new Dictionary<string, string>();
        public Dictionary<string, string> Port { get; private set; } = new();

        public void Read()
        {
            Game = data.Game ?? GameDefaultValues();
            Port = TabPresets.Port(data);
        }
    }

    // What Auto Memory Saving goes by: this Mac's memory
    public sealed record Mac(string Chip, int MemoryGb)
    {
        public AutoMemorySaving.Tier Tier => AutoMemorySaving.TierOf(MemoryGb);
    }

    public static readonly Preset[] All = TabPresets.All.Select(p => new Preset(p)).ToArray();

    public static Preset GameDefaults => All[^1];

    // The port setting that keeps the card picked last, and the preset a value of it names
    public const string Key = TabPresets.Key;
    public static Preset Picked(string value) => All.FirstOrDefault(p => p.Id == value) ?? GameDefaults;

    // Game Defaults' game settings: those the other presets give, at the values of a new GameSettings (the game's
    // Reset): read, never changed
    private static Dictionary<string, string> GameDefaultValues()
    {
        var defaults = new GameSettings();
        return TabPresets.Keys.Keys.ToDictionary(name => name, name => Text(Field(name).GetValue(Owner(Field(name), defaults))));
    }

    private static string Text(bool value) => value ? "true" : "false";
    private static string Text(object? value) => value is bool b ? Text(b) : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    public static Mac ThisMac { get; private set; } = new("", AutoMemorySaving.MemoryGb());
    private static readonly Dictionary<string, FieldInfo> Fields = new();

    public static string Apply(Harmony harmony)
    {
        ThisMac = Detect();
        foreach (var preset in All)
        {
            preset.Read();
            Check(preset);
        }
        if (!Settings.Get(Key).Choices.Select(c => c.Value).ToHashSet().SetEquals(All.Select(p => p.Id)))
            throw new InvalidOperationException($"{Key}'s values aren't the presets'");
        return $"on, {ThisMac.Chip}, {ThisMac.MemoryGb} GB, memory {AutoMemorySaving.Describe(ThisMac.Tier)}";
    }

    // How many of Auto Memory Saving's rows have another value here than its for this Mac
    public static int MemoryDifferences(Func<string, string> port) =>
        AutoMemorySaving.Port(ThisMac.Tier).Where(kv => Settable(kv.Key)).Count(kv => port(kv.Key) != kv.Value);

    private static void Check(Preset preset)
    {
        foreach (var (name, value) in preset.Game)
        {
            var field = Field(name);
            if (Parse(field, value) == null)
                throw new Skip($"{field.DeclaringType!.Name}.{name} has no value {value}");
            // The key matters to benchmark.sh's --tab-preset alone: the presets here set the field, so they stay on
            if (TomlKey(field) is { } key && key != TabPresets.Keys[name])
                Hooks.Log($"{nameof(Presets)}: {field.DeclaringType!.Name}.{name} is {key} in settings.toml, not {TabPresets.Keys[name]} (TabPresets)");
        }
        foreach (var (key, value) in preset.Port)
            if (!Settings.Get(key).Valid(value))
                throw new InvalidOperationException($"{key} has no value {value}");
    }

    // A field's key in settings.toml, from the game's TomlField attribute (in [graphics] for GameSettings.Graphics'
    // fields); null when it has none
    private static string? TomlKey(FieldInfo field) =>
        field.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name.StartsWith("TomlField", StringComparison.Ordinal))?
            .ConstructorArguments.FirstOrDefault().Value is string key
            ? (field.DeclaringType == typeof(GameSettings.GraphicsSettings) ? "graphics." : "") + key
            : null;

    private static FieldInfo Field(string name)
    {
        if (!Fields.TryGetValue(name, out var field))
            Fields[name] = field = AccessTools.Field(typeof(GameSettings.GraphicsSettings), name) ?? Find.Field(typeof(GameSettings), name);
        return field;
    }

    // What a preset's card shows, from its values. Shadows are one word for the filter, the maps' size and what
    // casts them: the soft filter with the game's maps or the lighter ones, or the simple one with shadows of trees and
    // rocks or without. Dynamic Res is on where the preset
    // gives it what it needs, MetalFX and a steady rate (the game's Vsync aside, which the presets leave alone). No
    // MSAA line: it only follows MetalFX (off with it, the game's x2 without)
    public static (string Label, string Value)[] Summary(Preset preset)
    {
        var (game, port) = (preset.Game, preset.Port);
        var upscaling = port["upscaling"];
        var scale = port.TryGetValue("render_scale", out var value) ? double.Parse(value, CultureInfo.InvariantCulture) : 1.0;
        var shadows = game["CascadedShadowMapFilter"] == "Pcss"
            ? port["lighter_sun_shadows"] == "true" ? "High" : "Very High"
            : game["GroundClutterShadowCasting"] == "true" ? "Medium" : "Low";
        return
        [
            ("Render Scale", $"{Math.Round(scale * 100)} %"),
            ("MetalFX", Settings.Get("upscaling").LabelOf(upscaling)),
            ("Dynamic Res", port["dynamic_resolution"] == "true" && upscaling != "off" && port["steady_frame_rate"] != "off" ? "On" : "Off"),
            ("Shadows", shadows),
            ("Clouds", game["CloudUpscaling"]),
            ("Effects", game["ExplosionQuality"]),
            ("Ray Trace", game["IVARayTracing"] != "true" ? "Off" : game["RaytracedOpaqueReflectionResolutionScale"] == "100" ? "On" : "Lighter"),
        ];
    }

    // How many of a preset's settings have another value here
    public static int Differences(Preset preset, GameSettings game, Func<string, string> port) =>
        preset.Game.Count(kv => !Equals(Fields[kv.Key].GetValue(Owner(Fields[kv.Key], game)), Parse(Fields[kv.Key], kv.Value))) +
        preset.Port.Where(kv => Settable(kv.Key)).Count(kv => !Same(Settings.Get(kv.Key), port(kv.Key), kv.Value)) +
        (OtherSize(game) ? 1 : 0);

    // A port setting the tab can change: not set outside, none of its hooks skipped or failed
    public static bool Settable(string key) =>
        Settings.Get(key) is var s && s.Outside == null && !s.Hooks.Any(h => Hooks.Unavailable(h) != null);

    // A preset's card: its values become the pending changes of the game's copy of its settings and of the tab
    public static void Use(Preset preset, GameSettings pending, IDictionary<string, string> port)
    {
        foreach (var (name, value) in preset.Game)
            Fields[name].SetValue(Owner(Fields[name], pending), Parse(Fields[name], value));
        foreach (var (key, value) in preset.Port.Where(kv => Settable(kv.Key)))
            port[key] = value;
        if (FullscreenSize(pending) is { Width: > 0 } size)
        {
            pending.ScreenWidth = size.Width;
            pending.ScreenHeight = size.Height;
        }
    }

    // Whether these settings are the preset's
    public static bool Matches(Preset preset, GameSettings game, Func<string, string> port) =>
        preset.Game.All(kv => Equals(Fields[kv.Key].GetValue(Owner(Fields[kv.Key], game)), Parse(Fields[kv.Key], kv.Value))) &&
        preset.Port.Where(kv => Settable(kv.Key)).All(kv => Same(Settings.Get(kv.Key), port(kv.Key), kv.Value)) &&
        !OtherSize(game);

    // In Fullscreen, a Resolution other than the desktop's size: 0 x 0 is the window's, which the game takes (Reset's)
    private static bool OtherSize(GameSettings game) =>
        FullscreenSize(game) is { Width: > 0 } size && (game.ScreenWidth, game.ScreenHeight) != (0, 0) &&
        (game.ScreenWidth != size.Width || game.ScreenHeight != size.Height);

    private static bool _displayFailed;

    // In Fullscreen, the size the screen's desktop has; 0 x 0 otherwise, or when macOS doesn't say
    private static (int Width, int Height) FullscreenSize(GameSettings game)
    {
        if (_displayFailed || game.ScreenDisplayMode != GameSettings.DisplayMode.Fullscreen)
            return default;
        try
        {
            return Displays.Desktop(GameSettings.GetMonitor(game.ScreenIndex, game.ScreenName)) is { } desktop
                ? (desktop.Width, desktop.Height)
                : default;
        }
        catch (Exception e)
        {
            _displayFailed = true;
            Hooks.Fail(nameof(Presets), e);
            return default;
        }
    }

    // A scale's values are numbers ("1" and "1.0" are the same)
    private static bool Same(PortSetting s, string a, string b) =>
        a == b || s.Kind == "scale" && double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
        double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) && Math.Abs(x - y) < 1e-6;

    private static object Owner(FieldInfo field, GameSettings game) =>
        field.DeclaringType == typeof(GameSettings) ? game : game.Graphics;

    private static object? Parse(FieldInfo field, string value)
    {
        var type = field.FieldType;
        if (type.IsEnum)
            return Enum.TryParse(type, value, false, out var e) && Enum.IsDefined(type, e!) ? e : null;
        if (type == typeof(bool))
            return bool.TryParse(value, out var b) ? b : null;
        if (type == typeof(ushort))
            return ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var u) ? u : null;
        if (type == typeof(int))
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : null;
        return null;
    }

    // The chip's name ("Apple M2 Pro", for the log) and the memory (KSA_PORT_MEMORY_GB stands in for it)
    private static Mac Detect() => new(Sysctl.Text("machdep.cpu.brand_string"), AutoMemorySaving.MemoryGb());
}
