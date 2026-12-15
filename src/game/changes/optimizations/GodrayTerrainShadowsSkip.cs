using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA;
using KSA.Atmosphere.Rendering.ShaderStructs;

namespace KsaMetal.Hooks.Optimizations;

// Skip Godray Terrain Shadows, skip_godray_terrain_shadows (port-settings.toml). The godrays (Godrays.comp) march 50
// steps through the air along each ray and look up the terrain's sun shadow map at every step: a depth map (up to 8192
// x 8192) over about 1300 km, read at scattered places, most of the pass's time (1.4 of its 2.5 ms at the full display
// on an M5). Most of those steps are high in the air, where no terrain can shade them: the sun's ray from a point above
// every mountain, with the sun over the point's horizon, only climbs; with the sun below it, the ray's lowest point is
// at r sqrt(1 - mu^2) from the planet's centre (r the point's distance, mu the sun's cosine to the point's zenith).
// Where that stays above the highest terrain the shadow is 1, lit, and the edits (godray-terrain-shadows.edits) skip
// the lookup, within the shadow map's depth range (beyond it the game's comparison fails): the same image. The
// terrain's top is the body's mean radius plus 1.5 times the higher of the game's own estimate
// (CelestialTerrain.MaxTerrainHeightApprox, 4096 samples and a search around the highest, which can still miss a
// narrow peak) and the height map's maximum, plus 5 km. The bound is that total, which must cover the height map's
// maximum and every modifier stacked on it, as it does for KSA 5949's bodies with an atmosphere: Earth's 8.6 + 6.8 km
// against a top 17.9 km above the mean radius, Mars' 26 km against 37; bodies without a height map have no modifiers, a
// sphere. The modifiers have no maximum the game keeps (they come from its biome maps), so a new body is checked by
// hand. A generous top costs little: most skipped steps are far higher. It is read from the body with the atmosphere,
// whose centre the march is relative to. The hook writes it into the godrays' uniform data (GodrayReprojectionData: 128
// bytes, the game's reprojection matrix in the first 64) at byte 64 of the frame's slot, before the game records the
// pass; with the setting off it stays 0 and the edits skip nothing. The clouds' march (RaymarchCloud.comp) shares the
// godrays' march but not their data: it looks up as before.
[Hook(Phase.Default, Switch = nameof(Settings.SkipGodrayTerrainShadows))]
internal static class GodrayTerrainShadowsSkip
{
    private const double Pad = 1.5, Margin = 5000.0;  // metres: the bound is checked for KSA 5949's bodies (above)
    private const int TopOffset = 64;  // bytes into GodrayReprojectionData
    private static AccessTools.FieldRef<AtmosphereRenderer, MappedMemory>? _memory;
    private static bool _failed;  // 0 written from then on: the edits skip nothing (Hooks.Fail)

    public static string Apply(Harmony harmony)
    {
        var fields = typeof(GodrayReprojectionData).GetFields(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (fields.Length != 1 || fields[0].FieldType != typeof(float4x4)
            || typeof(GodrayReprojectionData).StructLayoutAttribute?.Size != 128)
            throw new Skip("GodrayReprojectionData changed");
        _memory = AccessTools.FieldRefAccess<AtmosphereRenderer, MappedMemory>(
            Find.Field(typeof(AtmosphereRenderer), "_dynamicGodrayDataMemory"));
        var render = Find.Method(typeof(AtmosphereRenderer), "RenderGodrays");
        var parameters = render.GetParameters();
        if (!parameters.Any(p => p.Name == "frameIndex" && p.ParameterType == typeof(int))
            || !parameters.Any(p => p.Name == "planetInstance"
                && p.ParameterType == typeof(PlanetTransparenciesRenderer.PlanetWithTransparencyInstance)))
            throw new Skip("AtmosphereRenderer.RenderGodrays changed");
        harmony.Patch(render, prefix: new HarmonyMethod(typeof(GodrayTerrainShadowsSkip), nameof(Prefix)));
        return "on";
    }

    // Before the game writes the frame slot's matrix and records the pass
    private static void Prefix(AtmosphereRenderer __instance, int frameIndex,
        PlanetTransparenciesRenderer.PlanetWithTransparencyInstance planetInstance)
    {
        double top = 0.0;
        if (!_failed)
        {
            try
            {
                top = Top(planetInstance.AtmosphericBody ?? planetInstance.Celestial);
            }
            catch (Exception e)
            {
                _failed = true;
                Hooks.Fail(nameof(GodrayTerrainShadowsSkip), e);
            }
        }
        ref GodrayReprojectionData data = ref _memory!(__instance)
            .Offset(frameIndex * AtmosphereRenderer.GodrayReprojectionDataStride).As<GodrayReprojectionData>();
        Unsafe.Add(ref Unsafe.As<GodrayReprojectionData, float>(ref data), TopOffset / sizeof(float)) = (float)top;
    }

    // The terrain's top as a radius, from the body whose centre the shader's march is relative to
    private static double Top(Celestial body)
    {
        double heightMap = body.BodyTemplate.HeightReference?.Value?.Maximum.InMeters() ?? 0.0;
        return body.MeanRadius + Pad * Math.Max(Math.Max(body.Terrain.MaxTerrainHeightApprox, heightMap), 0.0) + Margin;
    }
}
