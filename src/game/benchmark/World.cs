// The world as the benchmark needs it: a new game's or a saved game's, its clock moved for another sun, and for views
// standing still the sea's waves settled at once. The clouds and the sea also change with where the camera has been (the
// game keeps their frames from its start): a test started in a game of its own, going from view to view in the same
// order, looks the same every run; a run in a game already playing, or of other places, doesn't have to.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Brutal.Numerics;
using KSA;
using KSA.Atmosphere.Rendering;

namespace KsaMetal.Benchmark;

public static class World
{
    // The world of a new game: its clock at the start, no vehicles, no kittens on missions
    public static void NewWorld()
    {
        JobSystems.WaitAll();
        var fresh = UniverseData.Create();
        fresh.GameTime = new UniverseTimeReference(UniverseTime.Zero);
        foreach (var system in fresh.CelestialSystems)
        {
            system.Vehicles.Clear();
            system.GroundClutter.Clear();
        }
        fresh.KittenRoster = KittenRosterData.Create();
        Apply(fresh);
    }

    // A saved game, read: the lineup's saves folder (saves/<name>/universe.xml next to it), else the game's own
    // uncompressed saves (by the name in their metadata). Read with the game's serializer; a save of another system is
    // refused, as the game would swap systems over frames (the game's own check: case aside, a save without a system
    // matches). The world is untouched until ApplySave. Returns the save, or what is wrong.
    public static (UniverseData? Data, string? Wrong) ReadSave(string name, string benchmarkFolder)
    {
        string? folder = Path.Combine(benchmarkFolder, "saves", name);
        if (!Directory.Exists(folder))
        {
            GameSaves.Refresh();
            folder = (GameSaves.Find(name) as UncompressedSave)?.Directory.FullName;
        }
        if (folder == null || !File.Exists(Path.Combine(folder, "universe.xml")))
            return (null, $"no save '{name}' (the lineup's saves folder, the game's saves)");
        UniverseData data;
        try
        {
            using var reader = new StreamReader(Path.Combine(folder, "universe.xml"));
            data = GameSaves.UniverseSerializer.Deserialize(reader) as UniverseData ?? throw new InvalidDataException("no universe in it");
            data.OnDataLoad(Mod.Empty);
        }
        catch (Exception e)
        {
            return (null, $"the save '{name}' could not be read: {e.Message}");
        }
        string system = Universe.CurrentSystem?.Id ?? "";
        if (data.SystemId.Length > 0 && !string.Equals(data.SystemId, system, StringComparison.OrdinalIgnoreCase))
            return (null, $"the save '{name}' is of the system '{data.SystemId}', the game is in '{system}'");
        return (data, null);
    }

    // The world of a saved game, as the game applies a load in the same system
    public static void ApplySave(UniverseData data)
    {
        JobSystems.WaitAll();
        Apply(data);
    }

    // The game's clock set to that game time, the world as it is (the planets and the sun where the time puts them); the
    // clouds kept as they were (CloudHold). Not with vehicles in the world: the game makes them again from their state,
    // and the benchmark's steps would act on the old ones. Returns what is wrong, or null.
    public static string? SetTime(double seconds)
    {
        if (Universe.CurrentSystem is { } system && system.All.AsSpan().ToArray().OfType<Vehicle>().Any())
            return "@time: not with vehicles in the world";
        JobSystems.WaitAll();
        double before = Universe.GetElapsedSeconds();
        var now = UniverseData.Create();
        now.GameTime = new UniverseTimeReference(UniverseTime.Zero + seconds);
        Apply(now);
        CloudHold.Shift(Universe.GetElapsedSeconds() - before);
        return null;
    }

    // As the game applies a load: Universe.DeserializeSave, then its windows closed. It leaves the simulation at x1; the
    // director asks for its own speed after it
    private static void Apply(UniverseData data)
    {
        Universe.DeserializeSave(data);
        Program.OnGameLoaded();
    }

    // Views standing still: the sea's waves at once as the wind under the camera makes them. The game eases them towards
    // that wind by 1 % a frame (paused too), so after a jump they would change for seconds, by a number of frames that
    // differs from run to run. Each frame sets the wind it aims for; the next frame starts from there.
    public static void SettleSea()
    {
        if (Program.GetOceanRenderer() is not { } ocean)
            return;
        ocean.EffectiveWindSpeed = ocean.DebugWindSpeed;
        ocean.EffectiveFetch = ocean.DebugWindFetch;
    }
}

// The clouds through a jump of the game's clock (@time): their layers turn over the ground with the game time
// (CloudLayerRenderData.UpdateCommonFrameData, and the shadow volume's CloudShadowVolume.GetPlanetToCloudRotation, each
// AngularRotationSpeed x Universe.GetElapsedSeconds()); the rest of their state goes on frame by frame with the
// simulation's steps, which a jump has none of. Held, they turn as at the game time less the jumps: the same clouds over
// the same ground under the new sun. A prefix scales each layer's rotation speed by (t - jumped) / t for the call, a
// postfix puts back what it changed: on UpdateCommonFrameData, and on the shadow volume's UpdateVolumes for all its
// layers (GetPlanetToCloudRotation is small enough to be inlined into it, out of a patch's reach). At game time 0 itself
// nothing scales: the clouds turn as at 0. Patched at the first jump, idle (no jump) until then and after the run; the
// calls held are counted for the log.
internal static class CloudHold
{
    private static double _jumped;
    private static bool _patched;
    private static Action<CloudLayerRenderData, double3>? _setSpeed;
    private static long _layerCalls, _shadowCalls;

    public static void Shift(double seconds)
    {
        if (!_patched)
            Patch();
        _jumped += seconds;
    }

    // @reset, @load and the run's end: the clouds turn with the game time again; what was held, said in the log
    public static void Release()
    {
        if (_jumped != 0)
            Director.Log($"@time: the clouds held in {_layerCalls} layer updates and {_shadowCalls} shadow volume updates");
        _jumped = 0;
        _layerCalls = _shadowCalls = 0;
    }

    private static void Patch()
    {
        _patched = true;
        var setter = typeof(CloudLayerRenderData).GetProperty(nameof(CloudLayerRenderData.AngularRotationSpeed))?.GetSetMethod(true);
        if (setter == null || Probes.Patcher == null || Probes.Find == null)
        {
            Director.Log("@time: the clouds turn with the new time (their rotation can't be held here)");
            return;
        }
        _setSpeed = (Action<CloudLayerRenderData, double3>)Delegate.CreateDelegate(typeof(Action<CloudLayerRenderData, double3>), setter);
        Try("the clouds", typeof(CloudLayerRenderData), "UpdateCommonFrameData",
            [typeof(int), typeof(int), typeof(double), typeof(double4x4)], nameof(Prefix), nameof(Postfix));
        Try("the cloud shadows", typeof(CloudShadowVolume), "UpdateVolumes", null, nameof(ShadowPrefix),
            nameof(ShadowPostfix));
    }

    // parameters null: the method's own (its name alone in the class)
    private static bool Try(string what, Type type, string name, Type[]? parameters, string prefix, string postfix)
    {
        try
        {
            parameters ??= type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                BindingFlags.Static)?.GetParameters().Select(p => p.ParameterType).ToArray() ?? throw new MissingMethodException(type.Name, name);
            Probes.Patcher!(Probes.Find!(type, name, parameters),
                typeof(CloudHold).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static),
                typeof(CloudHold).GetMethod(postfix, BindingFlags.NonPublic | BindingFlags.Static), null);
            return true;
        }
        catch (Exception e)
        {
            Director.Log($"@time: {what} turn with the new time (not held: {e.Message})");
            return false;
        }
    }

    // The layer's speed before the call when it was scaled, else null
    private static double3? Hold(CloudLayerRenderData layer)
    {
        double t = Universe.GetElapsedSeconds();
        if (_jumped == 0 || t == 0)
            return null;
        double3 speed = layer.AngularRotationSpeed;
        _setSpeed!(layer, speed * ((t - _jumped) / t));
        return speed;
    }

    private static void Prefix(CloudLayerRenderData __instance, out double3? __state)
    {
        __state = Hold(__instance);
        if (__state != null)
            _layerCalls++;
    }

    private static void Postfix(CloudLayerRenderData __instance, double3? __state)
    {
        if (__state is { } speed)
            _setSpeed!(__instance, speed);
    }

    private static void ShadowPrefix(CloudLayerRenderData[] layersRenderData, out double3?[]? __state)
    {
        __state = null;
        if (_jumped == 0 || Universe.GetElapsedSeconds() == 0)
            return;
        __state = new double3?[layersRenderData.Length];
        for (int i = 0; i < layersRenderData.Length; i++)
            __state[i] = Hold(layersRenderData[i]);
        _shadowCalls++;
    }

    private static void ShadowPostfix(CloudLayerRenderData[] layersRenderData, double3?[]? __state)
    {
        if (__state == null)
            return;
        for (int i = 0; i < layersRenderData.Length; i++)
            if (__state[i] is { } speed)
                _setSpeed!(layersRenderData[i], speed);
    }
}

// Under @step the cloud upscaler's frame number is the step's frame count (the frames since the @step), not the game's:
// the rays' placement in their blocks and their dither then fall on the same frames in every run, as the camera does;
// its history starts at the @step's frame (what came before it differs from run to run)
internal static class FrameHold
{
    private static bool _patched;
    private static FieldInfo? _firstFrameRendered;

    public static void Begin()
    {
        if (_patched)
            return;
        _patched = true;
        if (Probes.Patcher == null || Probes.Find == null)
        {
            Director.Log("@step: the clouds' ray placement goes by the game's frames (no patches here)");
            return;
        }
        try
        {
            Patch("UpdateUpscalingData", nameof(Prefix));
            var history = typeof(CloudRenderer).GetMethod("GetPreviousFrameViewProjection", BindingFlags.NonPublic | BindingFlags.Static);
            _firstFrameRendered = history?.GetParameters()[0].ParameterType.GetField("FirstFrameRendered");
            if (_firstFrameRendered != null)
                Patch("GetPreviousFrameViewProjection", nameof(HistoryPrefix));
        }
        catch (Exception e)
        {
            Director.Log($"@step: the clouds' ray placement goes by the game's frames (not held: {e.Message})");
        }
    }

    private static void Patch(string name, string prefix)
    {
        var method = typeof(CloudRenderer).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            ?? throw new MissingMethodException(nameof(CloudRenderer), name);
        Probes.Patcher!(Probes.Find!(typeof(CloudRenderer), name, method.GetParameters().Select(p => p.ParameterType).ToArray()),
            typeof(FrameHold).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static), null, null);
    }

    // The @step's own frame: no history before it (as the game's first frame in a viewport)
    private static void HistoryPrefix(object inResources)
    {
        if (Director.FixedStep > 0 && Director.FixedFrame == 0)
            _firstFrameRendered?.SetValue(inResources, false);
    }

    private static void Prefix(ref int frameNumber)
    {
        if (Director.FixedStep <= 0)
            return;
        frameNumber = (int)Director.FixedFrame;
    }
}
