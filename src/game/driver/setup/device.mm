// Device and queue, residency, synchronization, submission (resources/ has the memory and the objects in it).
#include "kmtl.h"

std::atomic<int64_t> g_allocatedBytes{0};
std::atomic<int64_t> g_allocatedByType[3] = {{0}, {0}, {0}};
std::atomic<int64_t> g_internalBytes{0};  // descriptor pool chunks and upload rings

// ---------------------------------------------------------------------------------------------------------------
// Residency: every heap and standalone texture lives in one residency set attached to the queue, so resources
// reached only through argument buffers are resident without per-encoder useResource calls.

// KSA_MTL_STALLS: what changed in the set since its last commit, and on which threads, for the log of a slow commit
namespace {
struct ResidencyLog {
    int adds = 0, removes = 0;
    int64_t addBytes = 0, removeBytes = 0;
    std::string threads;
};
ResidencyLog& g_res = *new ResidencyLog;  // under KDevice::residency.mutex
}  // namespace
static void noteChange(bool add, id<MTLAllocation> a) {
    if (kmtlConfig().stalls <= 0) return;
    (add ? g_res.adds : g_res.removes)++;
    (add ? g_res.addBytes : g_res.removeBytes) += (int64_t)a.allocatedSize;
    char name[64] = "";
    pthread_getname_np(pthread_self(), name, sizeof name);
    if (!name[0]) snprintf(name, sizeof name, "%p", (void*)pthread_self());
    if (g_res.threads.find(name) == std::string::npos && g_res.threads.size() < 200) g_res.threads += std::string(name) + " ";
}

void KDevice::addResident(id<MTLAllocation> a) {
    std::lock_guard<std::mutex> lock(residency.mutex);
    [residency.set addAllocation:a];
    residency.dirty = true;
    noteChange(true, a);
}

void KDevice::removeResident(id<MTLAllocation> a) {
    std::lock_guard<std::mutex> lock(residency.mutex);
    [residency.set removeAllocation:a];
    residency.dirty = true;
    noteChange(false, a);
}

void KDevice::commitResidency() {
    std::lock_guard<std::mutex> lock(residency.mutex);
    if (residency.dirty) {
        double t0 = CACurrentMediaTime();
        [residency.set commit];
        double ms = (CACurrentMediaTime() - t0) * 1000.0;
        if (kmtlDrainOn()) kmtlDrainWait("residency commit", t0, ms);
        if (kmtlConfig().stalls > 0 && ms >= kmtlConfig().stalls) {
            char name[64] = "";
            pthread_getname_np(pthread_self(), name, sizeof name);
            KLOG(0, "stall: residency commit %.1f ms on '%s': +%d (%lld MB) -%d (%lld MB), set %llu allocations; changed on %s",
                 ms, name, g_res.adds, (long long)(g_res.addBytes >> 20), g_res.removes, (long long)(g_res.removeBytes >> 20),
                 (unsigned long long)residency.set.allocationCount, g_res.threads.c_str());
        }
        g_res.adds = g_res.removes = 0; g_res.addBytes = g_res.removeBytes = 0; g_res.threads.clear();
        residency.dirty = false;
    }
}

// ---------------------------------------------------------------------------------------------------------------
// Device and queue

// A queue; null (logged) when Metal makes none
static KQueue* makeQueue(KDevice* dev, uint32_t family, NSUInteger maxBuffers, NSString* label) {
    auto* q = new KQueue();
    q->device = dev;
    q->family = family;
    q->mtl = [dev->mtl newCommandQueueWithMaxCommandBufferCount:maxBuffers];
    if (!q->mtl) {
        KERR("vkCreateDevice: %s failed", label.UTF8String);
        delete q;
        return nullptr;
    }
    q->mtl.label = label;
    [q->mtl addResidencySet:dev->residency.set];
    return q;
}

// What the device holds, freed: by vkDestroyDevice, and by vkCreateDevice when a part fails (any part may be null)
static void destroyDevice(KDevice* dev) {
    kmtlShaderPrewarmStop(dev);
    kmtlDestroyInternal(dev);
    delete dev->queue;
    delete dev->transferQueue;
    delete dev;
}

VKFN(VkResult) vkCreateDevice(VkPhysicalDevice physicalDevice, const VkDeviceCreateInfo* ci, const VkAllocationCallbacks*, VkDevice* out) {
    KTRACE_FIRST();
    auto* pd = (KPhysicalDevice*)physicalDevice;
    for (uint32_t i = 0; i < ci->enabledExtensionCount; i++) KLOG(1, "device extension: %s", ci->ppEnabledExtensionNames[i]);
    auto* dev = new KDevice();
    dev->physical = pd;
    dev->mtl = pd->mtl;
    NSError* err = nil;
    MTLResidencySetDescriptor* rd = [MTLResidencySetDescriptor new];
    rd.label = @"KSA Metal";
    rd.initialCapacity = 1024;
    dev->residency.set = [dev->mtl newResidencySetWithDescriptor:rd error:&err];
    if (!dev->residency.set) {
        KERR("vkCreateDevice: residency set failed: %s", err.description.UTF8String);
        destroyDevice(dev);
        return VK_ERROR_INITIALIZATION_FAILED;
    }
    dev->scratch = [dev->mtl newBufferWithLength:256 options:MTLResourceStorageModePrivate | MTLResourceHazardTrackingModeUntracked];
    if (!dev->scratch) {
        KERR("vkCreateDevice: scratch buffer failed");
        destroyDevice(dev);
        return VK_ERROR_INITIALIZATION_FAILED;
    }
    // Vulkan has no limit on recordings begun and not yet submitted; Metal's queue has one on its command buffers, and
    // waits for good at it. Recordings of only buffer copies take none until their submit (encoders.mm, "Held copies");
    // the limit is high for the others (measured: a high one takes no memory by itself, the open command buffers do)
    const NSUInteger maxBuffers = 16384;
    dev->queue = makeQueue(dev, 0, maxBuffers, @"KSA Metal queue");
    // A transfer-only queue family: KSA's texture streamer then uploads on its own queue
    dev->transferQueue = dev->queue ? makeQueue(dev, 1, maxBuffers, @"KSA Metal transfer queue") : nullptr;
    if (!dev->transferQueue || !kmtlInitInternal(dev)) {
        destroyDevice(dev);
        return VK_ERROR_INITIALIZATION_FAILED;
    }
    kmtlShaderPrewarm(dev);
    KLOG(1, "device created");
    *out = (VkDevice)dev;
    return VK_SUCCESS;
}

VKFN(void) vkDestroyDevice(VkDevice device, const VkAllocationCallbacks*) {
    KTRACE_FIRST_PLAIN();
    if (device) destroyDevice((KDevice*)device);
}

VKFN(void) vkGetDeviceQueue(VkDevice device, uint32_t family, uint32_t index, VkQueue* out) {
    KTRACE_FIRST();
    *out = (VkQueue)((KDevice*)device)->queueOf(family);
}

VKFN(void) vkGetDeviceQueue2(VkDevice device, const VkDeviceQueueInfo2* info, VkQueue* out) {
    KTRACE_FIRST_PLAIN();
    *out = (VkQueue)((KDevice*)device)->queueOf(info->queueFamilyIndex);
}

// A command buffer of its own after all earlier work on the queue, for a signal or a fence with no command buffer to
// carry it, and for a wait for the queue to be idle
static id<MTLCommandBuffer> afterQueueBuffer(KQueue* q) {
    id<MTLCommandBuffer> c = [q->mtl commandBuffer];
    kmtlBlitAfterAll(q->device, c);
    return c;
}

static void waitIdle(KQueue* q) {
    q->device->commitResidency();
    id<MTLCommandBuffer> cb = afterQueueBuffer(q);
    [cb commit];
    [cb waitUntilCompleted];
}

VKFN(VkResult) vkDeviceWaitIdle(VkDevice device) {
    KTRACE_FIRST();
    if (((KDevice*)device)->transferQueue) waitIdle(((KDevice*)device)->transferQueue);
    waitIdle(((KDevice*)device)->queue);
    return VK_SUCCESS;
}

VKFN(VkResult) vkQueueWaitIdle(VkQueue queue) {
    KTRACE_FIRST();
    waitIdle((KQueue*)queue);
    return VK_SUCCESS;
}

static void signalFence(KFence* f) {
    std::lock_guard<std::mutex> lock(f->m);
    f->signaled = true;
    f->cv.notify_all();
}

static void checkCommandBufferError(id<MTLCommandBuffer> cb) {
    if (cb.status == MTLCommandBufferStatusError) {
        kmtlNoteGpuError();
        KERR_LIMIT(20, "command buffer failed: %s", cb.error.description.UTF8String);
        // With KSA_MTL_GPU_ERRORS=1, which encoders ran, faulted or never started
        NSArray* infos = cb.error.userInfo[MTLCommandBufferEncoderInfoErrorKey];
        for (id<MTLCommandBufferEncoderInfo> info in infos) {
            const char* state = info.errorState == MTLCommandEncoderErrorStateCompleted ? "completed"
                : info.errorState == MTLCommandEncoderErrorStateFaulted ? "FAULTED"
                : info.errorState == MTLCommandEncoderErrorStateAffected ? "affected"
                : info.errorState == MTLCommandEncoderErrorStatePending ? "pending" : "unknown";
            KERR_LIMIT(400, "  encoder %s: %s", state, info.label.UTF8String ?: "(no label)");
        }
    }
}

// Handles in an array: bare (VkSubmitInfo) or a field of each element (VkSubmitInfo2's VkSemaphoreSubmitInfo and
// VkCommandBufferSubmitInfo), so one submission path serves both
struct KHandles {
    const void* first = nullptr;
    size_t stride = 0;
    uint32_t count = 0;
    template <typename T> T at(uint32_t i) const { return *(const T*)((const uint8_t*)first + i * stride); }
};
template <typename T> static KHandles handles(const T* p, uint32_t n) { return {p, sizeof(T), n}; }
template <typename S, typename T> static KHandles handles(const S* p, uint32_t n, T S::*field) {
    return {n ? (const void*)&(p->*field) : nullptr, sizeof(S), n};
}

// Waits on semaphores another queue signals: a command buffer that waits for the events. Metal's wait holds only its own
// command buffer: a tiny blit after it is the earlier work the following command buffers' first encoders wait for
static void waitSemaphores(KQueue* q, KHandles sems, std::vector<id<MTLCommandBuffer>>& toCommit) {
    id<MTLCommandBuffer> w = nil;
    for (uint32_t i = 0; i < sems.count; i++) {
        auto* s = (KSemaphore*)sems.at<VkSemaphore>(i);
        if (!s || !s->signaledBy || s->signaledBy == q) continue;
        if (!w) { w = [q->mtl commandBuffer]; w.label = @"semaphore wait"; }
        [w encodeWaitForEvent:s->event value:s->value];
    }
    if (!w) return;
    kmtlBlitAfterAll(q->device, w);
    toCommit.push_back(w);
}

// Signals after the submission's work: the event is raised at the end of its last command buffer
static void signalSemaphores(KQueue* q, KHandles sems, std::vector<id<MTLCommandBuffer>>& toCommit) {
    for (uint32_t i = 0; i < sems.count; i++) {
        auto* s = (KSemaphore*)sems.at<VkSemaphore>(i);
        if (!s) continue;
        if (!s->event) s->event = [q->device->mtl newSharedEvent];
        if (toCommit.empty()) toCommit.push_back(afterQueueBuffer(q));
        [toCommit.back() encodeSignalEvent:s->event value:++s->value];
        s->signaledBy = q;
    }
}

// The submission: handlesOf(s, &waits, &commandBuffers, &signals) gives submission s's handles
template <typename F> static VkResult submit(VkQueue queue, uint32_t submitCount, VkFence fence, F handlesOf) {
    auto* q = (KQueue*)queue;
    q->device->commitResidency();
    std::unique_lock<std::mutex> lock(q->submitMutex, std::defer_lock);
    {
        KStallTimer stall("submit lock");
        lock.lock();
    }
    std::vector<id<MTLCommandBuffer>> toCommit;
    for (uint32_t s = 0; s < submitCount; s++) {
        KHandles waits, cbs, signals;
        handlesOf(s, &waits, &cbs, &signals);
        waitSemaphores(q, waits, toCommit);
        for (uint32_t i = 0; i < cbs.count; i++) {
            auto* cb = (KCommandBuffer*)cbs.at<VkCommandBuffer>(i);
            if (!cb->recorded) {
                if (cb->submittedOnce) KERR_LIMIT(10, "command buffer %p submitted again without re-recording (unsupported)", cb);
                continue;
            }
            if (cb->mtl) {
                cb->endEncoder();
            } else {  // only held copies, or nothing: one Metal command buffer for all such recordings in a row
                cb->metal();
                for (; i + 1 < cbs.count; i++) {
                    auto* next = (KCommandBuffer*)cbs.at<VkCommandBuffer>(i + 1);
                    if (next == cb || !next->recorded || next->mtl || !next->ts.writes.empty()) break;
                    cb->takeHeld(next);
                }
                cb->finish();
            }
            [cb->mtl addCompletedHandler:^(id<MTLCommandBuffer> c) { checkCommandBufferError(c); kmtlNoteGpuTime(c); }];
            cb->submitTimestamps(cb->mtl);
            toCommit.push_back(cb->mtl);
            kmtlCountWork(cb->counts.draws, cb->counts.dispatches, cb->counts.passes);
            cb->mtl = nil;
            cb->recorded = false;
            cb->submittedOnce = true;
        }
        signalSemaphores(q, signals, toCommit);
    }
    if (fence) {
        // Every command buffer completes after the work before it (its first encoders, or a tiny blit, wait for all of
        // it), so the last one completing means all did
        auto* f = (KFence*)fence;
        if (toCommit.empty()) toCommit.push_back(afterQueueBuffer(q));
        [toCommit.back() addCompletedHandler:^(id<MTLCommandBuffer>) { signalFence(f); }];
    }
    if (kmtlConfig().stalls > 0) {
        // KSA_MTL_STALLS: command buffers that started on the GPU long after they were committed
        double now = CACurrentMediaTime();
        uint32_t family = q->family;
        for (id<MTLCommandBuffer> cb : toCommit) {
            NSString* label = cb.label;
            [cb addCompletedHandler:^(id<MTLCommandBuffer> c) {
                double delay = (c.GPUStartTime - now) * 1000.0, run = (c.GPUEndTime - c.GPUStartTime) * 1000.0;
                if (c.GPUStartTime > 0 && delay >= 2 * kmtlConfig().stalls)
                    KLOG(0, "stall: gpu start %.1f ms after commit (ran %.1f ms) queue %u '%s' at %.3f present %llu", delay,
                         run, family, label ? label.UTF8String : "", now, (unsigned long long)kmtlPresentCount());
            }];
        }
    }
    {
        KStallTimer stall("commit");
        for (id<MTLCommandBuffer> cb : toCommit) [cb commit];
    }
    return VK_SUCCESS;
}

VKFN(VkResult) vkQueueSubmit(VkQueue queue, uint32_t submitCount, const VkSubmitInfo* submits, VkFence fence) {
    KTRACE_FIRST();
    KStallTimer stall("vkQueueSubmit");
    return submit(queue, submitCount, fence, [&](uint32_t s, KHandles* waits, KHandles* cbs, KHandles* signals) {
        const VkSubmitInfo& si = submits[s];
        *waits = handles(si.pWaitSemaphores, si.waitSemaphoreCount);
        *cbs = handles(si.pCommandBuffers, si.commandBufferCount);
        *signals = handles(si.pSignalSemaphores, si.signalSemaphoreCount);
    });
}

VKFN(VkResult) vkQueueSubmit2(VkQueue queue, uint32_t submitCount, const VkSubmitInfo2* submits, VkFence fence) {
    KTRACE_FIRST();
    KStallTimer stall("vkQueueSubmit2");
    return submit(queue, submitCount, fence, [&](uint32_t s, KHandles* waits, KHandles* cbs, KHandles* signals) {
        const VkSubmitInfo2& si = submits[s];
        *waits = handles(si.pWaitSemaphoreInfos, si.waitSemaphoreInfoCount, &VkSemaphoreSubmitInfo::semaphore);
        *cbs = handles(si.pCommandBufferInfos, si.commandBufferInfoCount, &VkCommandBufferSubmitInfo::commandBuffer);
        *signals = handles(si.pSignalSemaphoreInfos, si.signalSemaphoreInfoCount, &VkSemaphoreSubmitInfo::semaphore);
    });
}

// ---------------------------------------------------------------------------------------------------------------
// Fences and semaphores

VKFN(VkResult) vkCreateFence(VkDevice, const VkFenceCreateInfo* ci, const VkAllocationCallbacks*, VkFence* out) {
    KTRACE_FIRST();
    auto* f = new KFence();
    f->signaled = (ci->flags & VK_FENCE_CREATE_SIGNALED_BIT) != 0;
    *out = (VkFence)f;
    return VK_SUCCESS;
}

VKFN(void) vkDestroyFence(VkDevice, VkFence fence, const VkAllocationCallbacks*) {
    KTRACE_FIRST_PLAIN();
    // A completion handler may still hold it; fences are tiny, so leak those that are pending
    auto* f = (KFence*)fence;
    if (!f) return;
    std::unique_lock<std::mutex> lock(f->m);
    if (f->signaled) { lock.unlock(); delete f; }
}

VKFN(VkResult) vkResetFences(VkDevice, uint32_t n, const VkFence* fences) {
    KTRACE_FIRST();
    for (uint32_t i = 0; i < n; i++) {
        auto* f = (KFence*)fences[i];
        std::lock_guard<std::mutex> lock(f->m);
        f->signaled = false;
    }
    return VK_SUCCESS;
}

VKFN(VkResult) vkGetFenceStatus(VkDevice, VkFence fence) {
    KTRACE_FIRST_PLAIN();
    auto* f = (KFence*)fence;
    std::lock_guard<std::mutex> lock(f->m);
    return f->signaled ? VK_SUCCESS : VK_NOT_READY;
}

VKFN(VkResult) vkWaitForFences(VkDevice, uint32_t n, const VkFence* fences, VkBool32 waitAll, uint64_t timeout) {
    KTRACE_FIRST();
    KStallTimer stall("vkWaitForFences");
    auto deadline = std::chrono::steady_clock::now() +
        std::chrono::nanoseconds(timeout > (uint64_t)INT64_MAX / 2 ? (uint64_t)INT64_MAX / 2 : timeout);
    if (waitAll || n == 1) {
        for (uint32_t i = 0; i < n; i++) {
            auto* f = (KFence*)fences[i];
            std::unique_lock<std::mutex> lock(f->m);
            if (!f->cv.wait_until(lock, deadline, [f] { return f->signaled; })) return VK_TIMEOUT;
        }
        return VK_SUCCESS;
    }
    while (true) {
        for (uint32_t i = 0; i < n; i++) {
            auto* f = (KFence*)fences[i];
            std::lock_guard<std::mutex> lock(f->m);
            if (f->signaled) return VK_SUCCESS;
        }
        if (std::chrono::steady_clock::now() >= deadline) return VK_TIMEOUT;
        usleep(100);
    }
}

VKFN(VkResult) vkCreateSemaphore(VkDevice, const VkSemaphoreCreateInfo*, const VkAllocationCallbacks*, VkSemaphore* out) {
    KTRACE_FIRST();
    *out = (VkSemaphore) new KSemaphore();
    return VK_SUCCESS;
}

VKFN(void) vkDestroySemaphore(VkDevice, VkSemaphore s, const VkAllocationCallbacks*) {
    KTRACE_FIRST_PLAIN();
    delete (KSemaphore*)s;
}
