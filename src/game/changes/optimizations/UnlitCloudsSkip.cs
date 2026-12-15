using System;
using System.Linq;
using System.Reflection;
using Brutal.Collections;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using KSA.Atmosphere.Rendering;
using KSA.Atmosphere.Rendering.ShaderStructs;
using KSA.Rendering.Lighting;

namespace KsaMetal.Hooks.Optimizations;

// Skip Unlit Clouds, skip_unlit_clouds (port-settings.toml). Below the clouds' orbit transition (Earth's 1,500 km) the
// clouds' march (RaymarchCloud.comp, CloudRenderer.RenderCloudLayers) runs whatever the light: in low orbit over the
// night side about 2-3 ms of an M5's frame at Quality, for clouds that come out black. A cloud's light is the sun's
// through the transmittance to it, which is 0 past the planet's shadow line, the sky's around it and the air's between
// it and the eye, both dark where the sun lights no air the cloud or the eye can see (CloudNight.AirBound); what the
// cloud hides behind it is the night side, as dark. Not the stars beyond the planet's edge, which the clouds along it
// dim, nor what glows under them: the game's lights (a vessel's lights, an engine's plume and the light it casts, an
// explosion) and vessels' own glowing parts (windows, status lights).
//
// While the camera is above the clouds and every light of the view, with its range, and every vessel stays Margin
// above the cloud tops, the hook writes the bound into the layers' per-frame data (padding0, as minus its sine; 0
// otherwise), and the march (unlit-clouds.edits) skips each pixel whose ray, from where it enters the atmosphere to the
// ground, lies past it, but not within four upscaling blocks of the planet's edge (the upscaler builds the pixels
// beyond it from these; with the margin they vary only as from run to run, and a wider one comes no closer). When the
// whole view is past the bound (the view's four corner rays meet the planet, whose outline on the screen is convex,
// and the whole cap within the camera's horizon is past it), the hook skips the layers' march itself: the game's
// own path for a frame without clouds (the setting Show Clouds off), which also skips their upscaling and their place
// on the screen. The clouds' data still moves on each frame (their scroll and flow, the upscaler's matrices), and the
// upscaler's history starts again on the first frame they are drawn, as after any frame without them. Seen from above
// the clouds the game draws the aurora and the airglow after them (AuroraRenderer.Prepare), so the clouds never hid
// them. Neither while rocket smoke was drawn this frame (it shares the clouds' targets and upscaler, and the clouds
// stop at it).
[Hook(Phase.Default, Switch = nameof(Settings.SkipUnlitClouds))]
internal static class UnlitCloudsSkip
{
    private const double Margin = 10_000.0;  // metres: a plume's length beyond its light, a vessel's size
    private static bool _night;
    private static bool _failed;  // 0 written and the march drawn from then on (Hooks.Fail)
    private static FieldInfo _firstFrameRendered = null!, _viewport = null!, _shaderSlot = null!;
    private static AccessTools.FieldRef<ClusteredLightSystem, NativeList<Light>[]> _lights = null!;
    private static AccessTools.StructFieldRef<DynamicLayerData, float> _bound = null!;

    public static string Apply(Harmony harmony)
    {
        var resources = AccessTools.Inner(typeof(CloudRenderer), "ViewportResources")
            ?? throw new Skip("CloudRenderer.ViewportResources is gone");
        _firstFrameRendered = Find.Field(resources, "FirstFrameRendered");
        _viewport = Find.Field(resources, "Viewport");
        if (_viewport.FieldType != typeof(IViewport))
            throw new Skip("CloudRenderer.ViewportResources.Viewport changed");
        _shaderSlot = Find.Field(resources, "ShaderSlot", typeof(int));
        // The lights the game hands each view's forward shading, by its shader slot (WriteForwardLights)
        _lights = AccessTools.FieldRefAccess<ClusteredLightSystem, NativeList<Light>[]>(
            Find.Field(typeof(ClusteredLightSystem), "_forwardLightCollections", typeof(NativeList<Light>[])));
        // The march's bound (unlit-clouds.edits): the layer's per-frame padding0, which the game zeroes, never writes
        _bound = AccessTools.StructFieldRefAccess<DynamicLayerData, float>(
            Find.Field(typeof(DynamicLayerData), "padding0", typeof(float)));
        var render = Find.Method(typeof(CloudRenderer), "RenderVolumetricsWithUpscaling");
        if (!Takes(render, "layersRenderData", typeof(CloudLayerRenderData[]))
            || !Takes(render, "frameIndex", typeof(int))
            || !Takes(render, "atmosphericBody", typeof(AtmosphericBody))
            || !Takes(render, "planetRelativeCameraPosition", typeof(double3))
            || !Takes(render, "inResources", resources))
            throw new Skip("CloudRenderer.RenderVolumetricsWithUpscaling changed");
        var layers = Find.Method(typeof(CloudRenderer), "RenderCloudLayers");
        if (layers.ReturnType != typeof(bool) || !Takes(layers, "volumetricTargetsInitialized", typeof(bool))
            || !Takes(layers, "inResources", resources))
            throw new Skip("CloudRenderer.RenderCloudLayers changed");
        // The callee first, then its caller: a patch reaches only code compiled after it (Phase.AfterCallees' rule)
        Guard.Patch(harmony, layers, typeof(UnlitCloudsSkip), nameof(LayersGuard));
        harmony.Patch(render, prefix: new HarmonyMethod(typeof(UnlitCloudsSkip), nameof(RenderPrefix)));
        return "on";
    }

    private static bool Takes(MethodInfo method, string name, Type type) =>
        method.GetParameters().Any(p => p.Name == name && p.ParameterType == type);

    // The view's camera relative to the planet, ecliptic axes, as the sun's direction and the camera's own (ego) frame.
    // Before the game writes the layers' frame data and records the march
    private static void RenderPrefix(object inResources, int frameIndex, CloudLayerRenderData[] layersRenderData,
        AtmosphericBody atmosphericBody, double3 planetRelativeCameraPosition)
    {
        int slot = (int)_shaderSlot.GetValue(inResources)!;
        float written = 0f;
        _night = false;
        if (!_failed)
        {
            try
            {
                written = Bound(inResources, slot, layersRenderData, atmosphericBody, planetRelativeCameraPosition);
            }
            catch (Exception e)
            {
                _failed = true;
                Hooks.Fail(nameof(UnlitCloudsSkip), e);
            }
        }
        foreach (var layer in layersRenderData)
        {
            var data = layer.GetViewportData(slot);
            if (data?.DynamicLayerDataMemory != null)
                _bound(ref data.DynamicLayerDataMemory.Offset(frameIndex * CloudRenderer.DynamicLayerDataStride)
                    .As<DynamicLayerData>()) = written;
        }
    }

    // The march's bound for the layers (0: none), and whether the whole view is in the night (_night)
    private static float Bound(object inResources, int slot, CloudLayerRenderData[] layersRenderData,
        AtmosphericBody atmosphericBody, double3 planetRelativeCameraPosition)
    {
        double cloudTop = 0.0;
        foreach (var layer in layersRenderData)
            cloudTop = Math.Max(cloudTop, layer.TopRadius);
        double3 planet = -planetRelativeCameraPosition;
        double distance = planetRelativeCameraPosition.Length(), radius = atmosphericBody.MeanRadius;
        double bound = CloudNight.AirBound(atmosphericBody, cloudTop);
        bool allowed = distance > cloudTop && bound < Math.PI / 2
            && LightsAbove(slot, planet, cloudTop + Margin) && VesselsAbove(atmosphericBody, cloudTop + Margin);
        // Every pixel's: the rays all end on the ground within the camera's horizon
        _night = allowed && _viewport.GetValue(inResources) is IViewport viewport
            && AllOnPlanet(viewport.GetCamera(), planet, radius)
            && CloudNight.FromSun(atmosphericBody, planetRelativeCameraPosition) - Math.Acos(radius / distance)
                > Math.PI / 2 + bound;
        return allowed ? -(float)Math.Sin(bound) : 0f;
    }

    // Whether every light of the view reaches no lower than radius from the planet's centre (planet, in the camera's
    // frame, as the lights' positions). Without the game's light system, none is known: no
    private static bool LightsAbove(int slot, double3 planet, double radius)
    {
        if (Program.LightSystem is not ClusteredLightSystem system)
            return false;
        var lists = _lights(system);
        if (slot < 0 || slot >= lists.Length)
            return false;
        // A view's forward list holds its first 256; the main view's clustered list, all of its lights to 1024
        return Above(lists[slot].AsSpan(), planet, radius) && Above(system.Lights, planet, radius);
    }

    // Whether every vessel (kittens on EVA among them) is at least radius from the planet's centre: their glowing parts
    // are no lights
    private static bool VesselsAbove(AtmosphericBody body, double radius)
    {
        double3 centre = body.GetPositionEcl();
        foreach (var vessel in Program.VehiclesInFrame)
            if ((vessel.GetPositionEcl() - centre).Length() < radius)
                return false;
        return true;
    }

    private static bool Above(Span<Light> lights, double3 planet, double radius)
    {
        foreach (ref readonly var light in lights)
            if ((light.Position - planet).Length() - light.Range < radius)
                return false;
        return true;
    }

    // Whether the rays through the view's corners all meet the sphere of the planet's mean radius, its centre at
    // planet in the camera's frame. Reverse depth: 1 is the near plane
    private static bool AllOnPlanet(Camera camera, double3 planet, double radius)
    {
        foreach (var (x, y) in new[] { (-1.0, -1.0), (1.0, -1.0), (-1.0, 1.0), (1.0, 1.0) })
        {
            double3 origin = camera.NdcToEgo(new double3(x, y, 1.0));
            double3 direction = double3.NormalizeOrZero(camera.NdcToEgo(new double3(x, y, 0.5)) - origin);
            double3 toPlanet = planet - origin;
            double along = double3.Dot(toPlanet, direction);
            double closest = double3.Dot(toPlanet, toPlanet) - along * along;
            if (along <= 0.0 || closest >= radius * radius || double.IsNaN(closest))
                return false;
        }
        return true;
    }

    // false skips the march: no layer drawn, and the method returns false. The history the upscaler holds is from
    // before the night: the first frame drawn again starts it over (GetPreviousFrameViewProjection)
    private static bool LayersGuard(object inResources, bool volumetricTargetsInitialized)
    {
        if (!_night || volumetricTargetsInitialized)
            return true;
        _firstFrameRendered.SetValue(inResources, false);
        return false;
    }
}
