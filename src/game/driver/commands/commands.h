// KSA Metal's command buffers (commands/): pools, the command buffer's recording state, and the internal shaders
// they use. Included by kmtl.h.
#pragma once

// ---------------------------------------------------------------------------------------------------------------
// Command buffers
struct KCommandPool {
    KDevice* device = nullptr;
    KQueue* queue = nullptr;  // of the pool's queue family
    std::vector<struct KCommandBuffer*> buffers;
};

struct KBoundSet {
    id<MTLBuffer> buffer = nil;
    NSUInteger offset = 0;
    VkShaderStageFlags stages = 0;  // the layout's: a graphics set is bound to the functions that read it
    // For a pass dump: its slots as the GPU reads them (dynamic offsets added) and their layout, valid while recording
    const uint8_t* slots = nullptr;
    KSetLayout* layout = nullptr;
};

struct KUploadRing {
    // A chunk's properties are read once when it is made: placing data in it then sends the buffer no message (the
    // game's threads have no autorelease pool, and a message that autoreleases the buffer would leak it)
    struct Chunk { id<MTLBuffer> buffer = nil; uint8_t* contents = nullptr; uint64_t gpuAddress = 0; size_t length = 0; };
    std::vector<Chunk> chunks;
    size_t chunk = 0;
    size_t offset = 0;
    static constexpr size_t kChunkSize = 1 << 20;
    struct Place { id<MTLBuffer> buffer; uint64_t gpuAddress; NSUInteger offset; void* ptr; };
    Place alloc(KDevice* dev, size_t size);  // `size` bytes aligned to 256: their buffer, its GPU address, offset, CPU pointer
    void reset() { chunk = 0; offset = 0; }
};

struct KCommandBuffer : KDispatchable {
    KDevice* device = nullptr;
    KQueue* queue = nullptr;  // the queue of its pool's family
    // The recording's Metal command buffer, made by its first work that isn't a buffer copy (metal): KSA's mesh atlases
    // begin a recording for each copy, thousands before one submit. Until then the recording's copies and barriers are
    // held; one of nothing else gets its Metal command buffer at submit, shared with those next to it (takeHeld)
    id<MTLCommandBuffer> mtl = nil;
    struct Held {
        id<MTLBuffer> src = nil, dst = nil;  // nil: a barrier
        NSUInteger srcOffset = 0, dstOffset = 0, size = 0;
        uint32_t srcClasses = 0, dstClasses = 0;
    };
    std::vector<Held> held;
    id<MTLCommandBuffer> metal();
    void copyBuffer(id<MTLBuffer> src, NSUInteger srcOffset, id<MTLBuffer> dst, NSUInteger dstOffset, NSUInteger size);
    void encodeHeld(std::vector<Held>& commands);
    void takeHeld(KCommandBuffer* next);  // the held commands of the recording submitted after this one, into this one's
    void finish();                        // the end of the recording's work, its Metal command buffer made
    id<MTLRenderCommandEncoder> render = nil;
    id<MTLComputeCommandEncoder> compute = nil;
    id<MTLBlitCommandEncoder> blit = nil;
    KUploadRing ring;
    bool recorded = false;  // begun, and not submitted or dropped since
    bool submittedOnce = false;

    // Encoder ordering (encoders.mm): every encoder has stage classes (roles). A Vulkan barrier adds its source classes
    // to the pending classes of its destination classes; the next encoder of a destination class opens with a queue
    // barrier after the Metal stages its pending classes (and its own: a class runs in order) ran in since that class
    // was last ordered after them (any of its waits in those stages counts). A class's first encoder in a command
    // buffer waits for all earlier work on the queue.
    enum : uint32_t { kClassCompute = 1, kClassTransfer = 2, kClassAccel = 4, kClassVertex = 8, kClassFragment = 16, kClassAll = 31 };
    struct Order {
        uint32_t pending[5] = {};     // per class: the source classes its next encoder waits for
        MTLStages since[5][5] = {};   // [d][s]: the Metal stages class s ran in that class d isn't yet ordered after
        uint32_t fresh = 0;           // classes whose next encoder waits for all earlier work on the queue
        uint32_t roles = 0;           // the open encoder's
        bool tookFresh = false;       // the open encoder waited for all earlier work
        // The open render encoder's: the draws before it and whether its pass has attachments (settleWaits)
        bool rendering = false;
        uint32_t drawsBefore = 0;
        bool attachments = false;
        bool waitedForEarlier = false;  // an encoder of this recording that ran work waited for all earlier work
    } order;
    void ranIn(uint32_t classes, MTLStages stages);  // the classes' work ran in these stages
    // MetalFX's own encoders take no queue barrier: events around them (kmtlBeforeFx, kmtlAfterFx, upscale.mm)
    struct Fx {
        id<MTLEvent> event = nil;
        uint64_t value = 0;
        uint32_t snapshots = 0;  // the stages vkCmdUpscaleSnapshotKSA copied in this recording (a bit each)
    } fx;
    void beginCommands();
    MTLStages collectWaits(uint32_t roles);
    template <typename E> void waitForRoles(E enc, uint32_t roles);
    void settleWaits();  // as the open encoder ends
    void barrierClasses(uint32_t src, uint32_t dst);
    void orderAfterAll();  // after work outside the classes: each class's next encoder waits for all earlier work

    // Render pass state
    struct Pass {
        uint32_t width = 0, height = 0;
        // Dynamic resolution: the pass's attachments' level (dynamicresolution.mm), for viewports and scissors
        float viewportScale[2] = {1, 1};
        bool active = false;              // a render encoder is open (beginRender to endEncoder)
        KRenderPass* renderPass = nullptr;
        KFramebuffer* framebuffer = nullptr;
        uint32_t subpass = 0;
        // Deferred store actions: with tessellation on, or GPU zones split, render passes start with
        // MTLStoreActionUnknown so a pass can be suspended for the compute stages or a timestamp (store everything,
        // resolve what has a resolve image) and resumed (load everything); the real store actions are applied when the
        // pass really ends
        MTLRenderPassDescriptor* desc = nil;
        MTLStoreAction colorStores[8] = {}, depthStore = MTLStoreActionStore, stencilStore = MTLStoreActionStore;
        bool deferredStores = false, suspending = false;
        bool stencil = false;  // the open encoder has a stencil attachment (KPipeline::noStencilDesc)
    } pass;

    // Bound state
    struct VB { id<MTLBuffer> buf = nil; NSUInteger off = 0; VkDeviceSize size = 0; };
    struct Bound {
        KPipeline* graphicsPipeline = nullptr;
        KPipeline* computePipeline = nullptr;
        KBoundSet graphicsSets[kMaxSets], computeSets[kMaxSets];
        uint32_t graphicsSetsDirty = 0, computeSetsDirty = 0;
        uint8_t push[kMaxPushConstants];
        uint32_t pushSize = 0;
        bool graphicsPushDirty = true, computePushDirty = true;
        VB vertexBuffers[16];
        uint32_t vertexBuffersDirty = 0;
        id<MTLBuffer> indexBuffer = nil;
        NSUInteger indexOffset = 0;
        VkDeviceSize indexBytes = 0;  // bytes of the bound VkBuffer from the binding offset
        MTLIndexType indexType = MTLIndexTypeUInt16;
        std::vector<VkViewport> viewports;
        std::vector<VkRect2D> scissors;
        bool viewportDirty = false, scissorDirty = false;
        float depthBias[3] = {0, 0, 0};
        bool depthBiasDirty = false;
        float blendConstants[4] = {0, 0, 0, 0};  // dynamic state, applied when the pipeline declares it dynamic
        uint32_t stencilRef[2] = {0, 0};         // front, back
        bool blendConstantsDirty = false, stencilRefDirty = false;
        bool pipelineDirty = false;
        KPipeline* encodedPipeline = nullptr;
    } bound;

    // Timestamp queries (timestamps.mm): one counter sample per write (the end of a tiny encoder after everything before
    // it); writes inside a render pass are taken when the pass ends, or split it
    struct TimestampWrite { KQueryPool* pool; uint32_t query; uint32_t sample; };
    struct Timestamps {
        id<MTLCounterSampleBuffer> samples = nil;
        uint32_t used = 0;
        std::vector<TimestampWrite> writes;
        std::vector<std::pair<KQueryPool*, uint32_t>> deferred;
        bool split = false;  // deferred split the pass at its next draw (stampSplit)
    } ts;
    void writeTimestamp(KQueryPool* pool, uint32_t query);
    void stampTimestamp(KQueryPool* pool, uint32_t query);
    void stampSplit();
    void takeSplitStamps();
    void submitTimestamps(id<MTLCommandBuffer> c);
    void releaseTimestamps();

    // Counters for the frame log
    struct Counts { uint32_t draws = 0, dispatches = 0, passes = 0; } counts;

    // KSA_MTL_LABELS=1: the open encoder's name, from the pipelines it ran (the game sets no debug labels in its
    // release builds); Instruments, the Metal HUD and Xcode's frame capture show it. The game's GPU profiler's open
    // zones in this recording (ksaMtlZoneBegin), and the one the encoder's first draw or dispatch ran in, which leads
    // its name
    struct Labels {
        std::string encoder;
        std::vector<std::string> zones;
        std::string zone;
        uint32_t pipelines = 0;
        uint64_t lastPipeline = 0;
    } labels;
    void notePipelineLabel(KPipeline* p);
    // Pass dump (passdump.mm), while a frame is dumped: the open pass's descriptor and its first load actions, its name
    // (the first encoder's, as it may suspend and resume), its draws so far, whether its draws were skipped, whether the
    // recording is being dropped
    struct Dump {
        MTLRenderPassDescriptor* desc = nil;
        MTLLoadAction loads[8] = {}, depthLoad = MTLLoadActionDontCare;
        std::string name;
        uint32_t draws = 0;
        bool drawsSkipped = false, dropping = false;
    } dump;
    template <typename E> void nameEncoder(E enc);

    void endEncoder();
    id<MTLComputeCommandEncoder> computeEncoder(uint32_t roles = kClassCompute);
    id<MTLBlitCommandEncoder> blitEncoder();
    void beginRender(MTLRenderPassDescriptor* rp, uint32_t w, uint32_t h, bool resuming = false,
                     uint32_t roles = kClassVertex | kClassFragment);
    void suspendRender();
    void resumeRender();
    void endRender();
    void resetState();
};

// An encoder of the driver's own outside the classes (presentation, diagnostics, dynamic resolution): its work after all
// earlier work on the queue. Encoders after it in the same recording follow it by KCommandBuffer::orderAfterAll
inline void kmtlBarrierAfterAll(id<MTLCommandEncoder> e) { [e barrierAfterQueueStages:MTLStageAll beforeStages:MTLStageAll]; }
// A tiny blit after all earlier work on the queue (encoders.mm): what follows it in its command buffer (an event wait,
// MetalFX's encoders after one) comes after that work, and the first encoders of later command buffers wait for it. A
// barrier holds only its own encoder's work, so the blit does some
void kmtlBlitAfterAll(KDevice* dev, id<MTLCommandBuffer> cb);

void kmtlZeroImage(KImage* img);  // transfers.mm: a new color image cleared to zero at bind time

// Internal shaders (fills, image blits, the prep kernel of indirect tessellated draws)
bool kmtlInitInternal(KDevice* dev);     // false (logged): the device can't be made
void kmtlDestroyInternal(KDevice* dev);  // frees them, from vkDestroyDevice
void kmtlInternalFillBuffer(KCommandBuffer* cb, id<MTLBuffer> buf, NSUInteger offset, NSUInteger size, uint32_t data);
void kmtlInternalBlit(KCommandBuffer* cb, KImage* src, KImage* dst, const VkImageBlit2& region, VkFilter filter);
id<MTLComputePipelineState> kmtlTessPrepPipeline(KDevice* dev);
id<MTLBuffer> kmtlTessStats(KDevice* dev);
uint32_t kmtlTessCap(KDevice* dev);

// What only the command files share
// KSA_MTL_STRICT_SYNC=1: every encoder is of every class and waits for all earlier work, so encoders run in submission
// order
inline bool strictSync() { return kmtlConfig().strictSync; }

uint32_t kmtlStageClasses(VkPipelineStageFlags2 m, bool src);  // encoders.mm
bool kmtlFlushGraphics(KCommandBuffer* cb);  // state.mm
void kmtlSetDrawId(KCommandBuffer* cb, uint32_t id);  // state.mm
bool kmtlFlushCompute(KCommandBuffer* cb);  // state.mm
MTLClearColor kmtlClearColor(VkFormat f, const VkClearColorValue& c);  // passes.mm
