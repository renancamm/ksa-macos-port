using System;
using HarmonyLib;
using KSA;

namespace KsaMetal.Hooks.Features;

// Lighter Sun Shadows, lighter_sun_shadows (port-settings.toml): the maps of the sun's shadow cascades are at most 2048
// pixels wide (the game's 4096), limited where the game reads their size, so its setting keeps the player's value. The
// terrain's own shadows are another map.
//
// Fewer cascades than the game's 6 are no option. Since KSA 6121 each count has its own split distances
// (CascadedShadowSystem.GetDefaultDepthSlices), and with 4 the first reaches 8 m instead of 2: sunlight leaks onto
// shaded parts close to the camera (a kitten's helmet and suit), for 1-3 % of the GPU's time.
[Hook(Phase.BeforeCallers, Switch = nameof(Settings.LighterSunShadows))]
internal static class SunShadows
{
    private const int LargestMap = 2048;

    public static string Apply(Harmony harmony)
    {
        harmony.Patch(Find.Method(typeof(GameSettings), nameof(GameSettings.GetCascadedShadowMapSize)),
            postfix: new HarmonyMethod(typeof(SunShadows), nameof(MapSizePostfix)));
        return $"maps at most {LargestMap} pixels wide";
    }

    private static void MapSizePostfix(ref int __result) => __result = Math.Min(__result, LargestMap);
}
