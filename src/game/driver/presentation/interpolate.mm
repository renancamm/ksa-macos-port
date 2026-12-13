// MetalFX's frame interpolation at present (KSA_MTL_FRAME_INTERPOLATION), for the frames the Frame Rate section chooses
// (framerate.mm: at 60 FPS, while the frames and the interpolation fit the target): a frame between the last presented
// one and this one, from the two scenes without the UI, which the game marks inside its final pass (vkCmdMarkUiKSA),
// and the depth, motion and reactive mask of this frame's upscale, which upscale.mm hands over
// (kmtlInterpolateTakeFrame). MetalFX interpolates at KSA_MTL_FRAME_INTERPOLATION_SCALE of the drawable's size (no
// smaller than the motion; its cost mostly follows its pixels), from the scenes made that size, and from the depth and
// motion at the upscale's input size: at a dynamic resolution's lower level its content stretched to that size (on
// macOS 26 the interpolator takes no smaller content), the depth as a float texture a kernel can write. Two passes then
// make the frame shown: one marks, per motion pixel, what the motion leaves unexplained; the other takes MetalFX's
// frame scaled to the drawable, this frame as shown where it isn't its scene (the UI, sharp at any scale), and this
// frame where either frame's reactive mask marks smoke and flames, or where enough of the motion pixels around are
// unexplained. MetalFX has a single motion a pixel and no reactive mask: where smoke crosses moving ground its frame
// tears the smoke apart, and where something moves that the motion vectors don't follow (the launch tower's arms) it
// mangles it; at the game's rate both are shown as drawn.
#import <MetalFX/MetalFX.h>
#include "kmtl.h"

// How strongly the reactive mask holds a pixel to this frame: a mask of 1 / kHoldGain and up holds it all the way
static const float kHoldGain = 4.f;
// How far this frame's colour may be outside the last frame's around where the motion puts it (relative to its
// brightness + 0.1) before a motion pixel counts as unexplained, and how fast that grows past it; the share of the 3x3
// motion pixels around that must be unexplained before a pixel is held (a lone one is foliage sparkling), and how fast
// the hold grows past it
static const float kMissFrom = 0.06f, kMissGain = 10.f, kClusterFrom = 0.15f, kClusterGain = 2.f;

static const char* kFinishSource = R"(
#include <metal_stdlib>
using namespace metal;
struct Params { float2 outSize; float2 maskSize; float holdGain, missFrom, missGain, clusterFrom, clusterGain, pad; };
static float luma(float3 c) { return max(dot(c, float3(0.2126, 0.7152, 0.0722)), 0.0); }
// The scene before the UI at the interpolator's size, filtered (at half a side, each pixel the mean of the four it covers)
kernel void shrink(texture2d<half, access::sample> scene [[texture(0)]], texture2d<half, access::write> small [[texture(1)]],
                   uint2 gid [[thread_position_in_grid]]) {
    if (gid.x >= small.get_width() || gid.y >= small.get_height()) return;
    constexpr sampler s(filter::linear, address::clamp_to_edge);
    small.write(scene.sample(s, (float2(gid) + 0.5) / float2(small.get_width(), small.get_height())), gid);
}
// The interpolator's depth and motion: this frame's content, stretched to the input size, the motion in its pixels
struct InputParams { float2 content; float2 input; };
kernel void inputs(depth2d<float, access::read> depth [[texture(0)]], texture2d<half, access::read> motion [[texture(1)]],
                   texture2d<float, access::write> outDepth [[texture(2)]], texture2d<half, access::write> outMotion [[texture(3)]],
                   constant InputParams& p [[buffer(0)]], uint2 gid [[thread_position_in_grid]]) {
    if (gid.x >= uint(p.input.x) || gid.y >= uint(p.input.y)) return;
    uint2 c = uint2(min((float2(gid) + 0.5) * p.content / p.input, p.content - 1));
    outDepth.write(float4(depth.read(c)), gid);
    outMotion.write(half4(half2(float2(motion.read(c).xy) * p.input / p.content), 0, 0), gid);
}
// Per motion pixel, how far the motion leaves what changed unexplained: this frame's colour (from the interpolator's
// inputs) outside the last frame's 3x3 of motion pixels around where the motion says the pixel was (a range, so that
// an edge a fraction of a pixel off still fits)
kernel void unexplained(texture2d<half, access::read> motion [[texture(0)]], texture2d<half, access::sample> lastColor [[texture(1)]],
                        texture2d<half, access::sample> color [[texture(2)]], texture2d<half, access::write> miss [[texture(3)]],
                        constant Params& p [[buffer(0)]], uint2 gid [[thread_position_in_grid]]) {
    if (gid.x >= uint(p.maskSize.x) || gid.y >= uint(p.maskSize.y)) return;
    constexpr sampler s(filter::linear, address::clamp_to_edge);
    float2 uv = (float2(gid) + 0.5) / p.maskSize;
    float2 was = uv + float2(motion.read(gid).xy) / p.maskSize;
    float3 lo = INFINITY, hi = -INFINITY;
    for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++) {
            float3 c = float3(lastColor.sample(s, was + float2(x, y) / p.maskSize).rgb);
            lo = min(lo, c);
            hi = max(hi, c);
        }
    float3 c = float3(color.sample(s, uv).rgb);
    float m = length(max(lo - c, 0.0) + max(c - hi, 0.0)) / (luma(c) + 0.1);
    miss.write(half4(saturate((m - p.missFrom) * p.missGain)), gid);
}
// The frame shown between: MetalFX's, scaled to the drawable; this frame as shown where that isn't its scene (the UI);
// this frame where either frame's reactive mask, within a mask pixel around, marks what changed in the effects, and
// where enough of the motion pixels around are unexplained
kernel void finish(texture2d<half, access::sample> between [[texture(0)]], texture2d<half, access::read> shown [[texture(1)]],
                   texture2d<half, access::read> scene [[texture(2)]], texture2d<half, access::read> mask [[texture(3)]],
                   texture2d<half, access::read> lastMask [[texture(4)]], texture2d<half, access::write> out [[texture(5)]],
                   texture2d<half, access::read> miss [[texture(6)]],
                   constant Params& p [[buffer(0)]], uint2 gid [[thread_position_in_grid]]) {
    if (gid.x >= uint(p.outSize.x) || gid.y >= uint(p.outSize.y)) return;
    half4 now = shown.read(gid);
    if (any(now != scene.read(gid))) {
        out.write(now, gid);
        return;
    }
    float2 uv = (float2(gid) + 0.5) / p.outSize;
    int2 at = int2(uv * p.maskSize), last = int2(p.maskSize) - 1;
    float r = 0, unexplained = 0;
    for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++) {
            uint2 q = uint2(clamp(at + int2(x, y), int2(0), last));
            r = max(r, float(max(mask.read(q).r, lastMask.read(q).r)));
            unexplained += float(miss.read(q).r) / 9.0;
        }
    constexpr sampler s(filter::linear, address::clamp_to_edge);
    float w = max(saturate(r * p.holdGain), saturate((unexplained - p.clusterFrom) * p.clusterGain));
    out.write(mix(between.sample(s, uv), now, half(w)), gid);
}
)";

// The finish kernel's parameters, as kFinishSource's Params
struct FinishParams {
    float outSize[2], maskSize[2];
    float holdGain, missFrom, missGain, clusterFrom, clusterGain, pad;
};
static_assert(sizeof(FinishParams) == 40, "FinishParams must match kFinishSource's Params");
// The inputs kernel's parameters, as kFinishSource's InputParams
struct InputParams {
    float content[2], input[2];
};

namespace {
struct FrameInterpolationState {
    std::mutex m;
    id<MTLFXFrameInterpolator> interpolator = nil;
    id<MTLComputePipelineState> inputs = nil, shrink = nil, unexplained = nil, finish = nil;
    bool kernelsFailed = false;
    id<MTLTexture> between = nil;       // MetalFX's frame, at its size
    id<MTLTexture> interpolated = nil;  // the frame shown, at the drawable's size
    // The last temporal upscale's inputs (kmtlInterpolateTakeFrame): its depth, motion and reactive mask, the size of
    // their content and the scaler's input size, and the frame's jitter and camera; the last frame's mask, kept here,
    // and its content's size
    id<MTLTexture> frameDepth = nil, motionTex = nil, reactiveTex = nil, lastReactive = nil;
    uint32_t contentW = 0, contentH = 0, lastContentW = 0, lastContentH = 0;
    id<MTLTexture> fiDepth = nil, fiMotion = nil;  // the interpolator's depth and motion, at the input size
    id<MTLTexture> unexplainedTex = nil;  // per motion pixel, how much of what changed the motion leaves unexplained
    bool lastReactiveValid = false;
    uint32_t inW = 0, inH = 0;
    float frameJitter[2] = {0, 0}, fovY = 1, nearPlane = 0.1f, farPlane = 1e11f, deltaTime = 0.016f;
    bool frameReset = true;
    uint64_t frameSerial = 0, presentedSerial = 0;
    // The interpolator's colour inputs at its size, this frame's in colors[cur] and the last one's in the other; the
    // scene without the UI at the drawable's size (vkCmdMarkUiKSA), at the full scale colors[cur] itself
    id<MTLTexture> colors[2] = {nil, nil};
    id<MTLTexture> scene = nil;
    uint32_t cur = 0;
    uint64_t sceneSerial = 0;
    // The frame whose scene colors[cur ^ 1] holds (0: none, or MetalFX's history lost): the frame before this one's
    // makes a frame in between. The textures are chosen when the game records its frame, so this needs the game to
    // record a frame, present it, then record the next (as it does)
    uint64_t prevSerial = 0;
    // The barriers around the interpolator in its command buffer, and its KSA_MTL_FX_SHOTS count
    id<MTLEvent> presentEvent = nil;
    uint64_t presentEventValue = 0, fxShotCount = 0;
    // The input and output MetalFX made no interpolator for (0: none)
    uint64_t interpolatorFailed[2] = {0, 0};
    MTLPixelFormat interpolatorFailedFormat = MTLPixelFormatInvalid;
};
FrameInterpolationState& g_fi = *new FrameInterpolationState;  // never destroyed, as upscale.mm's g_up
}  // namespace

// KSA_MTL_FRAME_INTERPOLATION_SCALE: the interpolator's share of each side of the drawable
static double interpolationScale() {
    return std::min(1.0, std::max(0.5, kmtlConfig().frameInterpolationScale));
}

// The upscale's handover (g_up.m held): this temporal frame's depth, motion and reactive mask, their content's size
// (below the input size at a dynamic resolution's lower level), the scaler's input size, its jitter and camera
void kmtlInterpolateTakeFrame(id<MTLTexture> depth, id<MTLTexture> motion, id<MTLTexture> reactive, uint32_t cw,
                              uint32_t ch, uint32_t inW, uint32_t inH, const VkUpscaleInfoKSA* info) {
    std::lock_guard<std::mutex> lock(g_fi.m);
    g_fi.frameDepth = depth;
    g_fi.motionTex = motion;
    g_fi.reactiveTex = reactive;
    g_fi.contentW = cw;
    g_fi.contentH = ch;
    g_fi.inW = inW;
    g_fi.inH = inH;
    g_fi.frameJitter[0] = info->jitterX; g_fi.frameJitter[1] = info->jitterY;
    g_fi.fovY = info->fovY; g_fi.nearPlane = info->nearPlane; g_fi.farPlane = info->farPlane; g_fi.deltaTime = info->deltaTime;
    g_fi.frameReset = (info->flags & kUpscaleReset) != 0;
    g_fi.frameSerial++;
}

// The scene's textures for a drawable of this size and format (g_fi.m held): the interpolator's two at its size, and
// below the full scale one at the drawable's
static void sceneTextures(id<MTLDevice> d, NSUInteger width, NSUInteger height, MTLPixelFormat format) {
    // No smaller than the motion: MetalFX interpolates up to its output, not down (a render scale over 100 %)
    double scale = interpolationScale();
    NSUInteger w = std::max<NSUInteger>((NSUInteger)std::lround(width * scale), std::min<NSUInteger>(width, g_fi.inW));
    NSUInteger h = std::max<NSUInteger>((NSUInteger)std::lround(height * scale), std::min<NSUInteger>(height, g_fi.inH));
    w = std::max<NSUInteger>(1, w);
    h = std::max<NSUInteger>(1, h);
    bool full = w == width && h == height;
    if (kmtlTextureIs(g_fi.colors[0], w, h, format) && kmtlTextureIs(g_fi.scene, width, height, format)) return;
    MTLTextureUsage usage = MTLTextureUsageShaderRead | MTLTextureUsageShaderWrite | MTLTextureUsageRenderTarget;
    for (auto& c : g_fi.colors) c = kmtlPrivateTexture(d, format, w, h, usage);
    g_fi.cur = 0;
    g_fi.scene = full ? g_fi.colors[0] : kmtlPrivateTexture(d, format, width, height, MTLTextureUsageShaderRead);
    g_fi.sceneSerial = 0;
    g_fi.prevSerial = 0;
}

// For frame interpolation: the game calls it inside its final pass, between the composited scene and the UI. When the
// Frame Rate section chose to interpolate this frame, the pass is suspended (its attachments stored), the colour
// attachment copied, and the pass resumed.
VKFN(void) vkCmdMarkUiKSA(VkCommandBuffer commandBuffer) {
    KTRACE_FIRST();
    auto* cb = (KCommandBuffer*)commandBuffer;
    if (!kmtlConfig().frameInterpolation || !kmtlInterpolating(VK_NULL_HANDLE)) return;
    if (!cb->pass.active || !cb->pass.desc) return;
    id<MTLTexture> src = cb->pass.desc.colorAttachments[0].texture;
    if (!src || src.sampleCount > 1 || src.storageMode == MTLStorageModeMemoryless) return;
    std::lock_guard<std::mutex> lock(g_fi.m);
    sceneTextures(cb->device->mtl, src.width, src.height, src.pixelFormat);
    cb->suspendRender();
    id<MTLBlitCommandEncoder> b = [cb->mtl blitCommandEncoder];
    b.label = @"scene before the UI";
    kmtlBarrierAfterAll(b);
    [b copyFromTexture:src toTexture:g_fi.scene];
    [b endEncoding];
    cb->orderAfterAll();
    cb->resumeRender();
    g_fi.sceneSerial = g_fi.frameSerial;
}

// The interpolator, its frame and the frame shown, for this drawable (g_fi.m held): false when MetalFX made none
static bool prepare(id<MTLDevice> d, id<MTLTexture> color) {
    if (!g_fi.shrink && !g_fi.kernelsFailed) {
        std::string err;
        auto kernels = kmtlComputePipelines(d, kFinishSource, {"inputs", "shrink", "unexplained", "finish"}, &err);
        g_fi.inputs = kernels[0];
        g_fi.shrink = kernels[1];
        g_fi.unexplained = kernels[2];
        g_fi.finish = kernels[3];
        if (!g_fi.inputs || !g_fi.shrink || !g_fi.unexplained || !g_fi.finish) {
            KERR("frame interpolation: kernels: %s", err.c_str());
            g_fi.kernelsFailed = true;
        }
    }
    if (g_fi.kernelsFailed) return false;
    id<MTLTexture> input = g_fi.colors[g_fi.cur];
    if (g_fi.interpolator && g_fi.interpolator.outputWidth == input.width && g_fi.interpolator.outputHeight == input.height &&
        g_fi.interpolator.inputWidth == g_fi.inW && g_fi.interpolator.inputHeight == g_fi.inH &&
        g_fi.interpolator.colorTextureFormat == color.pixelFormat &&
        kmtlTextureIs(g_fi.interpolated, color.width, color.height, color.pixelFormat))
        return true;
    uint64_t sizes[2] = {(uint64_t)g_fi.inW << 32 | g_fi.inH, (uint64_t)input.width << 32 | input.height};
    if (g_fi.interpolatorFailed[0] == sizes[0] && g_fi.interpolatorFailed[1] == sizes[1] &&
        g_fi.interpolatorFailedFormat == color.pixelFormat)
        return false;
    MTLFXFrameInterpolatorDescriptor* fd = [MTLFXFrameInterpolatorDescriptor new];
    fd.colorTextureFormat = color.pixelFormat;
    fd.outputTextureFormat = color.pixelFormat;
    fd.depthTextureFormat = MTLPixelFormatR32Float;
    fd.motionTextureFormat = MTLPixelFormatRG16Float;
    fd.inputWidth = g_fi.inW; fd.inputHeight = g_fi.inH;
    fd.outputWidth = input.width; fd.outputHeight = input.height;
    g_fi.interpolator = [fd newFrameInterpolatorWithDevice:d];
    if (!g_fi.interpolator) {
        KERR("frame interpolation: interpolator %ux%u -> %lux%lu not created", g_fi.inW, g_fi.inH, (unsigned long)input.width,
             (unsigned long)input.height);
        g_fi.interpolatorFailed[0] = sizes[0];
        g_fi.interpolatorFailed[1] = sizes[1];
        g_fi.interpolatorFailedFormat = color.pixelFormat;
        return false;
    }
    MTLTextureUsage usage = MTLTextureUsageShaderRead | MTLTextureUsageShaderWrite | MTLTextureUsageRenderTarget;
    g_fi.between = kmtlPrivateTexture(d, color.pixelFormat, input.width, input.height, usage);
    g_fi.fiDepth = kmtlPrivateTexture(d, MTLPixelFormatR32Float, g_fi.inW, g_fi.inH,
                                      g_fi.interpolator.depthTextureUsage | MTLTextureUsageShaderWrite);
    g_fi.fiMotion = kmtlPrivateTexture(d, MTLPixelFormatRG16Float, g_fi.inW, g_fi.inH,
                                       g_fi.interpolator.motionTextureUsage | MTLTextureUsageShaderWrite);
    g_fi.interpolated = kmtlPrivateTexture(d, color.pixelFormat, color.width, color.height, usage);
    KLOG(0, "frame interpolation: %ux%u motion -> %lux%lu, shown at %lux%lu", g_fi.inW, g_fi.inH, (unsigned long)input.width,
         (unsigned long)input.height, (unsigned long)color.width, (unsigned long)color.height);
    g_fi.prevSerial = 0;
    return true;
}

// One compute pass over a texture's pixels
static id<MTLComputeCommandEncoder> computePass(id<MTLCommandBuffer> cb, id<MTLComputePipelineState> pipeline, NSString* label) {
    id<MTLComputeCommandEncoder> e = [cb computeCommandEncoder];
    e.label = label;
    [e setComputePipelineState:pipeline];
    return e;
}

// MetalFX's frame between the last one and this one (g_fi.m held), and the frame shown made from it
static void encodeBetween(id<MTLCommandBuffer> cb, id<MTLTexture> color) {
    InputParams ip = {{(float)g_fi.contentW, (float)g_fi.contentH}, {(float)g_fi.inW, (float)g_fi.inH}};
    id<MTLComputeCommandEncoder> i = computePass(cb, g_fi.inputs, @"frame between, depth and motion");
    [i setTexture:g_fi.frameDepth atIndex:0];
    [i setTexture:g_fi.motionTex atIndex:1];
    [i setTexture:g_fi.fiDepth atIndex:2];
    [i setTexture:g_fi.fiMotion atIndex:3];
    [i setBytes:&ip length:sizeof(ip) atIndex:0];
    [i dispatchThreads:MTLSizeMake(g_fi.inW, g_fi.inH, 1) threadsPerThreadgroup:MTLSizeMake(16, 16, 1)];
    [i endEncoding];
    kmtlEventBarrier(cb, g_fi.presentEvent, &g_fi.presentEventValue);
    id<MTLFXFrameInterpolator> fi = g_fi.interpolator;
    fi.colorTexture = g_fi.colors[g_fi.cur];
    fi.prevColorTexture = g_fi.colors[g_fi.cur ^ 1];
    fi.uiTexture = nil;
    fi.uiTextureComposited = NO;
    fi.depthTexture = g_fi.fiDepth;
    fi.motionTexture = g_fi.fiMotion;
    fi.motionVectorScaleX = 1.f;
    fi.motionVectorScaleY = 1.f;
    fi.deltaTime = g_fi.deltaTime;
    fi.nearPlane = g_fi.nearPlane;
    fi.farPlane = g_fi.farPlane;
    fi.fieldOfView = g_fi.fovY * 57.29578f;
    fi.aspectRatio = (float)color.width / (float)color.height;
    fi.jitterOffsetX = g_fi.frameJitter[0] * g_fi.inW / g_fi.contentW;
    fi.jitterOffsetY = g_fi.frameJitter[1] * g_fi.inH / g_fi.contentH;
    fi.shouldResetHistory = NO;
    fi.depthReversed = YES;
    fi.outputTexture = g_fi.between;
    [fi encodeToCommandBuffer:cb];
    kmtlEventBarrier(cb, g_fi.presentEvent, &g_fi.presentEventValue);
    FinishParams p = {{(float)color.width, (float)color.height}, {(float)g_fi.contentW, (float)g_fi.contentH},
                      kHoldGain, kMissFrom, kMissGain, kClusterFrom, kClusterGain, 0};
    id<MTLComputeCommandEncoder> u = computePass(cb, g_fi.unexplained, @"frame between, what the motion leaves unexplained");
    [u setTexture:g_fi.motionTex atIndex:0];
    [u setTexture:g_fi.colors[g_fi.cur ^ 1] atIndex:1];
    [u setTexture:g_fi.colors[g_fi.cur] atIndex:2];
    [u setTexture:g_fi.unexplainedTex atIndex:3];
    [u setBytes:&p length:sizeof(p) atIndex:0];
    [u dispatchThreads:MTLSizeMake(g_fi.contentW, g_fi.contentH, 1) threadsPerThreadgroup:MTLSizeMake(16, 16, 1)];
    [u endEncoding];
    kmtlEventBarrier(cb, g_fi.presentEvent, &g_fi.presentEventValue);
    id<MTLComputeCommandEncoder> e = computePass(cb, g_fi.finish, @"frame between, finished");
    [e setTexture:g_fi.between atIndex:0];
    [e setTexture:color atIndex:1];
    [e setTexture:g_fi.scene atIndex:2];
    [e setTexture:g_fi.reactiveTex atIndex:3];
    // The last frame's mask where its content had this frame's size
    bool lastFits = g_fi.lastReactiveValid && g_fi.lastContentW == g_fi.contentW && g_fi.lastContentH == g_fi.contentH;
    [e setTexture:lastFits ? g_fi.lastReactive : g_fi.reactiveTex atIndex:4];
    [e setTexture:g_fi.interpolated atIndex:5];
    [e setTexture:g_fi.unexplainedTex atIndex:6];
    [e setBytes:&p length:sizeof(p) atIndex:0];
    [e dispatchThreads:MTLSizeMake(color.width, color.height, 1) threadsPerThreadgroup:MTLSizeMake(16, 16, 1)];
    [e endEncoding];
    kmtlEventBarrier(cb, g_fi.presentEvent, &g_fi.presentEventValue);
}

// KSA_MTL_FRAME_INTERPOLATION=1, a frame the Frame Rate section chose to interpolate: a frame between the last
// presented one and this one (encodeBetween), in cb, a command buffer of its own. Returns the texture to present first,
// or nil.
id<MTLTexture> kmtlPresentInterpolate(KDevice* dev, id<MTLCommandBuffer> cb, id<MTLTexture> color) {
    std::lock_guard<std::mutex> lock(g_fi.m);
    if (!g_fi.frameDepth || !g_fi.reactiveTex || g_fi.frameSerial == g_fi.presentedSerial) return nil;
    g_fi.presentedSerial = g_fi.frameSerial;
    if (!g_fi.contentW || !g_fi.contentH) return nil;
    // Without this frame's scene (no UI mark: a loading screen), no frame in between, and no history for the next
    if (g_fi.sceneSerial != g_fi.frameSerial || !kmtlTextureIs(g_fi.scene, color.width, color.height, color.pixelFormat)) {
        g_fi.prevSerial = 0;
        return nil;
    }
    id<MTLDevice> d = dev->mtl;
    if (!prepare(d, color)) return nil;
    // At the motion's size: the last frame's reactive mask, and what the motion leaves unexplained
    NSUInteger mw = g_fi.reactiveTex.width, mh = g_fi.reactiveTex.height;
    if (!kmtlTextureIs(g_fi.lastReactive, mw, mh, g_fi.reactiveTex.pixelFormat)) {
        g_fi.lastReactive = kmtlPrivateTexture(d, g_fi.reactiveTex.pixelFormat, mw, mh, MTLTextureUsageShaderRead);
        g_fi.unexplainedTex = kmtlPrivateTexture(d, MTLPixelFormatR8Unorm, mw, mh, MTLTextureUsageShaderRead | MTLTextureUsageShaderWrite);
        g_fi.lastReactiveValid = false;
    }
    if (!g_fi.presentEvent) g_fi.presentEvent = [d newEvent];
    kmtlEventBarrier(cb, g_fi.presentEvent, &g_fi.presentEventValue);
    id<MTLTexture> input = g_fi.colors[g_fi.cur];
    if (input != g_fi.scene) {
        id<MTLComputeCommandEncoder> e = computePass(cb, g_fi.shrink, @"scene at the interpolator's size");
        [e setTexture:g_fi.scene atIndex:0];
        [e setTexture:input atIndex:1];
        [e dispatchThreads:MTLSizeMake(input.width, input.height, 1) threadsPerThreadgroup:MTLSizeMake(16, 16, 1)];
        [e endEncoding];
        kmtlEventBarrier(cb, g_fi.presentEvent, &g_fi.presentEventValue);
    }
    id<MTLTexture> result = nil;
    if (!g_fi.frameReset && g_fi.prevSerial + 1 == g_fi.frameSerial) {
        encodeBetween(cb, color);
        result = g_fi.interpolated;
        // KSA_MTL_FX_SHOTS=<dir>: every 300th interpolated frame, with the scenes around it and this frame as shown
        const char* shotDir = kmtlConfig().fxShots;
        if (shotDir && ++g_fi.fxShotCount % 300 == 0) {
            id<MTLTexture> texs[4] = {g_fi.colors[g_fi.cur ^ 1], g_fi.interpolated, g_fi.colors[g_fi.cur], color};
            const char* names[4] = {"a_prev_scene", "b_interpolated", "c_scene", "d_shown"};
            for (int i = 0; i < 4; i++)
                kmtlSavePNG(cb, texs[i], std::string(shotDir) + "/fi_" + std::to_string(g_fi.fxShotCount) + "_" + names[i] + ".png");
        }
    }
    // The next frame's last: this frame's mask kept, its colour input in the other texture
    id<MTLBlitCommandEncoder> b = [cb blitCommandEncoder];
    b.label = @"reactive mask, kept";
    [b copyFromTexture:g_fi.reactiveTex toTexture:g_fi.lastReactive];
    [b endEncoding];
    kmtlEventBarrier(cb, g_fi.presentEvent, &g_fi.presentEventValue);
    g_fi.lastReactiveValid = true;
    g_fi.lastContentW = g_fi.contentW;
    g_fi.lastContentH = g_fi.contentH;
    g_fi.prevSerial = g_fi.frameSerial;
    g_fi.cur ^= 1;
    if (input == g_fi.scene) g_fi.scene = g_fi.colors[g_fi.cur];
    return result;
}
