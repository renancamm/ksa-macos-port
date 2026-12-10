using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using KSA.Atmosphere.Rendering;

namespace KsaMetal.Hooks.Optimizations;

// Orbit Cloud Shadow Refresh, orbit_cloud_shadow_refresh (port-settings.toml). Below 1,500 km the game refreshes its
// cloud volumes every frame: 24 of the 256 slices of each cloud layer's shadow volume (the sun's light through the
// clouds), 8 of its ambient volume and 4 of the 128 of the cloud lighting volume (CloudShadowVolume.UpdateVolumeDensity,
// UpdateLightingVolumes), about 2.5-3 ms of an M5's frame in low orbit at Quality. What they hold follows the clouds
// and the sun, not the camera: the volumes turn with the clouds and are resampled only when the camera has moved a
// fifth of their reach (MoveVolume; in low orbit about once a minute), and seen from orbit a texel is kilometres wide.
//
// With the camera above OrbitAltitude and the game at most MaxWarp times real time, the hook refreshes OrbitSlices and
// OrbitAmbientSlices a frame and the lighting volume's 4 slices once every OrbitLightingInterval calls, its blend
// weight standing for that many (as Fewer Cloud Shadow Updates does). While the whole region the volumes cover, out to
// the camera's horizon and the clouds' beyond it, is so deep in the night that neither the sun nor the twilight sky
// reaches it (the sun more than twice the atmosphere's own horizon below every point's horizon, with Margin to spare),
// only a full rebuild: no light there for the volumes to hold. After a resample, a full rebuild asked for (Lighter Warp
// Cloud Shadows may skip it), and on coming into orbit from the night, from below OrbitAltitude or from faster warp,
// the game's own counts come back for one sweep of each volume (StartBurst), so a region the volumes newly cover is
// filled as fast as the game fills it; a full rebuild that happens ends the sweep. Fewer Cloud Shadow Updates leaves
// the volumes to this hook while it leads.
// The game has one cloud shadow volume (CloudRenderer's), so the state is static.
[Hook(Phase.Default, Switch = nameof(Settings.OrbitCloudShadowRefresh))]
internal static class OrbitCloudShadowRefresh
{
    private const double OrbitAltitude = 100_000.0;  // metres above the mean radius
    private const double MaxWarp = 10.0;
    private const double Margin = 5.0 * Math.PI / 180.0;
    private const int OrbitSlices = 2, OrbitAmbientSlices = 1, OrbitLightingInterval = 16;
    private const int GameSlices = 24, GameAmbientSlices = 8, GameLightingSlices = 4;
    private const int DirectKind = 0, AmbientKind = 1, LightingKind = 2;

    private enum Mode { Game, Orbit, Night }
    private static Mode _mode = Mode.Game;
    private static int _directBurst, _ambientBurst, _lightingBurst, _lightingCalls, _lightingSpan = 1;
    private static bool _wholeSweep;
    private static AccessTools.FieldRef<CloudShadowVolume, bool> _useFlip = null!;

    // Whether the hook decides the volumes' refresh this frame: Fewer Cloud Shadow Updates stands aside
    internal static bool Leads { get; private set; }

    public static string Apply(Harmony harmony)
    {
        _useFlip = AccessTools.FieldRefAccess<CloudShadowVolume, bool>(
            Find.Field(typeof(CloudShadowVolume), "_shadowVolumeUseFlip"));
        harmony.Patch(Find.Method(typeof(CloudShadowVolume), "UpdateVolumes"),
            prefix: new HarmonyMethod(typeof(OrbitCloudShadowRefresh), nameof(UpdatePrefix)));
        harmony.Patch(Find.Method(typeof(CloudShadowVolume), "MoveVolume"),
            prefix: new HarmonyMethod(typeof(OrbitCloudShadowRefresh), nameof(MovePrefix)),
            // First: the flip as the game left it, before Lighter Warp Cloud Shadows takes back a rebuild it skips
            postfix: new HarmonyMethod(typeof(OrbitCloudShadowRefresh), nameof(MovePostfix)) { priority = Priority.First });
        harmony.Patch(Find.Method(typeof(CloudShadowVolume), "UpdateVolumeDensity"),
            transpiler: new HarmonyMethod(typeof(OrbitCloudShadowRefresh), nameof(DensityTranspiler)));
        harmony.Patch(Find.Method(typeof(CloudShadowVolume), "UpdateLightingVolumes"),
            transpiler: new HarmonyMethod(typeof(OrbitCloudShadowRefresh), nameof(LightingTranspiler)));
        return "on";
    }

    private static void UpdatePrefix(CloudLayerRenderData[] layersRenderData, AtmosphericBody atmosphericBody,
        double3 planetRelativeCameraPosition)
    {
        var mode = ModeFor(layersRenderData, atmosphericBody, planetRelativeCameraPosition);
        // From the night, below OrbitAltitude or faster warp (where Lighter Warp Cloud Shadows skips rebuilds), the
        // volumes may hold another place
        if (mode == Mode.Orbit && _mode != Mode.Orbit)
            StartBurst(whole: true);
        _mode = mode;
        Leads = _mode != Mode.Game;
    }

    private static Mode ModeFor(CloudLayerRenderData[] layers, AtmosphericBody body, double3 camera)
    {
        double radius = body.MeanRadius, distance = camera.Length();
        if (distance - radius < OrbitAltitude || Universe.SimulationSpeed > MaxWarp || layers.Length == 0)
            return Mode.Game;
        var sun = Universe.CurrentSystem?.GetWorldSun();
        var atmosphere = body.BodyTemplate.AtmosphereReference;
        if (sun == null || atmosphere == null)
            return Mode.Orbit;
        double cloudTop = 0.0;
        foreach (var layer in layers)
            cloudTop = Math.Max(cloudTop, layer.TopRadius);
        double atmosphereTop = radius + (double)atmosphere.Visual.Height;
        // The volumes' reach: the camera's horizon, then the clouds' horizon beyond it (GetShadowVolumeDistanceFromPlanet)
        double reach = Math.Acos(radius / distance) + Math.Acos(Math.Min(radius / cloudTop, 1.0));
        // A point lit by the sun or by a sunlit sky above its horizon: the sun at most twice the atmosphere's horizon
        // below its own horizon
        double twilight = 2.0 * Math.Acos(Math.Min(radius / atmosphereTop, 1.0));
        double3 toSun = double3.NormalizeOrZero(sun.GetPositionEcl() - body.GetPositionEcl());
        double fromSun = Math.Acos(Math.Clamp(double3.Dot(double3.NormalizeOrZero(camera), toSun), -1.0, 1.0));
        return fromSun - reach > Math.PI / 2 + twilight + Margin ? Mode.Night : Mode.Orbit;
    }

    // MoveVolume returns false both when the volume stays and when it resampled; a resample or a full rebuild swaps
    // the volumes (flip and flop): the region newly covered fills at the game's pace. A rebuild asked for (__result)
    // and skipped by Lighter Warp Cloud Shadows leaves the volumes in use as they were: the sweep writes whole
    private static void MovePrefix(CloudShadowVolume __instance, out bool __state) => __state = _useFlip(__instance);

    private static void MovePostfix(CloudShadowVolume __instance, bool __result, bool __state)
    {
        if (_useFlip(__instance) != __state && _mode == Mode.Orbit)
            StartBurst(whole: __result);
    }

    // whole: the lighting slices of the sweep are written whole (weight 1), not blended into what they held: they may
    // hold another place's light. A sweep already writing whole goes on doing so
    private static void StartBurst(bool whole)
    {
        _wholeSweep = whole || (_wholeSweep && _lightingBurst > 0);
        _directBurst = (256 + GameSlices - 1) / GameSlices;
        _ambientBurst = 256 / GameAmbientSlices;
        _lightingBurst = 128 / GameLightingSlices;
    }

    // fullRebuild ? 256 : 24 (and 8; the lighting volume's 128 : 4): Count takes what the game chose, before it is stored
    private static IEnumerable<CodeInstruction> DensityTranspiler(IEnumerable<CodeInstruction> instructions) =>
        InsertCounts(instructions, 256, [DirectKind, AmbientKind]);

    private static IEnumerable<CodeInstruction> LightingTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = InsertCounts(instructions, 128, [LightingKind]).ToList();
        var weight = Find.Method(typeof(CloudShadowVolume), "GetLightingBlendWeight");
        int call = Find.Once(code, c => c.Calls(weight), "GetLightingBlendWeight's call");
        code.Insert(call + 1, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(OrbitCloudShadowRefresh), nameof(Spread))));
        return code;
    }

    private static IEnumerable<CodeInstruction> InsertCounts(IEnumerable<CodeInstruction> instructions, int full, int[] kinds)
    {
        var code = instructions.ToList();
        var at = Enumerable.Range(0, code.Count - 1)
            .Where(i => code[i].LoadsConstant(full) && code[i + 1].IsStloc()).ToList();
        if (at.Count != kinds.Length)
            throw new Skip($"the full count {full} before a store found {at.Count} times");
        var count = AccessTools.Method(typeof(OrbitCloudShadowRefresh), nameof(Count));
        for (int k = kinds.Length - 1; k >= 0; k--)
        {
            int store = at[k] + 1;
            var inserted = new CodeInstruction(OpCodes.Ldc_I4, kinds[k]).MoveLabelsFrom(code[store]);
            code.InsertRange(store, [inserted, new CodeInstruction(OpCodes.Call, count)]);
        }
        return code;
    }

    // The slices this call refreshes: a full rebuild's and as the game chose outside orbit; none in the night; in orbit
    // the game's counts for a burst's sweep, else the orbit's. A full rebuild writes every slice: no sweep left to do
    private static int Count(int chosen, int kind)
    {
        _lightingSpan = 1;
        if (chosen >= 128)
        {
            if (kind == DirectKind) _directBurst = 0;
            else if (kind == AmbientKind) _ambientBurst = 0;
            else _lightingBurst = 0;
            return chosen;
        }
        if (_mode == Mode.Game)
            return chosen;
        if (_mode == Mode.Night)
            return 0;
        switch (kind)
        {
            case DirectKind:
                if (_directBurst > 0) { _directBurst--; return GameSlices; }
                return OrbitSlices;
            case AmbientKind:
                if (_ambientBurst > 0) { _ambientBurst--; return GameAmbientSlices; }
                return OrbitAmbientSlices;
            default:
                if (_lightingBurst > 0)
                {
                    _lightingBurst--;
                    _lightingCalls = 0;
                    _lightingSpan = _wholeSweep ? 0 : 1;
                    return GameLightingSlices;
                }
                if (_lightingCalls++ % OrbitLightingInterval != 0)
                    return 0;
                _lightingSpan = OrbitLightingInterval;
                return GameLightingSlices;
        }
    }

    // A lighting refresh in the orbit mode stands for OrbitLightingInterval calls (1 stays 1: a rebuild, high warp); a
    // span of 0 writes whole. UpdateLightingVolumes takes its count before its weight
    private static float Spread(float weight) => _lightingSpan == 0 ? 1f : 1f - MathF.Pow(1f - weight, _lightingSpan);
}
