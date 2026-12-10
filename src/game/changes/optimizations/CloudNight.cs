using System;
using Brutal.Numerics;
using KSA;
using KSA.Atmosphere.Rendering;

namespace KsaMetal.Hooks.Optimizations;

// How deep in the night a place is, for Lighter Orbit Cloud Shadows (the cloud volumes) and Skip Unlit Clouds (the
// clouds' march). The sun lights the air up to one atmosphere's horizon (acos(R / top)) past the planet's shadow line;
// a point sees the air up to its own horizon and that air's beyond it. Past both, with Margin to spare, neither the sun
// nor a sunlit sky reaches it (single scattering).
internal static class CloudNight
{
    private const double Margin = 5.0 * Math.PI / 180.0;

    // The sun's angle from a place's zenith, from the planet's centre (camera: a place relative to it, ecliptic axes);
    // NaN without a sun
    internal static double FromSun(AtmosphericBody body, double3 place)
    {
        var sun = Universe.CurrentSystem?.GetWorldSun();
        if (sun == null)
            return double.NaN;
        double3 toSun = double3.NormalizeOrZero(sun.GetPositionEcl() - body.GetPositionEcl());
        return Math.Acos(Math.Clamp(double3.Dot(double3.NormalizeOrZero(place), toSun), -1.0, 1.0));
    }

    // The angle past the shadow line beyond which no light reaches any point of the air, the ground or the clouds (up
    // to cloudTop from the centre): a point sees the air up to its own horizon and that air's, lit by the sun up to
    // one atmosphere's horizon past the line, so the highest point's horizon and two atmosphere's horizons, with
    // Margin. NaN without an atmosphere
    internal static double AirBound(AtmosphericBody body, double cloudTop)
    {
        var atmosphere = body.BodyTemplate.AtmosphereReference;
        if (atmosphere == null)
            return double.NaN;
        double radius = body.MeanRadius, top = Math.Max(radius + (double)atmosphere.Visual.Height, cloudTop);
        double air = Math.Acos(Math.Min(radius / (radius + (double)atmosphere.Visual.Height), 1.0));
        return Math.Acos(Math.Min(radius / top, 1.0)) + 2.0 * air + Margin;
    }

    // Whether every cloud a camera above the clouds can see, out to its horizon and the clouds' horizon beyond it, is
    // past the line by more than twice the atmosphere's horizon (a cloud lit by the air above it, the air by the sun),
    // with Margin: the clouds there hold no light (Lighter Orbit Cloud Shadows)
    internal static bool Covers(AtmosphericBody body, CloudLayerRenderData[] layers, double3 camera)
    {
        var atmosphere = body.BodyTemplate.AtmosphereReference;
        double fromSun = FromSun(body, camera);
        if (double.IsNaN(fromSun) || atmosphere == null || layers.Length == 0)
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
        return fromSun - reach > Math.PI / 2 + twilight + Margin;
    }
}
