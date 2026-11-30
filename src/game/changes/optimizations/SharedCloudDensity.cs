using HarmonyLib;
using KSA.Atmosphere.Rendering;
using KSA.Atmosphere.Rendering.ShaderStructs;

namespace KsaMetal.Hooks.Optimizations;

// Shared Cloud Density, shared_cloud_density (port-settings.toml). ShadowVolume.comp's ambient pass works out, for
// each texel of a cloud layer's ambient volume, how much cloud lies around it: 12 directions of 7 samples, each sample
// the layer's whole density function (its coverage maps, shape and noise). The direct pass of the same volumes has
// already stored the density of every layer at each texel it updates, in a volume the ambient pass binds without
// reading. With the hook, the port's shader edit (shared-cloud-density.edits) reads the ambient's samples from that
// volume, the texel nearest each sample, where a layer's per-frame data has its spare padding0 at 1. The game zeroes
// that data when it makes a layer's buffer and never writes padding0: a postfix on GetOrCreateViewportData sets it in
// every frame's copy. The game puts no barrier between a layer's direct and ambient passes: where the ambient reads a
// texel the direct pass rewrites in the same frame it gets either that frame's density or the one before, both the
// layer's density there a moment apart.
[Hook(Phase.Default, Switch = nameof(Settings.SharedCloudDensity))]
internal static class SharedCloudDensity
{
    private static AccessTools.StructFieldRef<DynamicLayerData, float> _flag = null!;

    public static string Apply(Harmony harmony)
    {
        var field = Find.Field(typeof(DynamicLayerData), "padding0", typeof(float));
        _flag = AccessTools.StructFieldRefAccess<DynamicLayerData, float>(field);
        harmony.Patch(Find.Method(typeof(CloudLayerRenderData), nameof(CloudLayerRenderData.GetOrCreateViewportData)),
            postfix: new HarmonyMethod(typeof(SharedCloudDensity), nameof(Postfix)));
        return "the clouds' ambient reads the density volume";
    }

    private static void Postfix(CloudLayerRenderData.ViewportData __result, int frameCount)
    {
        if (__result?.DynamicLayerDataMemory == null)
            return;
        for (int frame = 0; frame < frameCount; frame++)
            _flag(ref __result.DynamicLayerDataMemory.Offset(frame * CloudRenderer.DynamicLayerDataStride).As<DynamicLayerData>()) = 1f;
    }
}
