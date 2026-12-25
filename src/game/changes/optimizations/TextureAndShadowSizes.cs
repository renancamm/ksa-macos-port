using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using KSA;
using KSA.Rendering;

namespace KsaMetal.Hooks.Optimizations;

// Smaller Textures and Shadows, smaller_textures_and_shadows (port-settings.toml): the game's texture and shadow sizes
// with limits on top, where the game reads them, so its settings keep the player's values and the row off gives them
// back. The planets' and the vessels' textures (the Graphics tab's caps, where 0 is none) and the terrain's and the
// sun's shadow maps are at most 2048 pixels wide, and the planets' streamed textures at most 512 MB. That budget, on
// automatic (0), is live: every frame, 90 % of the GPU budget the driver reports, less the rest of the game's GPU
// memory; a value caps the live one. With an 8 GB Mac's GPU budget (5.3 GB) and the other limits, the solar system
// tour's footprint is 60-550 MB higher on automatic than at 512. The sun's shadow map has a second row that limits it,
// Lighter Sun Shadows (SunShadows): the same size, whichever of the two is on.
[Hook(Phase.BeforeCallers, Switch = nameof(Settings.SmallerTexturesAndShadows))]
internal static class TextureAndShadowSizes
{
    private const int Largest = 2048;
    private const ushort StreamingMb = 512;

    public static string Apply(Harmony harmony)
    {
        harmony.Patch(Find.Method(typeof(GameSettings), nameof(GameSettings.GetMaxTextureSize), typeof(TextureCategory), typeof(ushort)),
            postfix: new HarmonyMethod(typeof(TextureAndShadowSizes), nameof(TexturePostfix)));
        foreach (var size in new[] { nameof(GameSettings.GetTerrainShadowMapSize), nameof(GameSettings.GetCascadedShadowMapSize) })
            harmony.Patch(Find.Method(typeof(GameSettings), size),
                postfix: new HarmonyMethod(typeof(TextureAndShadowSizes), nameof(ShadowPostfix)));
        // The sizes hold without the budget, should a KSA update move it
        bool budget = Hooks.Part("Smaller Textures and Shadows' streaming budget", () =>
            harmony.Patch(Find.Method(typeof(CelestialTextureStreamer), "ResolveBudget"),
                transpiler: new HarmonyMethod(typeof(TextureAndShadowSizes), nameof(BudgetTranspiler))));
        return $"textures and shadow maps at most {Largest} pixels wide" + (budget ? $", texture streaming at most {StreamingMb} MB" : "");
    }

    // The planets' height, normal and biome maps (TextureCategory.TerrainHeight) keep their size, as with the game's own
    // caps
    private static void TexturePostfix(TextureCategory category, ref int __result)
    {
        if (category is TextureCategory.Vessel or TextureCategory.Terrain)
            __result = Limit(__result, Largest);
    }

    private static void ShadowPostfix(ref int __result) => __result = Math.Min(__result, Largest);

    private static IEnumerable<CodeInstruction> BudgetTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var budget = Find.Field(typeof(GameSettings.GraphicsSettings), nameof(GameSettings.GraphicsSettings.TextureStreamingBudget));
        int load = Find.Once(code, c => c.LoadsField(budget), budget.Name);
        code.Insert(load + 1, new CodeInstruction(OpCodes.Call, Find.Method(typeof(TextureAndShadowSizes), nameof(Budget))));
        return code;
    }

    private static ushort Budget(ushort megabytes) => (ushort)Limit(megabytes, StreamingMb);

    // 0, no limit or automatic, becomes the limit
    private static int Limit(int value, int atMost) => value == 0 ? atMost : Math.Min(value, atMost);
}
