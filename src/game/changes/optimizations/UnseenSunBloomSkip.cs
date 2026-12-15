using System;
using System.IO;
using Brutal;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA;

namespace KsaMetal.Hooks.Optimizations;

// Skip Unseen Sun Bloom, skip_unseen_sun_bloom (port-settings.toml). The sun bloom (SunbloomRenderer.Render) draws the
// sun's glow and lens flare over each view in four passes, three of them over the whole screen, wherever the sun is:
// 0.6-0.8 ms of an M5's frame at Quality. Every colour they add is a multiple of the flare data's SunDot, the cosine
// between where the camera looks and the sun, clamped to 0..1: the glow (sunbloom.frag), the spokes and the lens orbs
// (sunbloom_blur.comp, which adds the glow), and the merge adds that sum to the view. With the sun 90 degrees or more
// from where the camera looks, SunDot is 0 and the merge adds zeros: the hook skips the four passes then. Nothing else
// reads what they write: their images, and the sun's transmittance average, which they work out from the tile the
// transparencies dim (the CPU resets the tile every frame) and only they read. The game's barriers record each image's
// state. The flare data is read where the GPU reads it, the
// game having written it for the frame (UpdateRenderingResources runs before the render). Only with the game's own
// blur option (1; the others are a debug window's, and some draw without SunDot). The equivalence holds for the stock
// shaders: Apply checks the lines it rests on and skips when they changed.
[Hook(Phase.Default, Switch = nameof(Settings.SkipUnseenSunBloom))]
internal static class UnseenSunBloomSkip
{
    // The game's blur option, the one whose colours all scale with SunDot
    private const int GameBlurOption = 1;
    // What the equivalence rests on, in Content/Core/Shaders/PostProcess
    private static readonly (string File, string Line)[] ShaderLines =
    [
        ("sunbloom.frag", "vec3 flareColor = sunData.sunColor * sunData.sunDot * depthCull * sunPower;"),
        ("sunbloom.frag", "outFragColor = vec4(flareColor, 1.0f);"),
        ("sunbloom_blur.comp",
            "flareColor += spokes(uv, sunPos, sunRadius, sunGlowRadius) * sunData.sunColor"
            + " * sunData.sunDot * depthCull;"),
        ("sunbloom_blur.comp",
            "vec3 lensFlareColor = lensflare(uv, sunPos, distScale) * sunData.sunDot * sunData.flareMultiplier;"),
        ("sunbloom_blur.comp", "flareColor += lensFlareColor * pctvis * sunAverageTransmittance;"),
        ("sunbloom_blur.comp", "vec4 result = vec4(0.0);"),
        ("sunbloom_blur.comp", "result += vec4(allBloomAndFlare(pixelUV, sunPos, pixelUVNoDivide), 0.0);"),
        ("sunbloom_blur.comp", "result += sun;"),
        ("sunbloom_blur.comp", "result *= vec4(averageTransmittance * multiplier, 1.0);"),
        ("sunbloom_merge.comp", "vec4 finalColor = screenCol + vec4(bloom.rgb, 0.0);"),
    ];
    private static AccessTools.FieldRef<SunbloomRenderer, MappedMemory> _memory = null!;
    private static AccessTools.FieldRef<SunbloomRenderer, int> _frameCount = null!;
    private static bool _failed;  // the passes drawn from then on (Hooks.Fail)

    public static string Apply(Harmony harmony)
    {
        string shaders = Path.Combine(Hooks.Resources, "Content", "Core", "Shaders", "PostProcess");
        foreach (var (file, line) in ShaderLines)
        {
            string path = Path.Combine(shaders, file);
            if (!File.Exists(path) || !File.ReadAllText(path).Replace("\r\n", "\n").Contains(line))
                throw new Skip($"the sun bloom's shader changed ({file})");
        }
        // The flare data, one SunFlareData a view and frame, as UpdateShaderPass writes it and Render binds it
        _memory = AccessTools.FieldRefAccess<SunbloomRenderer, MappedMemory>(
            Find.Field(typeof(SunbloomRenderer), "_sunflareMemory", typeof(MappedMemory)));
        _frameCount = AccessTools.FieldRefAccess<SunbloomRenderer, int>(
            Find.Field(typeof(SunbloomRenderer), "_frameCount", typeof(int)));
        Find.Field(typeof(SunFlareData), "SunDot", typeof(float));
        Find.Field(typeof(SunFlareData), "blurOption", typeof(int));
        var render = Find.Method(typeof(SunbloomRenderer), "Render");
        var parameters = render.GetParameters();
        if (parameters.Length != 3 || parameters[1].ParameterType != typeof(IViewport)
            || parameters[2].ParameterType != typeof(int))
            throw new Skip("SunbloomRenderer.Render changed");
        Guard.Patch(harmony, render, typeof(UnseenSunBloomSkip), nameof(RenderGuard));
        return "on";
    }

    // false when the view's flare data adds nothing: the passes are skipped
    private static bool RenderGuard(SunbloomRenderer __instance, IViewport viewport, int frameIndex)
    {
        if (_failed)
            return true;
        try
        {
            ByteSize size = ByteSize.Of<SunFlareData>();
            ByteSize offset = viewport.ShaderSlot * size * _frameCount(__instance) + frameIndex * size;
            ref SunFlareData data = ref _memory(__instance).Offset(offset).As<SunFlareData>();
            return !(data.SunDot == 0f && data.blurOption == GameBlurOption);
        }
        catch (Exception e)
        {
            _failed = true;
            Hooks.Fail(nameof(UnseenSunBloomSkip), e);
            return true;
        }
    }
}
