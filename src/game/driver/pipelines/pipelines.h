// KSA Metal's pipelines (pipelines/): render passes, framebuffers and the pipelines, and what the other layers ask of
// them. Included by kmtl.h; compile.h has what only the pipeline files share.
#pragma once

struct KRenderPass {
    std::vector<VkAttachmentDescription2> attachments;
    struct Subpass {
        std::vector<int> colors;    // attachment index or -1
        std::vector<int> resolves;  // attachment index or -1
        int depth = -1;
        int depthResolve = -1;
        uint32_t viewMask = 0;
    };
    std::vector<Subpass> subpasses;
};

struct KFramebuffer {
    std::vector<KImageView*> attachments;
    uint32_t width = 0, height = 0, layers = 1;
};

// The compute stages of a tessellation pipeline: the vertex shader as a kernel per index type (none, 16-bit, 32-bit)
// and the control shader as a multi-patch kernel, with the byte strides of the records they write (per vertex, per
// control point, per patch)
struct KTessStages {
    id<MTLComputePipelineState> vertex[3] = {nil, nil, nil};
    id<MTLComputePipelineState> control = nil;
    NSUInteger vertexStride = 0, controlStride = 0, patchStride = 0;
};

struct KPipeline {
    // Graphics
    id<MTLRenderPipelineState> render = nil;
    id<MTLDepthStencilState> depthStencil = nil;
    id<MTLDepthStencilState> depthStencilNoStencil = nil;  // the same without the stencil test, made when it has one
    MTLPrimitiveType primitive = MTLPrimitiveTypeTriangle;
    bool triangleFan = false;  // emulated with a generated index buffer
    // Tessellation: the vertex and control stages as compute kernels
    bool tess = false;
    KTessStages tessStages;
    // Its fragment function without the selection mask's stores (kmtlSelectionFreeStates)
    id<MTLRenderPipelineState> renderSelectionFree = nil;
    uint32_t tessInCP = 3, tessOutCP = 3;
    bool tessQuads = false;
    bool tessPassthrough = false;  // control stage writes only tessellation factors; evaluation reads the vertex outputs
    MTLCullMode cull = MTLCullModeNone;
    MTLWinding winding = MTLWindingCounterClockwise;
    MTLTriangleFillMode fill = MTLTriangleFillModeFill;
    MTLDepthClipMode depthClip = MTLDepthClipModeClip;
    bool depthBiasEnable = false;
    float depthBias[3] = {0, 0, 0};  // constant, slope, clamp
    bool dynamicViewport = false, dynamicScissor = false, dynamicDepthBias = false, dynamicStencilRef = false,
         dynamicBlendConstants = false;
    std::vector<VkViewport> viewports;
    std::vector<VkRect2D> scissors;
    uint32_t stencilRef[2] = {0, 0};
    float blendConstants[4] = {0, 0, 0, 0};
    bool vertexUsesDrawId = false;
    bool fragmentUsesDrawId = false;
    uint32_t viewMask = 0;
    // Compute (ray tracing pipelines run as compute kernels, rtpipeline.mm)
    id<MTLComputePipelineState> compute = nil;
    MTLSize workgroup = MTLSizeMake(1, 1, 1);
    bool computeUsesDrawId = false;
    bool dispatchBase = false;  // created with VK_PIPELINE_CREATE_DISPATCH_BASE_BIT: every dispatch sets its base
    // Asynchronous creation: render / compute are set by a worker; binding the pipeline waits for it, and once it is
    // done every later bind sees that without the lock
    struct Pending {
        std::mutex m;
        std::condition_variable cv;
        std::atomic<bool> done{false};  // stored with release after the state, under the lock
    };
    std::shared_ptr<Pending> pending;
    void wait() {
        if (!pending || pending->done.load(std::memory_order_acquire)) return;
        std::unique_lock<std::mutex> lock(pending->m);
        pending->cv.wait(lock, [&] { return pending->done.load(std::memory_order_acquire); });
    }
    // A pipeline whose stencil format is its combined depth-stencil format, bound in a pass that gives that depth but
    // no stencil attachment (KSA 2026.12.7's glass, PartModelGlass: outside Vulkan's rules without
    // dynamicRenderingUnusedAttachments, yet drawn by its drivers). Metal wants the pass's and the pipeline's stencil
    // to match, so such a pass draws with a state made without the stencil format, made at its first use there, and
    // with depthStencilNoStencil: as Vulkan does without a stencil attachment, no stencil test
    MTLRenderPipelineDescriptor* noStencilDesc = nil;
    std::shared_ptr<std::once_flag> noStencilOnce;
    id<MTLRenderPipelineState> renderNoStencil = nil;
    id<MTLRenderPipelineState> withoutStencil();
    // The pipeline's name, from its shader modules' hashes (encoder labels, pass dumps, the throttle)
    uint64_t profId = 0;
    std::string profName;
    int throttle = -1;  // KSA_MTL_THROTTLE: run every N-th present (0 never, -1 always)
    // dispatch_capture: a listed compute pipeline's source as compiled and its entry (set with compute)
    std::string captureSource, captureEntry;
};

// compile.mm: whether draws bind the selection-free states of pipelines that have one (ksaMtlSelectionFreeStates)
bool kmtlSelectionFreeStates();
// compile.mm: a stage's MSL compiled, once per text and device
id<MTLLibrary> kmtlCompileStageMSL(KDevice* dev, const std::string& msl, std::string* err);
// compile.mm: threads per shader-compile pool (the pipeline workers, and the prewarm's own): all cores but two; the
// two pools can overlap while the game loads
unsigned kmtlWorkerCount();

void kmtlPipelineCounts(uint32_t* shaders, uint32_t* pipelines);  // compile.mm: MSL compiled (not from the cache), states made
void kmtlReportPipelineTimes();  // compile.mm: the pipelines' creation cost, with the first in-game frame

// Ray tracing pipelines (rtpipeline.mm): the size of a shader group handle, which the device properties report, and
// the compute pipeline a ray tracing pipeline runs as (pipelines.mm)
uint32_t kmtlRtGroupHandleSize();
KPipeline* kmtlCreateComputeFromStage(KDevice* dev, KPipelineLayout* layout, const VkPipelineShaderStageCreateInfo* stage,
                                      bool rtLaunch, bool dispatchBase = false);

// The end every vkCreate*Pipelines call shares (pipelines.mm): failed pipelines, KSA_MTL_STRICT_PIPELINES
VkResult kmtlFinishPipelines(uint32_t n, VkPipeline* out);
