using HarmonyLib;
using KSA;

namespace KsaMetal.Hooks.Features;

// Fewer Smoke Steps, fewer_smoke_steps (port-settings.toml): RaymarchVolumetricTrail.comp steps through rocket
// smoke at 0.075 of the plume's radius (ADAPTIVE_STEP_SIZE_RADIUS_FRACTION) plus a share of the distance, and marches
// toward the sun for the smoke's self-shadow at every step. The port's shader edit (smoke-steps.edits) makes the
// radius share 0.15, twice as large, through trails and 0.1125, 1.5 times as large, through explosion gas (the march's
// own explosionGas; twice as large broke up a fireball's skin at 1:1, yellow fire through a ragged skin), where the
// trail data's spare padding0 (fireLightPadding0 in the shader) is 1, which a postfix on
// VolumetricTrailShadowCascades.Fit sets each frame: Fit takes the frame's data by reference just before the game
// writes it to the GPU. Explosions scale that step down by their own factor. 0.1125 through trails too was about 1 ms
// slower from above and 0.3 ms slower in the explosion (KSA 5901).
[Hook(Phase.Default, Switch = nameof(Settings.FewerSmokeSteps))]
internal static class SmokeSteps
{
    private static AccessTools.StructFieldRef<VolumetricTrailData, int> _flag = null!;

    public static string Apply(Harmony harmony)
    {
        var fit = Find.Method(typeof(VolumetricTrailShadowCascades), nameof(VolumetricTrailShadowCascades.Fit));
        var field = Find.Field(typeof(VolumetricTrailData), "padding0", typeof(int));
        _flag = AccessTools.StructFieldRefAccess<VolumetricTrailData, int>(field);
        harmony.Patch(fit, postfix: new HarmonyMethod(typeof(SmokeSteps), nameof(Postfix)));
        return "steps x2 of the radius in trails, x1.5 in explosion gas";
    }

    private static void Postfix(ref VolumetricTrailData trailData) => _flag(ref trailData) = 1;
}
