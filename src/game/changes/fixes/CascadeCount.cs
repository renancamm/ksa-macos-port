using System.Linq;
using HarmonyLib;
using KSA;

namespace KsaMetal.Hooks.Fixes;

// Cascade count. The game builds its shadow cascades once, at its start, but the settings window's restart check
// (GameSettings.RequiresRestartOnApply) leaves their count (the start popup's Cascade Count, 3 to 6) out, and the window
// doesn't show it: a Mac Port tab preset that changes it alone would apply without the restart popup and do nothing until
// the next start. A postfix there asks for the restart, and the Mac Port tab counts the change among its own pending
// ones (MacPortTab).
[Hook(Phase.Default)]
internal static class CascadeCount
{
    public static string Apply(Harmony harmony)
    {
        var count = Find.Field(typeof(GameSettings.GraphicsSettings),
            nameof(GameSettings.GraphicsSettings.ShadowMapCascadeCount));
        var restart = Find.Method(typeof(GameSettings), "RequiresRestartOnApply");
        if (PatchProcessor.GetOriginalInstructions(restart).Any(i => i.LoadsField(count)))
            throw new Skip("the game asks for a restart when the cascade count changes");
        harmony.Patch(restart, postfix: new HarmonyMethod(typeof(CascadeCount), nameof(RestartPostfix)));
        return "on";
    }

    private static void RestartPostfix(GameSettings __instance, ref bool __result)
    {
        if (__instance.Graphics.ShadowMapCascadeCount != GameSettings.Current.Graphics.ShadowMapCascadeCount)
            __result = true;
    }
}
