using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.VulkanApi;
using Brutal.ShaderCApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using HarmonyLib;
using KSA;
using KSA.Atmosphere.Rendering;
using KSA.Rendering;
using RenderCore;
using RenderCore.Shaders;

namespace KsaMetal.Hooks.Features;

// Simpler Smoke Shading, simpler_smoke_shading (port-settings.toml). RaymarchVolumetricTrail.comp works out the shadow
// the smoke casts on itself at every gas sample of its march (DensityToLight: up to the trail data's
// selfShadowStepCount density samples towards the sun), about half the march's cost. The port's shader edit
// (smoke-shading.edits) adds six passes to the same shader that work it out once at the centres of a grid laid over the
// smoke each frame, with the game's DensityToLight, and a march that reads it there, chosen by the specialization
// constant 903 (0, the game's march, in the game's own pipelines). When VolumetricTrailRenderer.CreateFrameResources
// builds its march, this builds the six passes from the march's shader in the march's pipeline layout (the game's
// specialization values and 903 = 2..7), and the march (each of its two variants) with 903 = 1; before the march's
// dispatch it dispatches the passes with the march's descriptor sets and push constants, each after a barrier. The grid
// is one buffer, made once the passes first build and kept (a copy of 1.6 MB for each frame in flight and one more),
// which the shader reads through its address: a postfix on VolumetricTrailShadowCascades.Fit writes the frame's
// copy's into the frame's trail data (its spare padding1 and padding2) as the game writes the data to the GPU. Nothing
// is built when the game's self-shadow is off (SelfShadowStepCount 0, the specialization constant 6). A small change
// in the image: the self-shadow is the grid's, smooth where the game's march takes its first light step through the
// local noise. If a pass fails to build, the march stays the game's; if the march or the passes' recording fails
// (Hooks.Fail), the game's frame resources are built again before the next frame (PrepareTrailSegments), which gives
// back its march.
// The layout pass stamps the grid with the frame it was laid out in and each pass after it marks it in turn, and the
// march reads only a grid all its passes ran on in its own frame: where they did not run (the driver left a pass it
// could not translate out) it takes the shadows without the self-shadow. The copies rotate with each call of Fit,
// once a frame (PrepareAndRenderShadowCascades).
[Hook(Phase.Default, Switch = nameof(Settings.SimplerSmokeShading))]
internal static class SmokeShading
{
    // As the shader's PORT_SMOKE_* defines: the grid's header of 16 words, a word a column, then the cells' planes
    private const int Constant = 903, Passes = 6, Columns = 2048, Slices = 64, CellsAt = 16 + Columns;
    private const int GridWords = CellsAt + 3 * Columns * Slices;
    // The records' range pass: a group of 64 records, at most the game's segment buffer's
    private const int RangeGroups = VolumetricTrailRenderer.SEGMENT_FRAME_BLOCK_SIZE / 64;
    // Each pass's groups; the records' range pass (the second) is sized by the frame's records when dispatched
    private static readonly int[] Groups = [1, 0, 1, Columns * Slices / 64, Columns / 64, Columns * Slices / 64];

    private sealed class State
    {
        public VkPipelineLayout Layout;
        public readonly VkPipeline[] Pipelines = new VkPipeline[Passes];
        public bool Ready;
    }

    private static readonly ConditionalWeakTable<VolumetricTrailRenderer, State> States = new();
    private static readonly VkMemoryBarrier[] Barrier =
    [
        new VkMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
        }
    ];
    private static AccessTools.FieldRef<VolumetricTrailRenderer, ComputePipelineWrapper?> _march = null!;
    private static AccessTools.FieldRef<VolumetricTrailRenderer, int> _segmentCount = null!;
    private static Action<VolumetricTrailRenderer> _rebuild = null!;
    private static AccessTools.StructFieldRef<VolumetricTrailData, int> _addressLo = null!, _addressHi = null!;
    private static ShaderReference? _shader;
    private static BufferEx? _grid;
    private static ulong _address;
    private static int _copies, _frame;
    [ThreadStatic] private static VolumetricTrailRenderer? _creating;
    [ThreadStatic] private static bool _buildingPasses;
    [ThreadStatic] private static VkSpecializationInfo _given;
    private static bool _failed, _handBack;

    public static string Apply(Harmony harmony)
    {
        var shader = System.IO.Path.Combine(Hooks.Resources, "Content", "Core", "Shaders", "VolumetricTrail",
            "RaymarchVolumetricTrail.comp");
        // One mark of each edit: the grid, its lookup in the march, the passes' entry
        string text = System.IO.File.Exists(shader) ? System.IO.File.ReadAllText(shader) : "";
        foreach (var mark in new[] { "void PortSmokeShadingPass()", "PortSmokeLightAt(currentPosition)", "PORT_SMOKE_SHADING >= 2" })
            if (!text.Contains(mark))
                throw new Skip("the port's smoke shading shader edits aren't all there");
        _march = AccessTools.FieldRefAccess<VolumetricTrailRenderer, ComputePipelineWrapper?>(
            Find.Field(typeof(VolumetricTrailRenderer), "_raymarchingWrapper"));
        _segmentCount = AccessTools.FieldRefAccess<VolumetricTrailRenderer, int>(
            Find.Field(typeof(VolumetricTrailRenderer), "_preparedSegmentCount", typeof(int)));
        _rebuild = AccessTools.MethodDelegate<Action<VolumetricTrailRenderer>>(
            AccessTools.Method(typeof(VolumetricTrailRenderer), "RebuildFrameResources", Type.EmptyTypes) ??
            throw new Skip("VolumetricTrailRenderer.RebuildFrameResources() not found"));
        _addressLo = AccessTools.StructFieldRefAccess<VolumetricTrailData, int>(
            Find.Field(typeof(VolumetricTrailData), "padding1", typeof(int)));
        _addressHi = AccessTools.StructFieldRefAccess<VolumetricTrailData, int>(
            Find.Field(typeof(VolumetricTrailData), "padding2", typeof(int)));
        harmony.Patch(Find.Method(typeof(VolumetricTrailRenderer), "CreateFrameResources"),
            prefix: new HarmonyMethod(typeof(SmokeShading), nameof(Creating)),
            finalizer: new HarmonyMethod(typeof(SmokeShading), nameof(Created)));
        harmony.Patch(Find.Method(typeof(ComputePipelineWrapper), nameof(ComputePipelineWrapper.BuildPipeline)),
            prefix: new HarmonyMethod(typeof(SmokeShading), nameof(Building)),
            finalizer: new HarmonyMethod(typeof(SmokeShading), nameof(Built)));
        harmony.Patch(Find.Method(typeof(VolumetricTrailRenderer), "DestroyPipelinesAndTargets"),
            prefix: new HarmonyMethod(typeof(SmokeShading), nameof(Destroying)));
        harmony.Patch(Find.Method(typeof(VolumetricTrailRenderer), nameof(VolumetricTrailRenderer.PrepareTrailSegments)),
            prefix: new HarmonyMethod(typeof(SmokeShading), nameof(Preparing)));
        harmony.Patch(Find.Method(typeof(VolumetricTrailRenderer), "PerformRaymarching"),
            prefix: new HarmonyMethod(typeof(SmokeShading), nameof(Raymarching)));
        harmony.Patch(Find.Method(typeof(VolumetricTrailShadowCascades), nameof(VolumetricTrailShadowCascades.Fit)),
            postfix: new HarmonyMethod(typeof(SmokeShading), nameof(Fitted)));
        return "on";
    }

    private static void Creating(VolumetricTrailRenderer __instance) => _creating = __instance;

    private static Exception? Created(Exception? __exception)
    {
        _creating = null;
        return __exception;
    }

    // The march's pipeline while CreateFrameResources builds it: the passes first, in its layout, then the march itself
    // with 903 = 1. The specialization values are copied into memory the finalizer frees
    private static unsafe void Building(VkPipelineLayout pipelineLayout, ShaderReference shaderReference, Renderer renderer,
        ref VkSpecializationInfo? specializationInfo, CompileOptions? compileOptions, out IntPtr __state)
    {
        __state = IntPtr.Zero;
        var trails = _creating;
        if (trails == null || _buildingPasses || _failed || specializationInfo is not { } given)
            return;
        try
        {
            _shader ??= ModLibrary.Get<ShaderReference>("RaymarchVolumetricTrailCompute");
            if (!ReferenceEquals(shaderReference, _shader) || ValueOf(given, 6) != 1 || ValueOf(given, Constant) != null)
                return;
            var state = States.GetValue(trails, _ => new State());
            if (!state.Ready)
                BuildPasses(state, pipelineLayout, shaderReference, renderer, given, compileOptions);
            __state = Specialized(given, 1, out var march);
            _given = given;
            specializationInfo = march;
        }
        catch (Exception e)
        {
            // With the passes built, a march may already be ours; else both are the game's
            _failed = true;
            _handBack = States.TryGetValue(trails, out var built) && built.Ready;
            Hooks.Fail(nameof(SmokeShading), e);
        }
    }

    // The march with 903 = 1 that failed to build is built again with the game's own values, and the game's march handed
    // back whole (its other variant may be ours)
    private static Exception? Built(VkPipelineLayout pipelineLayout, ShaderReference shaderReference, Renderer renderer,
        CompileOptions? compileOptions, IntPtr __state, ref VkPipeline __result, Exception? __exception)
    {
        if (__state == IntPtr.Zero)
            return __exception;
        Marshal.FreeHGlobal(__state);
        if (__exception == null && !__result.IsNull())
            return null;
        _failed = true;
        _handBack = true;
        Hooks.Fail(nameof(SmokeShading), __exception ?? new Exception("the smoke shading march didn't build"));
        try
        {
            __result = ComputePipelineWrapper.BuildPipeline(pipelineLayout, shaderReference, renderer, _given, compileOptions);
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    // After a failure, the game's own march: its frame resources built again before the frame is recorded, as its own
    // trail settings do (the build then leaves the march as the game's)
    private static void Preparing(VolumetricTrailRenderer __instance)
    {
        if (!_handBack)
            return;
        _handBack = false;
        _rebuild(__instance);
        Hooks.Log("SmokeShading: the game's own smoke march is back");
    }

    // The six passes in the march's layout, from its shader and specialization values; none if one fails to build
    // (it throws)
    private static void BuildPasses(State state, VkPipelineLayout layout, ShaderReference shader, Renderer renderer,
        VkSpecializationInfo given, CompileOptions? compileOptions)
    {
        _buildingPasses = true;
        try
        {
            for (int p = 0; p < Passes; p++)
            {
                IntPtr memory = Specialized(given, p + 2, out var pass);
                try
                {
                    state.Pipelines[p] = ComputePipelineWrapper.BuildPipeline(layout, shader, renderer, pass, compileOptions);
                }
                finally
                {
                    Marshal.FreeHGlobal(memory);
                }
                if (state.Pipelines[p].IsNull())
                    throw new Exception($"the smoke shading pass {p + 2} didn't build");
            }
        }
        catch
        {
            DestroyPasses(state, renderer.Device);
            throw;
        }
        finally
        {
            _buildingPasses = false;
        }
        // The grid once the passes are there: none after a failed build
        if (_grid == null)
        {
            var grid = renderer.Device.CreateBuffer(new BufferEx.CreateInfo
            {
                Name = "SmokeShadingGrid",
                BufferUsage = VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.ShaderDeviceAddressBit,
                BufferSize = ByteSize.Of<int>((ElementCount)(GridWords * (renderer.MaxFramesInFlight + 1))),
                AllocRequiredProperties = VkMemoryPropertyFlags.DeviceLocalBit,
                AllocFlags = VkMemoryAllocateFlags.DeviceAddressBit
            });
            _address = grid.GetDeviceAddress().Value;
            _copies = renderer.MaxFramesInFlight + 1;
            _grid = grid;
        }
        state.Layout = layout;
        state.Ready = true;
    }

    // A specialization constant's value (all the march's are 4 bytes), null when not given
    private static unsafe int? ValueOf(VkSpecializationInfo info, int id)
    {
        for (int i = 0; i < info.MapEntryCount; i++)
            if (info.MapEntries[i].ConstantID == id)
                return *(int*)((byte*)info.Data + info.MapEntries[i].Offset.Value);
        return null;
    }

    // The given values and 903 = shading, in one block of unmanaged memory (the entries, then the data)
    private static unsafe IntPtr Specialized(VkSpecializationInfo given, int shading, out VkSpecializationInfo info)
    {
        int count = given.MapEntryCount, size = (int)given.DataSize.Value;
        int entries = (count + 1) * sizeof(VkSpecializationMapEntry);
        IntPtr memory = Marshal.AllocHGlobal(entries + size + sizeof(int));
        var map = (VkSpecializationMapEntry*)memory;
        byte* data = (byte*)memory + entries;
        for (int i = 0; i < count; i++)
            map[i] = given.MapEntries[i];
        Buffer.MemoryCopy(given.Data, data, size, size);
        map[count] = new VkSpecializationMapEntry
        {
            ConstantID = Constant,
            Offset = (ByteSize32)(uint)size,
            Size = (ByteSize64)sizeof(int)
        };
        *(int*)(data + size) = shading;
        info = new VkSpecializationInfo
        {
            MapEntryCount = count + 1,
            MapEntries = map,
            DataSize = (ByteSize64)(ulong)(size + sizeof(int)),
            Data = data
        };
        return memory;
    }

    private static void Destroying(VolumetricTrailRenderer __instance)
    {
        if (States.TryGetValue(__instance, out var state))
            DestroyPasses(state, Program.GetRenderer().Device);
    }

    private static void DestroyPasses(State state, DeviceEx device)
    {
        for (int p = 0; p < Passes; p++)
        {
            if (!state.Pipelines[p].IsNull())
                device.DestroyPipeline(state.Pipelines[p], null);
            state.Pipelines[p] = default;
        }
        state.Ready = false;
    }

    // The passes before the march, bound as the game binds the march (its explosions variant, whose layout they share)
    private static void Raymarching(VolumetricTrailRenderer __instance, CommandBuffer commandBuffer, int viewportIndex,
        VolumetricTrailPushConstants pushConstants, ByteSize paramsDynamicOffset, VkDescriptorSet atmosphereLutsSet,
        VkDescriptorSet atmosphereDataSet, ByteSize atmosphereDataOffset,
        CloudRenderer.VolumetricTrailUpscalingContext upscalingContext)
    {
        if (_failed || !States.TryGetValue(__instance, out var state) || !state.Ready || _march(__instance) is not { } march ||
            !march.PipelineLayout.Equals(state.Layout) || _segmentCount(__instance) <= 0)
            return;
        try
        {
            Span<VkDescriptorSet> sets = [atmosphereLutsSet, upscalingContext.UpscalingDataDescriptorSet,
                upscalingContext.ShadowVolumeDescriptorSet, atmosphereDataSet];
            Span<ByteSize32> offsets = [paramsDynamicOffset, upscalingContext.UpscalingDataDynamicOffset,
                upscalingContext.ShadowVolumeDynamicOffset, atmosphereDataOffset];
            march.BindPipeline(commandBuffer, viewportIndex, sets, offsets, pushConstants);
            commandBuffer.PipelineBarrier(VkPipelineStageFlags.ComputeShaderBit, VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None, Barrier, default, default);
            for (int p = 0; p < Passes; p++)
            {
                int groups = p == 1 ? Math.Clamp((_segmentCount(__instance) + 63) / 64, 1, RangeGroups) : Groups[p];
                commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, state.Pipelines[p]);
                commandBuffer.Dispatch(groups, 1, 1);
                commandBuffer.PipelineBarrier(VkPipelineStageFlags.ComputeShaderBit, VkPipelineStageFlags.ComputeShaderBit,
                    VkDependencyFlags.None, Barrier, default, default);
            }
        }
        catch (Exception e)
        {
            _failed = true;
            _handBack = true;
            Hooks.Fail(nameof(SmokeShading), e);
        }
    }

    // The address of the frame's copy of the grid in its trail data (0 until the grid is made: the shader then reads
    // nothing). A copy a frame in flight and one more: a frame's passes start before the frame before has finished its
    // march, and would rewrite the grid it reads
    private static void Fitted(ref VolumetricTrailData trailData)
    {
        if (_copies != 0)
            _frame = (_frame + 1) % _copies;
        ulong address = _copies == 0 ? 0 : _address + (ulong)_frame * GridWords * sizeof(int);
        _addressLo(ref trailData) = (int)(uint)address;
        _addressHi(ref trailData) = (int)(uint)(address >> 32);
    }
}
