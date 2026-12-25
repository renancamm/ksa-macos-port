// Command buffers' encoders: their ordering, the upload ring, the encoders themselves, and the command pools and
// buffers.
//
// Commands are encoded straight into an MTLCommandBuffer while recording (KSA re-records its command buffers every
// frame), except the buffer copies a recording starts with (see "Held copies"). Encoders are ordered by queue barriers
// that follow the Vulkan barriers (see "Encoder ordering").
#include "kmtl.h"

// ---------------------------------------------------------------------------------------------------------------
// Encoder ordering
//
// Stage classes: compute, transfer, acceleration-structure build, vertex, fragment. An encoder's roles are the classes
// of the Vulkan work it carries (a clear done as a render pass is transfer work, the vertex and control kernels of a
// tessellated draw are vertex work). A Vulkan barrier adds its source classes to the pending classes of each
// destination class. An encoder opens with a queue barrier (barrierAfterQueueStages:beforeStages:): its work waits for
// earlier work on the queue in the Metal stages that its pending classes, and its own (a class runs in order), ran in
// since its class was last ordered after them: a queue barrier waits for all earlier work in its stages, whatever class
// ran it, so any earlier wait of the class's in those stages counts. A class's first encoder in a command buffer waits
// for all earlier work, so command buffers run after the ones submitted before them. Metal's fences can't be the order:
// a fence covers the work an encoder enqueued, and a pass's load, store and resolve actions aren't (a pass without
// draws passed its fence before its clear was stored). Those actions are fragment-stage work, which a queue barrier
// covers. A barrier holds only the work of its own encoder: a pass without draws carries the order on through its
// fragment stages only (settleWaits). An encoder takes one barrier: Metal applies an encoder's barriers as one (after
// all their stages, before all of theirs), so a render pass can't hold its fragment work apart from its vertex work,
// and a pass of the fragment class follows the previous one's fragment work whole. Compute that no barrier ties to a
// render pass runs beside it. Strict mode is the degenerate case: every encoder of every class, after all earlier work
// (kmtlStageClasses, waitForRoles).

static uint32_t classIndex(uint32_t bit) { return (uint32_t)__builtin_ctz(bit); }

// Vulkan stage masks (synchronization2 bits are a superset of the legacy ones) -> stage classes
uint32_t kmtlStageClasses(VkPipelineStageFlags2 m, bool src) {
    using K = KCommandBuffer;
    if (strictSync()) return m ? K::kClassAll : 0;
    uint32_t c = 0;
    if (m & (VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT)) c |= K::kClassAll;
    if (m & VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT && !src) c |= K::kClassAll;
    if (m & VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT && src) c |= K::kClassAll;
    if (m & VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT) c |= K::kClassVertex | K::kClassFragment;
    if (m & (VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT)) c |= K::kClassVertex | K::kClassCompute;
    if (m & (VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT |
             VK_PIPELINE_STAGE_2_TESSELLATION_CONTROL_SHADER_BIT | VK_PIPELINE_STAGE_2_TESSELLATION_EVALUATION_SHADER_BIT |
             VK_PIPELINE_STAGE_2_GEOMETRY_SHADER_BIT | VK_PIPELINE_STAGE_2_INDEX_INPUT_BIT |
             VK_PIPELINE_STAGE_2_VERTEX_ATTRIBUTE_INPUT_BIT | VK_PIPELINE_STAGE_2_PRE_RASTERIZATION_SHADERS_BIT))
        c |= K::kClassVertex;
    if (m & (VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT |
             VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT))
        c |= K::kClassFragment;
    if (m & (VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_RAY_TRACING_SHADER_BIT_KHR)) c |= K::kClassCompute;
    if (m & (VK_PIPELINE_STAGE_2_TRANSFER_BIT | VK_PIPELINE_STAGE_2_COPY_BIT | VK_PIPELINE_STAGE_2_BLIT_BIT |
             VK_PIPELINE_STAGE_2_RESOLVE_BIT | VK_PIPELINE_STAGE_2_CLEAR_BIT))
        c |= K::kClassTransfer;
    if (m & (VK_PIPELINE_STAGE_2_ACCELERATION_STRUCTURE_BUILD_BIT_KHR | VK_PIPELINE_STAGE_2_ACCELERATION_STRUCTURE_COPY_BIT_KHR))
        c |= K::kClassAccel;
    return c;
}

// Every Metal stage an encoder can run: its barrier holds them all, so the order runs on through whichever of them its
// work is noted in. A render pass's load, store and resolve actions are fragment work (settleWaits)
static const MTLStages kEarlyStages = MTLStageVertex | MTLStageObject | MTLStageMesh;
static const MTLStages kLateStages = MTLStageFragment | MTLStageTile;
static MTLStages stagesOf(id<MTLRenderCommandEncoder>) { return kEarlyStages | kLateStages; }
static MTLStages stagesOf(id<MTLComputeCommandEncoder>) { return MTLStageDispatch; }
static MTLStages stagesOf(id<MTLBlitCommandEncoder>) { return MTLStageBlit; }
static MTLStages stagesOf(id<MTLAccelerationStructureCommandEncoder>) { return MTLStageAccelerationStructure; }
// The stages a render encoder's draws run a class's work in
static MTLStages drawStages(uint32_t cls) {
    if (cls == KCommandBuffer::kClassVertex) return kEarlyStages;
    if (cls == KCommandBuffer::kClassFragment) return kLateStages;
    return kEarlyStages | kLateStages;
}

void KCommandBuffer::beginCommands() {
    for (auto& p : order.pending) p = 0;
    for (auto& d : order.since)
        for (auto& st : d) st = 0;
    order.fresh = kClassAll;
    order.roles = 0;
    order.waitedForEarlier = false;
}

void KCommandBuffer::orderAfterAll() { order.fresh = kClassAll; }

void kmtlBlitAfterAll(KDevice* dev, id<MTLCommandBuffer> cb) {
    id<MTLBlitCommandEncoder> b = [cb blitCommandEncoder];
    b.label = @"after the queue's work";
    kmtlBarrierAfterAll(b);
    [b fillBuffer:dev->scratch range:NSMakeRange(0, 4) value:0];
    [b endEncoding];
}

void KCommandBuffer::ranIn(uint32_t classes, MTLStages stages) {
    for (uint32_t c = classes; c; c &= c - 1)
        for (auto& d : order.since) d[classIndex(c & -c)] |= stages;
}

// The stages an encoder of these roles waits for: what its pending classes, and its own, ran since its classes last
// waited for them (each class runs in order, so what an earlier encoder of it waited for is behind it already). A
// barrier waits for all earlier work in its stages, whatever its class: after it, these classes have waited for every
// class's work in them
MTLStages KCommandBuffer::collectWaits(uint32_t roles) {
    MTLStages after = order.fresh & roles ? MTLStageAll : 0;
    for (uint32_t r = roles; r; r &= r - 1) {
        uint32_t i = classIndex(r & -r);
        for (uint32_t s = order.pending[i] | (r & -r); s; s &= s - 1) after |= order.since[i][classIndex(s & -s)];
        order.pending[i] = 0;
    }
    for (uint32_t r = roles; r; r &= r - 1)
        for (MTLStages& st : order.since[classIndex(r & -r)]) st &= ~after;
    if (order.fresh & roles) order.tookFresh = true;
    order.fresh &= ~roles;
    return after;
}

template <typename E> static void openOrder(KCommandBuffer* cb, E, uint32_t roles) {
    cb->order.roles = roles;
    cb->order.tookFresh = false;
    cb->order.rendering = std::is_same<E, id<MTLRenderCommandEncoder>>::value;
    cb->order.drawsBefore = cb->counts.draws;
}

// An encoder's end. Compute encoders, blits and builds ran work: the driver opens one only to encode into it (their
// stages were noted when they opened). A render encoder's are known only now. The order runs on only through stages it
// certainly ran, under its barrier: its draws' vertex stages, its attachments' load and store actions in the fragment
// stages (they run in a pass without draws too: its draws all skipped, the first half of a pass suspended at its first
// draw). A class's work is noted where it may have run (its draws' stages; without draws, the attachments' actions),
// and where the encoder certainly ran if none of those is certain (a pass without attachments may run no fragment
// work). A pass with neither draws nor attachments ran nothing: everything after it waits for all.
void KCommandBuffer::settleWaits() {
    if (!order.roles) return;
    if (order.rendering) {
        bool drew = counts.draws != order.drawsBefore;
        MTLStages ran = (drew ? kEarlyStages : 0) | (order.attachments ? kLateStages : 0);
        if (!ran) {
            orderAfterAll();
            order.roles = 0;
            return;
        }
        for (uint32_t r = order.roles; r; r &= r - 1) {
            MTLStages may = drew ? drawStages(r & -r) : kLateStages;
            ranIn(r & -r, may & ran ? may : may | ran);
        }
    }
    if (order.tookFresh) order.waitedForEarlier = true;
    order.roles = 0;
}

// One queue barrier before every stage the encoder can run. A render encoder's stages are noted as it ends
// (settleWaits), the others' now
template <typename E> void KCommandBuffer::waitForRoles(E enc, uint32_t roles) {
    if (strictSync()) roles = kClassAll;
    openOrder(this, enc, roles);
    MTLStages after = collectWaits(roles);
    if (strictSync()) after = MTLStageAll;
    if (after) [enc barrierAfterQueueStages:after beforeStages:stagesOf(enc)];
    if (!order.rendering) ranIn(roles, stagesOf(enc));
}
template void KCommandBuffer::waitForRoles(id<MTLAccelerationStructureCommandEncoder>, uint32_t);

// A Vulkan barrier outside a render pass (inside one, barriers are memory barriers in the render encoder)
void KCommandBuffer::barrierClasses(uint32_t src, uint32_t dst) {
    if (!src || !dst) return;
    if (!mtl) {
        Held h;
        h.srcClasses = src;
        h.dstClasses = dst;
        held.push_back(h);
        return;
    }
    // Vulkan chains barriers: a source class's own unmet sources (a barrier into it that no encoder of it has waited
    // for yet) become the destinations' too
    uint32_t chained = src;
    for (uint32_t s = src; s; s &= s - 1) chained |= order.pending[classIndex(s & -s)];
    for (uint32_t d = dst; d; d &= d - 1) order.pending[classIndex(d & -d)] |= chained;
    if (blit && (dst & kClassTransfer)) { endEncoder(); return; }  // blit commands of one encoder may overlap
    if (!compute) return;
    if (!(dst & order.roles)) return;
    // Later work in the open compute encoder needs the sources: fine if they are this encoder's own earlier work (a
    // memory barrier orders it) or class d is already ordered after them (since holds nothing for them). Then the
    // encoder carries the order, and its classes' next encoders follow it
    MTLStages need = 0;
    for (uint32_t d = dst & order.roles; d; d &= d - 1)
        for (uint32_t s = chained & ~order.roles; s; s &= s - 1) need |= order.since[classIndex(d & -d)][classIndex(s & -s)];
    if (need) {
        endEncoder();
        return;
    }
    [compute memoryBarrierWithScope:MTLBarrierScopeBuffers | MTLBarrierScopeTextures];
    for (uint32_t d = dst & order.roles; d; d &= d - 1) order.pending[classIndex(d & -d)] = 0;
}

// ---------------------------------------------------------------------------------------------------------------
// Held copies
//
// Metal's queue has a limit of command buffers made and not yet completed, and waits for good at it; Vulkan has none
// on recordings begun. A recording holds its first buffer copies and barriers as a list, encoded when other work needs
// its Metal command buffer; recordings of nothing else, next to each other in a submit, share one made there.

id<MTLCommandBuffer> KCommandBuffer::metal() {
    if (mtl) return mtl;
    if (kmtlConfig().gpuErrors) {
        MTLCommandBufferDescriptor* d = [MTLCommandBufferDescriptor new];
        d.errorOptions = MTLCommandBufferErrorOptionEncoderExecutionStatus;
        mtl = [queue->mtl commandBufferWithDescriptor:d];
    } else {
        mtl = [queue->mtl commandBuffer];
    }
    encodeHeld(held);
    return mtl;
}

void KCommandBuffer::copyBuffer(id<MTLBuffer> src, NSUInteger srcOffset, id<MTLBuffer> dst, NSUInteger dstOffset, NSUInteger size) {
    if (mtl) {
        [blitEncoder() copyFromBuffer:src sourceOffset:srcOffset toBuffer:dst destinationOffset:dstOffset size:size];
        return;
    }
    Held h;
    h.src = src;
    h.dst = dst;
    h.srcOffset = srcOffset;
    h.dstOffset = dstOffset;
    h.size = size;
    held.push_back(h);
}

// Held commands as if recorded now; no encoder is left open, as metal's callers make their own next
void KCommandBuffer::encodeHeld(std::vector<Held>& commands) {
    for (const Held& h : commands) {
        if (h.src) copyBuffer(h.src, h.srcOffset, h.dst, h.dstOffset, h.size);
        else barrierClasses(h.srcClasses, h.dstClasses);
    }
    commands.clear();
    if (blit) endEncoder();
}

// In the order of a command buffer of its own: its first encoder waits for all earlier work
void KCommandBuffer::takeHeld(KCommandBuffer* next) {
    beginCommands();
    encodeHeld(next->held);
    next->recorded = false;
    next->submittedOnce = true;
}

void KCommandBuffer::finish() {
    metal();
    endEncoder();
    // A recording that waited for nothing still completes after the work before it (a Vulkan fence signals when the
    // last command buffer of its submission completes)
    if (!order.waitedForEarlier) kmtlBlitAfterAll(device, mtl);
}

// ---------------------------------------------------------------------------------------------------------------
// Upload ring (dynamic-offset descriptor copies, vkCmdUpdateBuffer data)

KUploadRing::Place KUploadRing::alloc(KDevice* dev, size_t size) {
    size = kmtlAlignUp<size_t>(size, 256);
    while (true) {
        if (chunk < chunks.size()) {
            const Chunk& c = chunks[chunk];
            if (offset + size <= c.length) {
                Place p{c.buffer, c.gpuAddress, offset, c.contents + offset};
                offset += size;
                return p;
            }
            chunk++;
            offset = 0;
            continue;
        }
        // A new chunk: its properties are read here, under a pool of our own, since a bind runs without one
        KAutoreleasePool pool;
        size_t len = std::max(size, kChunkSize);
        id<MTLBuffer> b = [dev->mtl newBufferWithLength:len options:MTLResourceStorageModeShared | MTLResourceHazardTrackingModeUntracked];
        b.label = @"upload ring";
        g_internalBytes += (int64_t)len;
        chunks.push_back({b, (uint8_t*)b.contents, b.gpuAddress, len});
    }
}

// ---------------------------------------------------------------------------------------------------------------
// Encoders

// The encoder's name: the game's GPU zone it began in (zones.mm), its first pipeline (shader hashes, the pipeline's
// name), how many others it ran, and a render pass's size
void KCommandBuffer::notePipelineLabel(KPipeline* p) {
    if (!p || p->profId == labels.lastPipeline) return;
    if (labels.encoder.empty()) {
        labels.encoder = p->profName;
        if (!labels.zones.empty()) labels.zone = labels.zones.back();
    }
    labels.pipelines++;
    labels.lastPipeline = p->profId;
}

template <typename E> void KCommandBuffer::nameEncoder(E enc) {
    if (!labels.encoder.empty()) {
        std::string name = labels.encoder;
        if (labels.pipelines > 1) name += " +" + std::to_string(labels.pipelines - 1);
        if (!labels.zone.empty()) name = labels.zone + ": " + name;
        if (render) name = std::to_string(pass.width) + "x" + std::to_string(pass.height) + " " + name;
        enc.label = [NSString stringWithUTF8String:name.c_str()];
    }
    labels.encoder.clear();
    labels.zone.clear();
    labels.pipelines = 0;
    labels.lastPipeline = 0;
}

// A suspended pass keeps everything for its resumed half. An attachment with a resolve texture must end in a resolve
// (Metal's validation: "Store action ... must be one of MTLStoreActionMultisampleResolve or
// MTLStoreActionStoreAndMultisampleResolve"), so it stores and resolves: the resumed half's end resolves it again
static MTLStoreAction suspendedStore(MTLRenderPassAttachmentDescriptor* a) {
    return a.resolveTexture ? MTLStoreActionStoreAndMultisampleResolve : MTLStoreActionStore;
}

void KCommandBuffer::endEncoder() {
    bool dumping = !dump.dropping && kmtlPassDumpRecording();
    if (render && pass.deferredStores) {
        for (int i = 0; i < 8; i++) {
            id<MTLTexture> t = pass.desc.colorAttachments[i].texture;
            if (!t) continue;
            bool tileOnly = t.storageMode == MTLStorageModeMemoryless;
            if (pass.suspending && tileOnly)
                KERR_ONCE("render pass suspended with a memoryless attachment (a tessellated draw): "
                          "its contents are lost");
            [render setColorStoreAction:pass.suspending && !tileOnly ? suspendedStore(pass.desc.colorAttachments[i]) : pass.colorStores[i] atIndex:i];
        }
        if (pass.desc.depthAttachment.texture) [render setDepthStoreAction:pass.suspending ? suspendedStore(pass.desc.depthAttachment) : pass.depthStore];
        if (pass.desc.stencilAttachment.texture) [render setStencilStoreAction:pass.suspending ? suspendedStore(pass.desc.stencilAttachment) : pass.stencilStore];
        if (!pass.suspending) pass.desc = nil;
    }
    if (render) {
        nameEncoder(render);
        if (dumping) {
            if (dump.name.empty())
                dump.name = render.label ? std::string(render.label.UTF8String)
                    : std::to_string(pass.width) + "x" + std::to_string(pass.height) + " " + (bound.encodedPipeline ? bound.encodedPipeline->profName : "no pipeline");
        }
        [render endEncoding];
        render = nil;
        pass.active = false;
        if (dumping && !pass.suspending) {
            kmtlPassDumpEncoder(this, dump.name, dump.desc);
            dump.name.clear();
            dump.desc = nil;
        }
    }
    if (compute) {
        nameEncoder(compute);
        std::string name = !dumping ? "" : compute.label ? std::string(compute.label.UTF8String)
            : bound.computePipeline ? bound.computePipeline->profName : "compute";
        [compute endEncoding];
        compute = nil;
        if (dumping) kmtlPassDumpEncoder(this, name, nil);
    }
    if (blit) {
        nameEncoder(blit);
        [blit endEncoding];
        blit = nil;
    }
    settleWaits();
}

id<MTLComputeCommandEncoder> KCommandBuffer::computeEncoder(uint32_t roles) {
    if (compute && (order.roles & roles) == roles) return compute;
    endEncoder();
    compute = [metal() computeCommandEncoderWithDispatchType:MTLDispatchTypeSerial];
    waitForRoles(compute, roles);
    bound.computeSetsDirty = ~0u;
    bound.computePushDirty = true;
    return compute;
}

id<MTLBlitCommandEncoder> KCommandBuffer::blitEncoder() {
    if (blit) return blit;
    endEncoder();
    blit = [metal() blitCommandEncoder];
    waitForRoles(blit, kClassTransfer);
    return blit;
}

void KCommandBuffer::beginRender(MTLRenderPassDescriptor* rp, uint32_t w, uint32_t h, bool resuming, uint32_t roles) {
    endEncoder();
    if (!resuming) {
        dump.desc = kmtlPassDumpRecording() ? rp : nil;
        dump.draws = 0;
        dump.drawsSkipped = false;
        dump.name.clear();
        if (dump.desc) {
            for (int i = 0; i < 8; i++) dump.loads[i] = rp.colorAttachments[i].loadAction;
            dump.depthLoad = rp.depthAttachment.loadAction;
        }
    }
    // A tessellated draw, or a game timestamp while zones are split (gpu_zones), suspends the pass and resumes it; a pass
    // begun before the split takes its timestamps at its end (writeTimestamp). A resumed pass keeps what it began with
    if (!resuming)
        pass.deferredStores = kmtlConfig().tessellation || (kmtlConfig().gpuZones && kmtlZoneMode() == kZonesSplit);
    if (pass.deferredStores) {
        if (!resuming) {
            for (int i = 0; i < 8; i++) pass.colorStores[i] = rp.colorAttachments[i].storeAction;
            pass.depthStore = rp.depthAttachment.storeAction;
            pass.stencilStore = rp.stencilAttachment.storeAction;
        }
        for (int i = 0; i < 8; i++)
            if (rp.colorAttachments[i].texture) rp.colorAttachments[i].storeAction = MTLStoreActionUnknown;
        if (rp.depthAttachment.texture) rp.depthAttachment.storeAction = MTLStoreActionUnknown;
        if (rp.stencilAttachment.texture) rp.stencilAttachment.storeAction = MTLStoreActionUnknown;
        pass.desc = rp;
    }
    pass.stencil = rp.stencilAttachment.texture != nil;
    order.attachments = rp.depthAttachment.texture || rp.stencilAttachment.texture;
    for (int i = 0; i < 8 && !order.attachments; i++) order.attachments = rp.colorAttachments[i].texture != nil;
    render = [metal() renderCommandEncoderWithDescriptor:rp];
    if (!render) {
        KERR_LIMIT(10, "render encoder creation failed (%ux%u)", w, h);
        return;
    }
    waitForRoles(render, roles);
    pass.width = w;
    pass.height = h;
    pass.active = true;
    bound.encodedPipeline = nullptr;
    bound.graphicsSetsDirty = ~0u;
    bound.graphicsPushDirty = true;
    bound.vertexBuffersDirty = ~0u;
    bound.viewportDirty = bound.scissorDirty = true;
    counts.passes++;
}

void KCommandBuffer::suspendRender() {
    pass.suspending = true;
    endEncoder();
    pass.suspending = false;
}

void KCommandBuffer::resumeRender() {
    MTLRenderPassDescriptor* d = [pass.desc copy];
    for (int i = 0; i < 8; i++)
        if (d.colorAttachments[i].texture)
            d.colorAttachments[i].loadAction = d.colorAttachments[i].texture.storageMode == MTLStorageModeMemoryless
                ? MTLLoadActionDontCare : MTLLoadActionLoad;
    if (d.depthAttachment.texture) d.depthAttachment.loadAction = MTLLoadActionLoad;
    if (d.stencilAttachment.texture) d.stencilAttachment.loadAction = MTLLoadActionLoad;
    beginRender(d, pass.width, pass.height, true);
    counts.passes--;
}

void KCommandBuffer::endRender() {
    endEncoder();
    pass.renderPass = nullptr;
    pass.framebuffer = nullptr;
    for (auto& d : ts.deferred) writeTimestamp(d.first, d.second);
    ts.deferred.clear();
    ts.split = false;
}

void KCommandBuffer::resetState() {
    bound.graphicsPipeline = bound.computePipeline = nullptr;
    for (auto& s : bound.graphicsSets) s = KBoundSet();
    for (auto& s : bound.computeSets) s = KBoundSet();
    for (auto& v : bound.vertexBuffers) v = VB();
    bound.indexBuffer = nil;
    bound.viewports.clear();
    bound.scissors.clear();
    bound.pushSize = 0;
    memset(bound.blendConstants, 0, sizeof(bound.blendConstants));
    bound.stencilRef[0] = bound.stencilRef[1] = 0;
    bound.depthBiasDirty = bound.blendConstantsDirty = bound.stencilRefDirty = false;
    counts.draws = counts.dispatches = counts.passes = 0;
    fx.snapshots = 0;
    bound.encodedPipeline = nullptr;
}

// ---------------------------------------------------------------------------------------------------------------
// Pools and buffers

VKFN(VkResult) vkCreateCommandPool(VkDevice device, const VkCommandPoolCreateInfo* ci, const VkAllocationCallbacks*, VkCommandPool* out) {
    KTRACE_FIRST();
    auto* p = new KCommandPool();
    p->device = (KDevice*)device;
    p->queue = p->device->queueOf(ci->queueFamilyIndex);
    *out = (VkCommandPool)p;
    return VK_SUCCESS;
}

static void dropRecording(KCommandBuffer* cb) {
    if (cb->mtl) {
        cb->dump.dropping = true;
        cb->endEncoder();
        cb->dump.dropping = false;
        cb->dump.desc = nil;
        cb->dump.name.clear();
        cb->mtl = nil;
    }
    cb->held.clear();
    cb->recorded = false;
    cb->releaseTimestamps();
}

VKFN(void) vkDestroyCommandPool(VkDevice, VkCommandPool pool, const VkAllocationCallbacks*) {
    KTRACE_FIRST();
    auto* p = (KCommandPool*)pool;
    if (!p) return;
    for (auto* cb : p->buffers) {
        dropRecording(cb);
        delete cb;
    }
    delete p;
}

VKFN(VkResult) vkResetCommandPool(VkDevice, VkCommandPool pool, VkCommandPoolResetFlags) {
    KTRACE_FIRST();
    for (auto* cb : ((KCommandPool*)pool)->buffers) dropRecording(cb);
    return VK_SUCCESS;
}

VKFN(void) vkTrimCommandPool(VkDevice, VkCommandPool, VkCommandPoolTrimFlags) {}

VKFN(VkResult) vkAllocateCommandBuffers(VkDevice device, const VkCommandBufferAllocateInfo* ai, VkCommandBuffer* out) {
    KTRACE_FIRST();
    auto* p = (KCommandPool*)ai->commandPool;
    if (ai->level != VK_COMMAND_BUFFER_LEVEL_PRIMARY) KERR_LIMIT(10, "secondary command buffers are not supported");
    for (uint32_t i = 0; i < ai->commandBufferCount; i++) {
        auto* cb = new KCommandBuffer();
        cb->device = (KDevice*)device;
        cb->queue = p->queue;
        p->buffers.push_back(cb);
        out[i] = (VkCommandBuffer)cb;
    }
    return VK_SUCCESS;
}

VKFN(void) vkFreeCommandBuffers(VkDevice, VkCommandPool pool, uint32_t n, const VkCommandBuffer* cbs) {
    KTRACE_FIRST();
    auto* p = (KCommandPool*)pool;
    for (uint32_t i = 0; i < n; i++) {
        auto* cb = (KCommandBuffer*)cbs[i];
        if (!cb) continue;
        dropRecording(cb);
        p->buffers.erase(std::remove(p->buffers.begin(), p->buffers.end(), cb), p->buffers.end());
        delete cb;
    }
}

VKFN(VkResult) vkResetCommandBuffer(VkCommandBuffer commandBuffer, VkCommandBufferResetFlags) {
    KTRACE_FIRST();
    dropRecording((KCommandBuffer*)commandBuffer);
    return VK_SUCCESS;
}

VKFN(VkResult) vkBeginCommandBuffer(VkCommandBuffer commandBuffer, const VkCommandBufferBeginInfo*) {
    KTRACE_FIRST();
    auto* cb = (KCommandBuffer*)commandBuffer;
    dropRecording(cb);
    cb->recorded = true;
    cb->labels.zones.clear();
    cb->beginCommands();
    cb->resetState();
    cb->ring.reset();
    return VK_SUCCESS;
}

VKFN(VkResult) vkEndCommandBuffer(VkCommandBuffer commandBuffer) {
    KTRACE_FIRST();
    auto* cb = (KCommandBuffer*)commandBuffer;
    if (cb->pass.active) KERR_LIMIT(10, "vkEndCommandBuffer inside a render pass");
    // The game closes every zone of a frame: one left open means a zone's end was not seen (the benchmark's postfix
    // missed a call the JIT inlined), and the encoders after it carry the wrong zone's name
    if (!cb->labels.zones.empty())
        KERR_ONCE("zone labels: %zu zones left open at the end of a recording, from \"%s\": encoder names may name the wrong zone",
                  cb->labels.zones.size(), cb->labels.zones.front().c_str());
    if (cb->mtl) cb->finish();  // held commands: at submit
    return VK_SUCCESS;
}

// ---------------------------------------------------------------------------------------------------------------
