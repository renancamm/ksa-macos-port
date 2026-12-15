using System;
using Brutal.Numerics;
using HarmonyLib;
using KSA;

namespace KsaMetal.Hooks.Features;

// No Orbit Ambient Occlusion, no_orbit_ambient_occlusion (port-settings.toml). The game's ambient occlusion
// (AmbientOcclusionRenderer.Render, FidelityFX CACAO: five passes over the screen) runs wherever the view is, about 1 ms
// of an M5's frame at Quality, also from orbit, where all it reaches is the terrain hundreds of kilometres below: it
// darkens its folds slightly. With the camera OrbitAltitude above the nearby body and no vessel within VesselDistance
// of it (a vessel close by keeps its own shading), the hook takes the game's own path for a frame without it (its
// orthographic case): the output marked invalid, so the shaders read the neutral texture, and no passes. The passes'
// images keep the states the game leaves them in, so the next frame that draws it starts as after that case.
[Hook(Phase.Default, Switch = nameof(Settings.NoOrbitAmbientOcclusion))]
internal static class OrbitAmbientOcclusion
{
    private const double OrbitAltitude = 100_000.0;  // metres above the mean radius
    private const double VesselDistance = 5_000.0;  // metres from the camera
    private static AccessTools.FieldRef<bool> _outputValid = null!;
    private static bool _failed;  // the passes drawn from then on (Hooks.Fail)

    public static string Apply(Harmony harmony)
    {
        _outputValid = AccessTools.StaticFieldRefAccess<bool>(
            Find.Field(typeof(AmbientOcclusionRenderer), "_outputValid", typeof(bool)));
        var render = Find.Method(typeof(AmbientOcclusionRenderer), "Render");
        if (!render.IsStatic || render.GetParameters().Length != 3)
            throw new Skip("AmbientOcclusionRenderer.Render changed");
        Guard.Patch(harmony, render, typeof(OrbitAmbientOcclusion), nameof(RenderGuard));
        return "on";
    }

    private static bool RenderGuard()
    {
        if (_failed)
            return true;
        try
        {
            if (!InOrbit())
                return true;
        }
        catch (Exception e)
        {
            _failed = true;
            Hooks.Fail(nameof(OrbitAmbientOcclusion), e);
            return true;
        }
        _outputValid() = false;
        return false;
    }

    private static bool InOrbit()
    {
        var camera = Program.GetRenderCamera();
        var body = camera?.NearbyCelestial;  // null past 80,000 km above the nearest body, and in the vehicle editor
        if (body == null)
            return false;
        double3 position = camera!.PositionEcl;
        if ((position - body.GetPositionEcl()).Length() - body.MeanRadius < OrbitAltitude)
            return false;
        foreach (var vessel in Program.VehiclesInFrame)
            if ((vessel.GetPositionEcl() - position).Length() < VesselDistance)
                return false;
        return true;
    }
}
