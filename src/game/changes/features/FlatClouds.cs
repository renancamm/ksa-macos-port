using HarmonyLib;
using KSA;
using KSA.Atmosphere.Rendering;

namespace KsaMetal.Hooks.Features;

// Flat Clouds in High Orbit, flat_clouds_in_high_orbit (port-settings.toml). A body's clouds switch from the volumetric
// march to the 2D layer across its band, OrbitTransitionStartAltitude to OrbitTransitionEndAltitude above the mean
// radius (Astronomicals.xml): the 2D layer fully in by the band's first quarter, the volumes fading out from there to
// its end, both drawn in between. Earth's band is 500-1500 km, so from 500 km up the frame pays for both, its slowest
// orbit views (about 8 ms of an M5's frame at Quality at 700-800 km). The hook gives Earth the band 600-700 km before
// CloudRenderer.PopulatePlanets builds the cloud layers from it (CloudShadowRenderData copies it from them): the
// volumetric clouds alone below 600 km (the game's 2D blend from 500 km gone), the 2D layer alone from 700 km, where
// the cloud volumes stop updating and the clouds' shadows on the ground lose their detail map, as the game's do above
// its band. From 400-500 km the 2D layer is visibly blurred and shows seams, so the band stays above that; other
// bodies keep theirs (Jupiter's clouds are the planet).
[Hook(Phase.Default, Switch = nameof(Settings.FlatCloudsInHighOrbit))]
internal static class FlatClouds
{
    private const string Body = "Earth";
    private const double StartKm = 600.0, EndKm = 700.0;

    public static string Apply(Harmony harmony)
    {
        harmony.Patch(Find.Method(typeof(CloudRenderer), "PopulatePlanets"),
            prefix: new HarmonyMethod(typeof(FlatClouds), nameof(Prefix)));
        return "on";
    }

    // The band is the template's, read again every frame: set before the layers are built, it holds for the session
    private static void Prefix()
    {
        if (Universe.CurrentSystem is not { } system)
            return;
        foreach (var body in system.All.AsSpan())
        {
            if (body is not AtmosphericBody { Id: Body } earth || earth.BodyTemplate.CloudsReference is not { } clouds)
                continue;
            if (clouds.OrbitTransitionEndAltitude.InKilometers() <= EndKm)
                continue;  // already as low (a mod's own band)
            clouds.OrbitTransitionStartAltitude = new DistanceReference(StartKm, DistanceUnit.Kilometers);
            clouds.OrbitTransitionEndAltitude = new DistanceReference(EndKm, DistanceUnit.Kilometers);
        }
    }
}
