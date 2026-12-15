using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA;
using KSA.Atmosphere.Rendering;
using KSA.Atmosphere.Rendering.ShaderStructs;
using KSA.Rendering;
using RenderCore;
using RenderCore.Shaders;

namespace KsaMetal.Hooks.Optimizations;

// Skip Empty Cloud Space, skip_empty_cloud_space (port-settings.toml). The clouds' march takes 50 to 180 steps a ray
// through a cloud layer, and most of them, nearly all before the first cloud the ray can meet, land where the layer's
// coverage maps and shape alone rule cloud out; each still works out the coverage there.
//
// For each cloud layer the hook keeps a map of where it can have cloud (the port's PortEmptyCloudSpace.glsl describes
// it), built by the port's PortEmptyCloudSpace.comp in the layer's own descriptor sets, as the volumes' passes are: a
// grid of columns around the camera in the clouds' frame, each with the heights a cloud can reach there. It builds the
// map before the cloud volumes' update, again once the camera has moved RebuildDistance away from the grid's centre in
// that frame (the planet's turning shell, where the coverage maps don't move); the detail tile's part of it once. It
// registers the map in the bindless textures and writes its handle + 1 into every frame's copy of the layer's per-frame
// data (padding1, which the game zeroes and never writes), where the port's shader edits (empty-cloud-space.edits) read
// it: 0 until the first map is built. Not for a layer 3 km deep or less (Earth's high one), which the march crosses in
// a few steps and doesn't ask. The map, its handle and its pipelines go with the layer's own (its Dispose and
// DestroyPipelines, where the game frees its own), and sooner once no volume update has asked for the map in a while
// (the camera has left for another world's clouds, or above them), which a postfix on the game's frame (RenderGame,
// RenderEditor) looks at once a frame: about 25 MB a layer, held for the world in view only, and the 9 MB the layers'
// builds share while any map is held. Each SIMD group of the march's rays asks the map once, for the stretches of
// distance its rays cross, and takes the steps in a stretch the map rules cloud out of without their density. The same
// samples, the same image.
[Hook(Phase.AfterCallees, Switch = nameof(Settings.SkipEmptyCloudSpace))]
internal static class EmptyCloudSpaceSkip
{
    private const int N = 1024;
    private const double RebuildDistance = 5_000.0;  // metres
    private const float ThinLayer = 3_000.0f;  // metres: as the march's edit
    private const ulong IdleFrames = 600;  // a map no volume update asked for in this many frames is freed

    private sealed class LayerMap
    {
        public RenderImage Map = null!, Detail = null!, DetailMix = null!;
        public ComputePipelineWrapper? Pipeline;
        // Pipelines replaced while the layer's own were kept (its data changed): freed where the game frees its own
        public readonly List<ComputePipelineWrapper> Retired = new();
        public int Handle = -1;
        public bool DetailBuilt, Built, Stale;
        public double3 BuiltAt;
        public ulong Used;  // the frame a volume update last asked for it
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Push
    {
        public int Mode, Level;
    }

    private static readonly ConditionalWeakTable<CloudLayerRenderData, LayerMap> _maps = new();
    // Maps taken from their layers, freed once no frame in flight can read them: each with the frame it was taken
    private static readonly List<(LayerMap Map, ulong At)> _idle = new();
    private static ulong _swept;
    private static int _framesInFlight = 3;
    private static RenderImage? _raw, _table;
    private static string _shader = "";
    private static VkShaderModule? _module;
    private static ShaderReference? _reference;
    private static MethodInfo _setShader = null!;
    private static FieldInfo _layout = null!, _frameCount = null!, _pointClamp = null!, _linearClamp = null!;
    private static AccessTools.StructFieldRef<DynamicLayerData, float> _handleField = null!;
    private static bool _failed;

    public static string Apply(Harmony harmony)
    {
        string shaders = Path.Combine(Hooks.Resources, "Content", "Core", "Shaders");
        _shader = Path.Combine(shaders, "Clouds", "PortEmptyCloudSpace.comp");
        var march = Path.Combine(shaders, "Clouds", "RaymarchCloud.comp");
        if (!File.Exists(_shader) || !File.Exists(march) || !File.ReadAllText(march).Contains("PortEcsGroupMask("))
            throw new Skip("the port's empty cloud space shader edit isn't there");
        _setShader = Find.Setter(typeof(ShaderReference), nameof(ShaderReference.Shader));
        _layout = Find.Field(typeof(CloudShadowVolume), "_cloudLayerDataDescriptorSetLayout");
        _frameCount = Find.Field(typeof(CloudShadowVolume), "_frameCount");
        _pointClamp = Find.Field(typeof(CloudShadowVolume), "_pointClampSampler");
        _linearClamp = Find.Field(typeof(CloudShadowVolume), "_linearClampSampler");
        _handleField = AccessTools.StructFieldRefAccess<DynamicLayerData, float>(Find.Field(typeof(DynamicLayerData), "padding1", typeof(float)));
        harmony.Patch(Find.Method(typeof(CloudShadowVolume), nameof(CloudShadowVolume.UpdateVolumes)),
            prefix: new HarmonyMethod(typeof(EmptyCloudSpaceSkip), nameof(UpdateVolumesPrefix)));
        harmony.Patch(Find.Method(typeof(CloudLayerRenderData), nameof(CloudLayerRenderData.UpdateStaticData)),
            postfix: new HarmonyMethod(typeof(EmptyCloudSpaceSkip), nameof(StaticDataPostfix)));
        harmony.Patch(Find.Method(typeof(CloudLayerRenderData), nameof(CloudLayerRenderData.UpdateCommonFrameData)),
            postfix: new HarmonyMethod(typeof(EmptyCloudSpaceSkip), nameof(CommonFrameDataPostfix)));
        harmony.Patch(Find.Method(typeof(CloudLayerRenderData), nameof(CloudLayerRenderData.DestroyPipelines)),
            postfix: new HarmonyMethod(typeof(EmptyCloudSpaceSkip), nameof(DestroyPipelinesPostfix)));
        harmony.Patch(Find.Method(typeof(CloudLayerRenderData), nameof(CloudLayerRenderData.Dispose)),
            postfix: new HarmonyMethod(typeof(EmptyCloudSpaceSkip), nameof(DisposePostfix)));
        foreach (var render in new[] { "RenderGame", "RenderEditor" })
            harmony.Patch(Find.Method(typeof(Program), render),
                postfix: new HarmonyMethod(typeof(EmptyCloudSpaceSkip), nameof(FramePostfix)));
        return "the clouds' march skips where no cloud can be";
    }

    // The layer's per-frame data as the game writes it this frame: the map's handle + 1, once it is built
    private static void CommonFrameDataPostfix(CloudLayerRenderData __instance, int inShaderSlot, int frameIndex)
    {
        try
        {
            // The main view's map: another view's detail frame is centred on its own camera
            WriteHandle(__instance, inShaderSlot, frameIndex, !_failed && inShaderSlot == ViewportRegistry.MainViewport.ShaderSlot &&
                _maps.TryGetValue(__instance, out var map) && map.Built ? map.Handle + 1 : 0f);
        }
        catch (Exception e)
        {
            _failed = true;
            Hooks.Fail(nameof(EmptyCloudSpaceSkip), e);
        }
    }

    // After the frame's commands, every handle of the frame written: a map taken now is freed frames later
    private static void FramePostfix()
    {
        try
        {
            Sweep();
        }
        catch (Exception e)
        {
            _failed = true;
            Hooks.Fail(nameof(EmptyCloudSpaceSkip), e);
        }
    }

    private static void WriteHandle(CloudLayerRenderData layer, int slot, int frameIndex, float handle)
    {
        var data = layer.GetViewportData(slot);
        if (data?.DynamicLayerDataMemory == null)
            return;
        _handleField(ref data.DynamicLayerDataMemory.Offset(frameIndex * CloudRenderer.DynamicLayerDataStride).As<DynamicLayerData>()) = handle;
    }

    // The game frees the layer's pipelines (to make them again, or with the layer): ours too, made again when next asked
    private static void DestroyPipelinesPostfix(CloudLayerRenderData __instance)
    {
        if (!_maps.TryGetValue(__instance, out var map))
            return;
        FreePipelines(map);
        map.Stale = true;
    }

    // The game frees the layer: its map, its handle and its pipelines go with it
    private static void DisposePostfix(CloudLayerRenderData __instance)
    {
        if (!_maps.TryGetValue(__instance, out var map))
            return;
        _maps.Remove(__instance);
        Free(map);
    }

    // Once a frame: the maps no volume update asked for in IdleFrames (the camera is in another world's clouds, or
    // above them) are taken from their layers, whose march then gets no handle and marches every step; freed once the
    // frames in flight that could still read them are done, and with the last of them the images the builds share. A
    // layer asked for again gets a new map
    private static void Sweep()
    {
        ulong now = Program.FrameNumber;
        if (_raw == null || _swept == now)  // no map made since the last was freed
            return;
        _swept = now;
        List<CloudLayerRenderData>? idle = null;
        int held = 0;
        foreach (var (layer, map) in _maps)
            if (now - map.Used > IdleFrames)
                (idle ??= new()).Add(layer);
            else
                held++;
        if (idle != null)
            foreach (var layer in idle)
                if (_maps.TryGetValue(layer, out var map))
                {
                    _maps.Remove(layer);
                    _idle.Add((map, now));
                }
        for (int i = _idle.Count - 1; i >= 0; i--)
            if (now - _idle[i].At > (ulong)_framesInFlight + 2)
            {
                Free(_idle[i].Map);
                _idle.RemoveAt(i);
            }
        if (held == 0 && _idle.Count == 0)
        {
            _raw.Dispose();
            _table!.Dispose();
            _raw = _table = null;
        }
    }

    private static void Free(LayerMap map)
    {
        FreePipelines(map);
        map.Map.Dispose();
        map.Detail.Dispose();
        map.DetailMix.Dispose();
        Program.Instance.BindlessTextures.FreeTexture(map.Handle);
    }

    private static void FreePipelines(LayerMap map)
    {
        var device = Program.GetRenderer().Device;
        map.Pipeline?.Destroy(device);
        map.Pipeline = null;
        foreach (var old in map.Retired)
            old.Destroy(device);
        map.Retired.Clear();
    }

    // The layer's data changed (its shape table, its maps): its map is made again from the start, the pipeline too
    // (the maps' kinds are its specialization); the old pipeline may still be in flight: freed with the layer's own
    private static void StaticDataPostfix(CloudLayerRenderData __instance)
    {
        if (_maps.TryGetValue(__instance, out var map))
        {
            map.Built = map.DetailBuilt = false;
            if (map.Pipeline != null)
                map.Retired.Add(map.Pipeline);
            map.Pipeline = null;
            map.Stale = true;
        }
    }

    // Before the cloud volumes' update: each layer's map, built where it is missing or the camera moved away from its
    // centre (the main view only)
    private static void UpdateVolumesPrefix(CloudShadowVolume __instance, CommandBuffer inCommandBuffer, int frameIndex,
        CloudLayerRenderData[] layersRenderData, IViewport inViewport)
    {
        if (_failed)
            return;
        try
        {
            if (inViewport.ShaderSlot != ViewportRegistry.MainViewport.ShaderSlot)
                return;
            foreach (var layer in layersRenderData)
            {
                var data = layer.GetViewportData(inViewport.ShaderSlot);
                if (data == null || layer.TopRadius - layer.BottomRadius <= ThinLayer)
                    continue;
                var camera = double4.Transform(new double4(double3.Zero, 1.0), data.WorldToCloud).XYZ;
                var map = _maps.GetValue(layer, l => Create(__instance, l));
                map.Used = Program.FrameNumber;
                if (map.Stale || map.Pipeline == null)
                {
                    map.Pipeline = MakePipeline(__instance, layer, map);
                    map.Stale = false;
                }
                if (map.Built && (camera - map.BuiltAt).Length() < RebuildDistance)
                    continue;
                Build(inCommandBuffer, frameIndex, layer, inViewport.ShaderSlot, map);
                map.BuiltAt = camera;
                map.Built = true;
            }
        }
        catch (Exception e)
        {
            // A map the failed build left half made isn't read: the layers' data of this frame is written after the
            // volumes' update (UpdateCommonFrameData), with no handle from now on
            _failed = true;
            Hooks.Fail(nameof(EmptyCloudSpaceSkip), e);
        }
    }

    private static LayerMap Create(CloudShadowVolume volume, CloudLayerRenderData layer)
    {
        var renderer = Program.GetRenderer();
        _framesInFlight = (int)_frameCount.GetValue(volume)!;
        if (_reference == null)
        {
            _module = ShaderModuleUtils.FromFile(renderer.Device, _shader, out _,
                ShaderCompilerResolve.GetCompileOptionsWithIncludeCallback());
            _reference = new ShaderReference();
            _setShader.Invoke(_reference, [_module]);
        }
        if (_raw == null)
        {
            _raw = RenderImage.CreateColorStorage(renderer, "PortEmptyCloudSpace.Raw", new VkExtent2D(N, N), VkFormat.R32G32SFloat);
            _table = RenderImage.CreateColorStorage(renderer, "PortEmptyCloudSpace.Table", new VkExtent2D(128, 1024), VkFormat.R32G32SFloat);
        }
        var map = new LayerMap
        {
            Map = RenderImage.CreateColorStorage(renderer, "PortEmptyCloudSpace.Map", new VkExtent2D(N + N / 2, N + 2), VkFormat.R32G32SFloat),
            Detail = RenderImage.CreateColorStorage(renderer, "PortEmptyCloudSpace.Detail", new VkExtent2D(1536, 1024), VkFormat.R8G8B8A8UNorm),
            DetailMix = RenderImage.CreateColorStorage(renderer, "PortEmptyCloudSpace.DetailMix", new VkExtent2D(1536, 1024), VkFormat.R8G8B8A8UNorm),
        };
        map.Handle = Program.Instance.BindlessTextures.AddTexture(map.Map.ImageView);
        map.Pipeline = MakePipeline(volume, layer, map);
        return map;
    }

    private static ComputePipelineWrapper MakePipeline(CloudShadowVolume volume, CloudLayerRenderData layer, LayerMap map)
    {
        var renderer = Program.GetRenderer();
        InlineArray5<IRenderImage> storage = default;
        storage[0] = map.Map;
        storage[1] = _raw!;
        storage[2] = _table!;
        storage[3] = map.Detail;
        storage[4] = map.DetailMix;
        VkDescriptorSetLayout layout = (DescriptorSetLayoutEx)_layout.GetValue(volume)!;
        var push = new VkPushConstantRange { StageFlags = VkShaderStageFlags.ComputeBit, Offset = ByteSize.Zero, Size = ByteSize.Of<Push>() };
        return Specialized(layer, specialization => new ComputePipelineWrapper(storage, default, default, default, _reference!,
            new Span<VkDescriptorSetLayout>(ref layout), new Span<VkPushConstantRange>(ref push), (int)_frameCount.GetValue(volume)!,
            renderer, "PortEmptyCloudSpace", (VkSampler)_pointClamp.GetValue(volume)!, (VkSampler)_linearClamp.GetValue(volume)!,
            specializationInfo: specialization, bindTextures: true));
    }

    // The layer's specialization, as the game's cloud volume passes have it: which of its maps are cube maps or one
    // channel (the constants' ids in CloudData.glsl)
    private static unsafe ComputePipelineWrapper Specialized(CloudLayerRenderData layer, Func<VkSpecializationInfo, ComputePipelineWrapper> make)
    {
        int* ids = stackalloc int[] { 11, 13, 14, 16 };
        int* values = stackalloc int[]
        {
            layer.VolumetricTextureIsSingleChannel ? 1 : 0,
            layer.VolumetricTextureIsCubemap ? 1 : 0,
            layer.DetailTextureIsCubemap ? 1 : 0,
            layer.DetailSelectorTextureIsCubemap ? 1 : 0,
        };
        VkSpecializationMapEntry* entries = stackalloc VkSpecializationMapEntry[4];
        for (int i = 0; i < 4; i++)
            entries[i] = new VkSpecializationMapEntry { ConstantID = ids[i], Offset = i * ByteSize.Of<int>(), Size = ByteSize.Of<int>() };
        return make(new VkSpecializationInfo { MapEntryCount = 4, MapEntries = entries, DataSize = 4 * ByteSize.Of<int>(), Data = values });
    }

    private static void Build(CommandBuffer commands, int frameIndex, CloudLayerRenderData layer, int slot, LayerMap map)
    {
        VkDescriptorSet set = layer.GetLayerDataDescriptorSet(slot);
        ByteSize32 offset = frameIndex * CloudRenderer.DynamicLayerDataStride;
        void Pass(int mode, int level, int groupsX, int groupsY)
        {
            map.Pipeline!.BindPipeline(commands, slot, new Span<VkDescriptorSet>(ref set), new Span<ByteSize32>(ref offset),
                new Push { Mode = mode, Level = level });
            commands.Dispatch(Math.Max(groupsX, 1), Math.Max(groupsY, 1), 1);
            Span<VkMemoryBarrier2> memory = stackalloc VkMemoryBarrier2[1];
            var barrier = new BarrierBatch(memory, default, default);
            barrier.Add(new VkMemoryBarrier2
            {
                SrcStageMask = VkPipelineStageFlags2.ComputeShaderBit,
                SrcAccessMask = VkAccessFlags2.ShaderWriteBit,
                DstStageMask = VkPipelineStageFlags2.ComputeShaderBit,
                DstAccessMask = VkAccessFlags2.ShaderReadBit | VkAccessFlags2.ShaderWriteBit
            });
            barrier.SubmitAndFlush(commands);
        }
        Span<VkImageMemoryBarrier2> images = stackalloc VkImageMemoryBarrier2[5];
        var toStorage = new BarrierBatch(images);
        foreach (var image in new[] { map.Map, _raw!, _table!, map.Detail, map.DetailMix })
            toStorage.Add(image, ImageBarrierInfo.Presets.StorageReadWriteC);
        toStorage.SubmitAndFlush(commands);
        // The table, from this layer's shape table; the detail tile's heights once (the tile doesn't change)
        Pass(0, 0, 16, 16);
        Pass(1, 0, 16, 16);
        if (!map.DetailBuilt)
        {
            Pass(2, 2, 1024 / 8, 1024 / 8);
            for (int k = 3; k <= 12; k++)
                Pass(3, k, (1024 >> (k - 2)) / 8, (1024 >> (k - 2)) / 8);
            map.DetailBuilt = true;
        }
        Pass(4, 0, N / 8, N / 8);
        Pass(5, 0, N / 8, N / 8);
        for (int k = 1; k < 7; k++)
            Pass(6, k, (N >> k) / 8, (N >> k) / 8);
        Span<VkImageMemoryBarrier2> read = stackalloc VkImageMemoryBarrier2[1];
        var toRead = new BarrierBatch(read);
        toRead.Add(map.Map, ImageBarrierInfo.Presets.SampledReadC);
        toRead.SubmitAndFlush(commands);
    }
}
