using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA;
using KSA.Atmosphere.Rendering;
using KSA.Atmosphere.Rendering.ShaderStructs;

namespace KsaMetal.Hooks.Optimizations;

// Skip Godray Terrain Shadows, skip_godray_terrain_shadows (port-settings.toml). The godrays (Godrays.comp) march 50
// steps through the air along each ray and look up the terrain's sun shadow map at every step: a depth map (2048 x 2048
// by default, up to 16384 x 16384) over about 1300 km, read at scattered places, most of the pass's time (1.4 of its
// 2.5 ms at the full display on an M5). Most of those steps are high in the air, where no terrain can shade them: the
// sun's ray from a point above every mountain, with the sun over the point's horizon, only climbs; with the sun below
// it, the ray's lowest point is at r sqrt(1 - mu^2) from the planet's centre (r the point's distance, mu the sun's
// cosine to the point's zenith). Where that stays above the highest terrain the shadow is 1, lit, and the edits
// (godray-terrain-shadows.edits) skip the lookup: the same image. They skip only where the game's map says lit too:
// within its depth range (beyond it the game's comparison fails), and within 400 km of the camera on the two coarser
// maps the game has since KSA 6121, a curved grid and, from high up, one of the whole body (further out their texels
// are so coarse that they shade points high above every mountain, towards the horizon). The terrain's top is the body's
// mean radius plus 1.5 times the higher of the game's own estimate (CelestialTerrain.MaxTerrainHeightApprox, 4096
// samples and a search around the highest, which can still miss a narrow peak) and the height map's maximum, plus 5 km.
// The bound is that total, which must cover the height map's maximum and every modifier stacked on it, as it does for
// KSA 5949's bodies with an atmosphere: Earth's 8.6 + 6.8 km against a top 17.9 km above the mean radius, Mars' 26 km
// against 37; bodies without a height map have no modifiers, a sphere. The modifiers have no maximum the game keeps
// (they come from its biome maps), so a new body is checked by hand. A generous top costs little: most skipped steps
// are far higher. It is read from the body with the atmosphere, whose centre the march is relative to. The hook writes
// it into the godrays' uniform data (GodrayReprojectionData: 128 bytes, the game's reprojection matrix in the first 64)
// at byte 64 of the frame's slot, before the game records the pass; with the setting off it stays 0 and the edits skip
// nothing.
//
// The clouds' march (RaymarchCloud.comp) marches the same godrays in front of each cloud, 25 steps, and looks the
// shadow up once more at the cloud. It has data of its own, a block a layer and frame (DynamicLayerData: 512 bytes, the
// game's fields in the first 416): the hook writes the top after them.
[Hook(Phase.Default, Switch = nameof(Settings.SkipGodrayTerrainShadows))]
internal static class GodrayTerrainShadowsSkip
{
    private const double Pad = 1.5, Margin = 5000.0;  // metres: the bound is checked for KSA 5949's bodies (above)
    private const int TopOffset = 64;  // bytes into GodrayReprojectionData
    private const int LayerTopOffset = 416, LayerSize = 512;  // bytes into DynamicLayerData, past the game's last field
    private static AccessTools.StructFieldRef<DynamicLayerData, float> _padding = null!;
    private static FieldInfo _shaderSlot = null!;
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
        // The clouds' march: the layers' per-frame data, whose block the game makes larger than what it holds
        _padding = AccessTools.StructFieldRefAccess<DynamicLayerData, float>(
            Find.Field(typeof(DynamicLayerData), "padding1", typeof(float)));
        DynamicLayerData layer = default;
        if (typeof(DynamicLayerData).StructLayoutAttribute?.Size != LayerSize || Unsafe.ByteOffset(
                ref Unsafe.As<DynamicLayerData, byte>(ref layer), ref Unsafe.As<float, byte>(ref _padding(ref layer)))
                != LayerTopOffset - sizeof(float))
            throw new Skip("DynamicLayerData changed");
        var clouds = Find.Method(typeof(CloudRenderer), "RenderVolumetricsWithUpscaling");
        _shaderSlot = Find.Field(AccessTools.Inner(typeof(CloudRenderer), "ViewportResources")
            ?? throw new Skip("CloudRenderer.ViewportResources is gone"), "ShaderSlot", typeof(int));
        parameters = clouds.GetParameters();
        if (!parameters.Any(p => p.Name == "frameIndex" && p.ParameterType == typeof(int))
            || !parameters.Any(p => p.Name == "layersRenderData" && p.ParameterType == typeof(CloudLayerRenderData[]))
            || !parameters.Any(p => p.Name == "atmosphericBody" && p.ParameterType == typeof(AtmosphericBody))
            || !parameters.Any(p => p.Name == "inResources" && p.ParameterType == _shaderSlot.DeclaringType))
            throw new Skip("CloudRenderer.RenderVolumetricsWithUpscaling changed");
        harmony.Patch(render, prefix: new HarmonyMethod(typeof(GodrayTerrainShadowsSkip), nameof(Prefix)));
        harmony.Patch(clouds, prefix: new HarmonyMethod(typeof(GodrayTerrainShadowsSkip), nameof(CloudsPrefix)));
        return "on";
    }

    // Before the game records the clouds' march, whose layers' data it has written by then or writes around the top
    private static void CloudsPrefix(object inResources, int frameIndex, CloudLayerRenderData[] layersRenderData,
        AtmosphericBody atmosphericBody)
    {
        float top = CheckedTop(atmosphericBody);
        int slot = (int)_shaderSlot.GetValue(inResources)!;
        foreach (var layer in layersRenderData)
        {
            var data = layer.GetViewportData(slot);
            if (data?.DynamicLayerDataMemory == null)
                continue;
            ref DynamicLayerData frame = ref data.DynamicLayerDataMemory
                .Offset(frameIndex * CloudRenderer.DynamicLayerDataStride).As<DynamicLayerData>();
            Unsafe.Add(ref Unsafe.As<DynamicLayerData, float>(ref frame), LayerTopOffset / sizeof(float)) = top;
        }
    }

    // Before the game writes the frame slot's matrix and records the pass
    private static void Prefix(AtmosphereRenderer __instance, int frameIndex,
        PlanetTransparenciesRenderer.PlanetWithTransparencyInstance planetInstance)
    {
        float top = CheckedTop(planetInstance.AtmosphericBody ?? planetInstance.Celestial);
        ref GodrayReprojectionData data = ref _memory!(__instance)
            .Offset(frameIndex * AtmosphereRenderer.GodrayReprojectionDataStride).As<GodrayReprojectionData>();
        Unsafe.Add(ref Unsafe.As<GodrayReprojectionData, float>(ref data), TopOffset / sizeof(float)) = top;
    }

    // The terrain's top, 0 (every lookup made) once it couldn't be told
    private static float CheckedTop(Celestial body)
    {
        if (_failed)
            return 0f;
        try
        {
            return (float)Top(body);
        }
        catch (Exception e)
        {
            _failed = true;
            Hooks.Fail(nameof(GodrayTerrainShadowsSkip), e);
            return 0f;
        }
    }

    // The terrain's top as a radius, from the body whose centre the shader's march is relative to
    private static double Top(Celestial body)
    {
        double heightMap = body.BodyTemplate.HeightReference?.Value?.Maximum.InMeters() ?? 0.0;
        return body.MeanRadius + Pad * Math.Max(Math.Max(body.Terrain.MaxTerrainHeightApprox, heightMap), 0.0) + Margin;
    }
}
