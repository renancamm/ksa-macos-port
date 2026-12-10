using System;
using Brutal.Numerics;
using KSA;
using KSA.Atmosphere.Rendering;

namespace KsaMetal.Hooks.Optimizations;

// Whether every cloud a camera above the clouds (the caller's test) can see, out to its horizon and the clouds' horizon
// beyond it, lies so deep in the night that neither the sun nor a sunlit sky reaches it: the sun more than twice the
// atmosphere's own horizon below every point's horizon (a point lit by the sky above it, the sky by the sun), with
// Margin to spare.
// Lighter Orbit Cloud Shadows (the cloud volumes) and Skip Unlit Clouds (the clouds' march) ask it.
internal static class CloudNight
{
    private const double Margin = 5.0 * Math.PI / 180.0;

    internal static bool Covers(AtmosphericBody body, CloudLayerRenderData[] layers, double3 camera)
    {
        var sun = Universe.CurrentSystem?.GetWorldSun();
        var atmosphere = body.BodyTemplate.AtmosphereReference;
        if (sun == null || atmosphere == null || layers.Length == 0)
            return false;
        double radius = body.MeanRadius, distance = camera.Length();
        double cloudTop = 0.0;
        foreach (var layer in layers)
            cloudTop = Math.Max(cloudTop, layer.TopRadius);
        double atmosphereTop = radius + (double)atmosphere.Visual.Height;
        // The camera's horizon, then the clouds' horizon beyond it (as the cloud volumes reach,
        // GetShadowVolumeDistanceFromPlanet)
        double reach = Math.Acos(radius / distance) + Math.Acos(Math.Min(radius / cloudTop, 1.0));
        double twilight = 2.0 * Math.Acos(Math.Min(radius / atmosphereTop, 1.0));
        double3 toSun = double3.NormalizeOrZero(sun.GetPositionEcl() - body.GetPositionEcl());
        double fromSun = Math.Acos(Math.Clamp(double3.Dot(double3.NormalizeOrZero(camera), toSun), -1.0, 1.0));
        return fromSun - reach > Math.PI / 2 + twilight + Margin;
    }
}
