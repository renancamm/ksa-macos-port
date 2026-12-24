// KSA Metal's tests, which run without the game (README.md in this folder):
//
//   ksa-metal-tests smoke
//       The driver on its own: an instance, a device, buffers in host-visible memory, a command buffer that fills one
//       and copies it into the other, a submit and a fence, and the copy read back. Then more recordings than Metal's
//       queue takes command buffers, begun before one submit, each copying a word on by two.
//   ksa-metal-tests msl
//       The text rewrites of translated MSL (shaders/mslpatch.cpp) on small shaders written for them: each rewrite
//       where its pattern is, and the text unchanged where it isn't.
//   ksa-metal-tests frame-rate
//       The Frame Rate section's controller (presentation/framerate.h) on frames of its own, each scene a load of the
//       frame and its level: the levels and rate steps it chose, against what each scene needs.
//   ksa-metal-tests corpus [--update] [--out <dir>] <corpus>
//       Every translation of a shader corpus (KSA_MTL_SHADER_CORPUS) again: its key from the recorded inputs (the
//       record holds everything that shapes it), its MSL against the recorded one, and Metal's compile of it. A changed
//       translation goes to <dir> as <key>.recorded.txt and <key>.now.txt (the entry point and flags, then the MSL);
//       --update records it instead.
//
// Exits with 1 when a test fails.
#include "presentation/framerate.h"
#include "shaders/mslpatch.h"
#include "shaders/translate.h"
#include <deque>
#include <functional>
#include <mach-o/dyld.h>
#include <sys/stat.h>
#include <unistd.h>
#include <thread>

static int fail(const char* what) {
    fprintf(stderr, "FAILED: %s\n", what);
    return 1;
}

// The MSL rewrites, on shaders written for the test
static bool expect(bool ok, const char* what) {
    if (!ok) fprintf(stderr, "FAILED: msl: %s\n", what);
    return ok;
}

static int msl() {
    bool ok = true;
    // A kernel: no fragment function, no ray queries
    const std::string kernel = R"(#include <metal_stdlib>
using namespace metal;

kernel void main0(device float* out [[buffer(0)]])
{
    out[0] = 1.0;
}
)";

    // Selection-free states: a fragment shader whose only stores are to the selection mask
    const std::string fragment = R"(#include <metal_stdlib>
using namespace metal;

fragment float4 main0(texture2d<float, access::write> selectedMap [[texture(0)]], float4 pos [[position]])
{
    selectedMap.write(float4(1.0), uint2(pos.xy));
    return float4(0.0);
}
)";
    ok &= expect(kmtlMslStoresOnlySelection(fragment), "selection-free: stores only to the selection mask");
    std::string atomics = fragment;
    atomics.insert(atomics.find("    return"),
                   "    atomic_thread_fence(mem_flags::mem_device, memory_order_seq_cst);\n");
    ok &= expect(!kmtlMslStoresOnlySelection(atomics), "selection-free: not with atomics");
    const std::string freed = kmtlMslWithoutSelectionStores(fragment);
    ok &= expect(freed.find("selectedMap.write(") == std::string::npos &&
                     freed.find("    return float4(0.0);") != std::string::npos &&
                     freed.find("uint2(pos.xy)") == std::string::npos,
                 "selection-free: the store taken out, the rest kept");
    std::string twice = fragment;
    twice.insert(twice.find("    return"),
                 "    if (pos.x > 1.0) { s.selectedMap.write(float4(f(1.0, 2.0)), uint2(pos.xy)); }\n");
    const std::string freedTwice = kmtlMslWithoutSelectionStores(twice);
    ok &= expect(freedTwice.find("selectedMap.write(") == std::string::npos &&
                     freedTwice.find("if (pos.x > 1.0) { ; }") != std::string::npos,
                 "selection-free: every store, a qualified one inside a block too, its ';' left");
    std::string loose = fragment;
    loose.insert(loose.find("    return"),
                 "    if (pos.y > 1.0)\n        selectedMap.write(float4(0.5), uint2(pos.xy));\n");
    ok &= expect(kmtlMslWithoutSelectionStores(loose).find("if (pos.y > 1.0)\n        ;") != std::string::npos,
                 "selection-free: a store under an if without braces leaves an empty statement");
    std::string unended = fragment;
    unended.replace(unended.find("uint2(pos.xy));"), 15, "uint2(pos.xy))");
    ok &= expect(kmtlMslWithoutSelectionStores(unended).empty(), "selection-free: none for a store it can't take out");
    std::string discards = fragment;
    discards.insert(discards.find("    return"), "    discard_fragment();\n");
    ok &= expect(kmtlMslStoresOnlySelection(discards), "selection-free: also with a discard (the stores alone go)");
    ok &= expect(kmtlMslWithoutSelectionStores(kernel).empty(), "selection-free: none without a fragment function");

    // A shader override takes the translation's specialization values
    const std::string translated = "constant int kSteps_tmp [[function_constant(0)]];\n"
                                   "constant int kSteps = is_function_constant_defined(kSteps_tmp) ? kSteps_tmp : 4;\n";
    const std::string replacement = "constant int kSteps_tmp [[function_constant(0)]];\n"
                                    "constant int kSteps = is_function_constant_defined(kSteps_tmp) ? kSteps_tmp : 1;\n"
                                    "// the replacement's own code\n";
    ok &= expect(kmtlMslKeepSpecialization(replacement, translated) == translated + "// the replacement's own code\n",
                 "overrides: the translation's specialization value");

    // Half-float image writes rounded to nearest: the named image's writes, nested calls kept whole, others left
    const std::string writes = "    spvDescriptorSet2.hist.write(float4(mix(a, b, c), v[i]), uint2(p));\n"
                               "    spvDescriptorSet2.history.write(v, uint2(p));\n"
                               "    myhist.write(v, uint2(p));\n"
                               "    hist[i].write(v, uint2(p));\n"
                               "    hist.write(v)\n";
    ok &= expect(kmtlMslRoundHalfWrites(writes, {"hist"}) ==
                     "    spvDescriptorSet2.hist.write(float4(half4(clamp(float4(mix(a, b, c), v[i]), -65504.0, 65504.0))), uint2(p));\n"
                     "    spvDescriptorSet2.history.write(v, uint2(p));\n"
                     "    myhist.write(v, uint2(p));\n"
                     "    hist[i].write(v, uint2(p));\n"
                     "    hist.write(v)\n",
                 "half writes: the named image's value rounded through half4; other images, arrays and malformed calls as they are");

    // Ray tracing: a trace as SPIRV-Cross writes it becomes an intersector call; a kernel without traces stays as it is
    const std::string trace = R"(#include <metal_stdlib>
using namespace metal;

intersection_params spvMakeIntersectionParams(uint flags)
{
    intersection_params ip;
    return ip;
}

kernel void main0(raytracing::instance_acceleration_structure as [[buffer(0)]], device float* out [[buffer(1)]])
{
    raytracing::intersection_query<raytracing::instancing, raytracing::triangle_data> rq;
    rq.reset(ray(float3(0.0), float3(0.0, 0.0, 1.0), 0.001, 100.0), as, 255u, spvMakeIntersectionParams(1u));
    bool _20 = rq.next();
    uint _21 = uint(rq.get_committed_intersection_type());
    out[0] = rq.get_committed_distance();
}
)";
    std::string traced = kmtlMslRtIntersectors(trace);
    ok &= expect(traced.find("_ksaRay0 = _ksaRay0_x.intersect(ray(_ksaRay0_o, _ksaRay0_d, 0.001, 100.0), as, 255u);") != std::string::npos &&
                     traced.find("ksaConfigIntersector(_ksaRay0_x, 1u);") != std::string::npos,
                 "intersectors: the trace is one intersect call");
    ok &= expect(traced.find("bool _20 = false;") != std::string::npos && traced.find("uint _21 = uint(_ksaRay0.type);") != std::string::npos &&
                     traced.find("out[0] = _ksaRay0.distance;") != std::string::npos && traced.find("rq.") == std::string::npos,
                 "intersectors: the query's results read from the intersection");
    ok &= expect(kmtlMslRtIntersectors(kernel) == kernel, "intersectors: nothing to rewrite");

    // Tessellation: a struct's fields
    std::vector<std::string> names;
    std::vector<std::string> types = kmtlMslStructFields("struct Out\n{\n    float4 pos [[position]];\n    float2 uv;\n};\n", "Out", &names);
    ok &= expect(types == std::vector<std::string>{"float4", "float2"} && names == std::vector<std::string>{"pos", "uv"},
                 "struct fields: types and names");
    return ok ? 0 : 1;
}

// A device on the Mac's GPU, without a window
static bool makeDevice(VkInstance* instance, VkPhysicalDevice* physical, VkDevice* device) {
    VkApplicationInfo app{VK_STRUCTURE_TYPE_APPLICATION_INFO};
    app.apiVersion = VK_API_VERSION_1_3;
    VkInstanceCreateInfo ici{VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    ici.pApplicationInfo = &app;
    if (vkCreateInstance(&ici, nullptr, instance) != VK_SUCCESS) return false;
    uint32_t n = 1;
    if (vkEnumeratePhysicalDevices(*instance, &n, physical) < 0 || n == 0) return false;
    float priority = 1;
    VkDeviceQueueCreateInfo qci{VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO};
    qci.queueCount = 1;
    qci.pQueuePriorities = &priority;
    VkDeviceCreateInfo dci{VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO};
    dci.queueCreateInfoCount = 1;
    dci.pQueueCreateInfos = &qci;
    return vkCreateDevice(*physical, &dci, nullptr, device) == VK_SUCCESS;
}

// A buffer of <size> bytes in host-visible memory, mapped
static bool hostBuffer(VkPhysicalDevice physical, VkDevice device, VkDeviceSize size, VkBuffer* buffer, VkDeviceMemory* memory,
                       uint32_t** mapped) {
    VkBufferCreateInfo bci{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bci.size = size;
    bci.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    if (vkCreateBuffer(device, &bci, nullptr, buffer) != VK_SUCCESS) return false;
    VkMemoryRequirements req;
    vkGetBufferMemoryRequirements(device, *buffer, &req);
    VkPhysicalDeviceMemoryProperties props;
    vkGetPhysicalDeviceMemoryProperties(physical, &props);
    const VkMemoryPropertyFlags want = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    uint32_t type = UINT32_MAX;
    for (uint32_t i = 0; i < props.memoryTypeCount && type == UINT32_MAX; i++)
        if ((req.memoryTypeBits & (1u << i)) && (props.memoryTypes[i].propertyFlags & want) == want) type = i;
    if (type == UINT32_MAX) return false;
    VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.allocationSize = req.size;
    mai.memoryTypeIndex = type;
    return vkAllocateMemory(device, &mai, nullptr, memory) == VK_SUCCESS &&
           vkBindBufferMemory(device, *buffer, *memory, 0) == VK_SUCCESS &&
           vkMapMemory(device, *memory, 0, size, 0, (void**)mapped) == VK_SUCCESS;
}

// More recordings begun than Metal's queue takes command buffers (KSA's mesh atlases begin one per copy), in one submit:
// each copies a word of the buffer on to the next word and that one on again, so the first word reaches the last only when
// the copies run in order, within a recording and from one to the next. A few recordings also fill, before or after
// their copies, and the last is empty
static bool manyCopies(VkDevice device, VkQueue queue, VkCommandPool pool, VkBuffer buffer, uint32_t* words) {
    const uint32_t count = 20000, other = 5000;
    memset(words, 0, (2 * count + 1) * 4);
    words[0] = 0x4b534131u;
    std::vector<VkCommandBuffer> cbs(count);
    VkCommandBufferAllocateInfo cai{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    cai.commandPool = pool;
    cai.commandBufferCount = count;
    if (vkAllocateCommandBuffers(device, &cai, cbs.data()) != VK_SUCCESS) return false;
    VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkMemoryBarrier barrier{VK_STRUCTURE_TYPE_MEMORY_BARRIER};
    barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT;
    for (uint32_t i = 0; i < count; i++) {
        vkBeginCommandBuffer(cbs[i], &begin);
        if (i % other == other - 2) {  // the word replaced, by a fill before its copy
            vkCmdFillBuffer(cbs[i], buffer, i * 8, 4, 0x4b534132u + i / other);
            vkCmdPipelineBarrier(cbs[i], VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &barrier, 0, nullptr, 0, nullptr);
        }
        for (uint32_t k = 2 * i; k < 2 * i + 2; k++) {
            VkBufferCopy region{k * 4, (k + 1) * 4, 4};
            vkCmdCopyBuffer(cbs[i], buffer, buffer, 1, &region);
            vkCmdPipelineBarrier(cbs[i], VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &barrier, 0, nullptr, 0, nullptr);
        }
        if (i % other == other / 2) {  // a copy, then other work: the word filled over after it was copied on
            vkCmdFillBuffer(cbs[i], buffer, i * 8, 4, 7);
            vkCmdPipelineBarrier(cbs[i], VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &barrier, 0, nullptr, 0, nullptr);
        }
        if (vkEndCommandBuffer(cbs[i]) != VK_SUCCESS) return false;
    }
    VkCommandBuffer empty;
    cai.commandBufferCount = 1;
    if (vkAllocateCommandBuffers(device, &cai, &empty) != VK_SUCCESS) return false;
    vkBeginCommandBuffer(empty, &begin);
    vkEndCommandBuffer(empty);
    cbs.push_back(empty);
    VkFenceCreateInfo fci{VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence;
    vkCreateFence(device, &fci, nullptr, &fence);
    VkSubmitInfo submit{VK_STRUCTURE_TYPE_SUBMIT_INFO};
    submit.commandBufferCount = (uint32_t)cbs.size();
    submit.pCommandBuffers = cbs.data();
    if (vkQueueSubmit(queue, 1, &submit, fence) != VK_SUCCESS) return false;
    if (vkWaitForFences(device, 1, &fence, VK_TRUE, 10ull * 1000 * 1000 * 1000) != VK_SUCCESS) return false;
    vkDestroyFence(device, fence, nullptr);
    uint32_t want = 0x4b534131u;
    for (uint32_t k = 0; k <= 2 * count; k++) {
        uint32_t i = k / 2;
        bool first = k % 2 == 0 && i < count;  // the word its recording's first copy reads
        if (first && i % other == other - 2) want = 0x4b534132u + i / other;
        uint32_t is = first && i % other == other / 2 ? 7 : want;
        if (words[k] == is) continue;
        fprintf(stderr, "word %u of %u: %08x, not %08x\n", k, 2 * count, words[k], is);
        return false;
    }
    return true;
}

static int smoke() {
    VkInstance instance;
    VkPhysicalDevice physical;
    VkDevice device;
    if (!makeDevice(&instance, &physical, &device)) return fail("no instance or device");
    const VkDeviceSize size = 1 << 20;
    VkBuffer a, b;
    VkDeviceMemory am, bm;
    uint32_t *ap, *bp;
    if (!hostBuffer(physical, device, size, &a, &am, &ap) || !hostBuffer(physical, device, size, &b, &bm, &bp))
        return fail("no host-visible buffers");
    memset(bp, 0, size);

    VkQueue queue;
    vkGetDeviceQueue(device, 0, 0, &queue);
    VkCommandPoolCreateInfo pci{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    VkCommandPool pool;
    if (vkCreateCommandPool(device, &pci, nullptr, &pool) != VK_SUCCESS) return fail("no command pool");
    VkCommandBufferAllocateInfo cai{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    cai.commandPool = pool;
    cai.commandBufferCount = 1;
    VkCommandBuffer cb;
    if (vkAllocateCommandBuffers(device, &cai, &cb) != VK_SUCCESS) return fail("no command buffer");
    VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    vkBeginCommandBuffer(cb, &begin);
    vkCmdFillBuffer(cb, a, 0, size, 0x4b53414du);
    VkMemoryBarrier barrier{VK_STRUCTURE_TYPE_MEMORY_BARRIER};
    barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &barrier, 0, nullptr, 0, nullptr);
    VkBufferCopy region{0, 0, size / 2};
    vkCmdCopyBuffer(cb, a, b, 1, &region);
    if (vkEndCommandBuffer(cb) != VK_SUCCESS) return fail("the command buffer did not end");
    VkFenceCreateInfo fci{VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence;
    vkCreateFence(device, &fci, nullptr, &fence);
    VkSubmitInfo submit{VK_STRUCTURE_TYPE_SUBMIT_INFO};
    submit.commandBufferCount = 1;
    submit.pCommandBuffers = &cb;
    if (vkQueueSubmit(queue, 1, &submit, fence) != VK_SUCCESS) return fail("the submit failed");
    if (vkWaitForFences(device, 1, &fence, VK_TRUE, 10ull * 1000 * 1000 * 1000) != VK_SUCCESS) return fail("the fence never signalled");
    for (VkDeviceSize i = 0; i < size / 4; i++) {
        uint32_t want = i < size / 8 ? 0x4b53414du : 0;
        if (bp[i] != want) {
            fprintf(stderr, "word %llu is %08x, not %08x\n", (unsigned long long)i, bp[i], want);
            return fail("the copy reads back wrong");
        }
    }
    vkDestroyFence(device, fence, nullptr);
    if (!manyCopies(device, queue, pool, a, ap)) return fail("copies recorded one a command buffer read back wrong");
    vkDestroyCommandPool(device, pool, nullptr);
    vkDestroyBuffer(device, a, nullptr);
    vkDestroyBuffer(device, b, nullptr);
    vkFreeMemory(device, am, nullptr);
    vkFreeMemory(device, bm, nullptr);
    vkDestroyDevice(device, nullptr);
    vkDestroyInstance(instance, nullptr);
    printf("smoke: a fill and a copy on the GPU read back right, and 40,000 copies in 20,000 recordings, in order\n");
    return 0;
}

static void writeFile(const std::string& path, const std::string& data) {
    if (FILE* f = fopen(path.c_str(), "wb")) {
        fwrite(data.data(), 1, data.size(), f);
        fclose(f);
    }
}

static int corpus(const std::string& dir, const std::string& outDir, bool update) {
    std::vector<uint64_t> keys = kmtlCorpusKeys(dir);
    if (keys.empty()) return fail(("no shader corpus in " + dir).c_str());
    VkInstance instance;
    VkPhysicalDevice physical;
    VkDevice device;
    if (!makeDevice(&instance, &physical, &device)) return fail("no instance or device");
    auto* dev = (KDevice*)device;
    std::string presets = kmtlConfig().spec ? kmtlConfig().spec : "";

    std::mutex m;
    std::vector<std::string> failed, changed;
    std::atomic<size_t> next{0}, skipped{0};
    auto t0 = std::chrono::steady_clock::now();
    auto work = [&] {
        for (size_t i; (i = next++) < keys.size();) {
            @autoreleasepool {
                char name[17];
                snprintf(name, sizeof(name), "%016llx", (unsigned long long)keys[i]);
                auto e = std::make_unique<KCorpusEntry>();
                std::string err;
                auto failure = [&](const std::string& what) {
                    std::lock_guard<std::mutex> lock(m);
                    failed.push_back(std::string(name) + ": " + what);
                };
                if (!kmtlCorpusLoad(dir, keys[i], e.get(), &err)) {
                    failure(err);
                    continue;
                }
                // Recorded with other settings: its translation here would differ
                if (e->constantArgumentBuffers != kmtlConfig().shaderConstantMemory ||
                    e->unlitShadowSkip != kmtlConfig().skipShadowsOnUnlitSides ||
                    e->sharedShadowSamples != kmtlConfig().sharedShadowSamples ||
                    e->simplerLightUnderClouds != kmtlConfig().simplerLightUnderClouds ||
                    e->simplerDistantClutter != kmtlConfig().simplerDistantClutter || e->specPresets != presets) {
                    skipped++;
                    continue;
                }
                KPipelineLayout* layout = e->hasLayout ? &e->layout : nullptr;
                const VkSpecializationInfo* spec = e->hasSpec ? &e->spec : nullptr;
                if (kmtlTranslationKey(&e->module, e->entry.c_str(), e->model, layout, spec, e->options) != e->key) {
                    failure("its key differs: the record leaves out an input, or the translator changed its version "
                            "(record the corpus again)");
                    continue;
                }
                KTranslated now;
                if (!kmtlTranslate(&e->module, e->entry.c_str(), e->model, layout, spec, e->options, &now, &err)) {
                    failure(err);
                    continue;
                }
                std::string was = kmtlTranslatedText(e->recorded), is = kmtlTranslatedText(now);
                if (was != is) {
                    if (update) {
                        writeFile(dir + "/" + name + ".out", is);
                    } else {
                        mkdir(outDir.c_str(), 0755);
                        writeFile(outDir + "/" + name + ".recorded.txt", was);
                        writeFile(outDir + "/" + name + ".now.txt", is);
                    }
                    std::lock_guard<std::mutex> lock(m);
                    changed.push_back(name);
                }
                id<MTLLibrary> lib = kmtlCompileStageMSL(dev, now.msl, &err);
                if (!lib) {
                    failure("Metal's compile failed: " + err.substr(0, 400));
                } else if (![lib newFunctionWithName:[NSString stringWithUTF8String:now.entry.c_str()]]) {
                    failure("no function " + now.entry);
                }
            }
        }
    };
    std::vector<std::thread> threads;
    for (unsigned t = 0; t < std::max(1u, std::thread::hardware_concurrency()); t++) threads.emplace_back(work);
    for (auto& t : threads) t.join();
    double seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - t0).count();

    std::sort(failed.begin(), failed.end());
    for (auto& f : failed) fprintf(stderr, "  %s\n", f.c_str());
    printf("corpus: %zu translations in %.1f s: %zu changed, %zu failed, %zu recorded with other settings (skipped)\n",
           keys.size(), seconds, changed.size(), failed.size(), skipped.load());
    if (!changed.empty())
        printf("  %s\n", update ? "the changed ones are recorded now" : ("the changed ones, before and now: " + outDir).c_str());
    vkDestroyDevice(device, nullptr);
    vkDestroyInstance(instance, nullptr);
    if (skipped.load() == keys.size()) return fail("every translation was recorded with other settings: nothing compared");
    return failed.empty() && (changed.empty() || update) ? 0 : 1;
}

// The Frame Rate section's controller (presentation/framerate.h) on frames of its own: each frame's GPU time from a load
// of the frame and its level, which arrives two frames after the frame begins, as the game's presents complete; Steady
// Frame Rate's steps at 60, 40 and 30 FPS on a 120 Hz display, the lowest level that of MetalFX Temporal on a Retina
// display (43), the GPU's clock known
namespace {
struct Run {
    uint32_t changes = 0, rateSteps = 0, level = kDynamicParts;
    double frameMs = 0;
    std::vector<uint32_t> levels;  // each frame's
    std::vector<double> rates;     // each frame's frame time
    std::vector<bool> between;     // each frame's: interpolated
    uint32_t interpolationOn = 0;  // times interpolation went on
};

// Frame interpolation: allowed (the row on, at 60 on a 120 Hz display), its own GPU time, and whether a frame shown
// while interpolating comes late (a window: the window server's delay)
struct Interpolation {
    bool allowed = false;
    double ms = 3.5;
    bool lateWhileOn = false;
    uint32_t lateEvery = 1;  // of the frames while on, every this many late
    bool levels = true;      // Dynamic Resolution on
};

// A frame's GPU time: what stays at every level and what follows the pixels, at the full size
using Load = std::function<void(uint64_t frame, double* fixed, double* pixels)>;

Run simulate(uint64_t frames, const Load& load, Interpolation ip = {}) {
    const double steps[] = {1000.0 / 60, 25.0, 1000.0 / 30};
    KFrameRateController c;
    if (ip.levels) c.start(43, true, true);
    else c.start(kDynamicParts, false, true);
    std::deque<KFrameRateController::Sample> inFlight;
    std::deque<KFrameRateController::Sample> done;  // the newest first
    uint32_t level = kDynamicParts;
    int step = 0;
    Run run;
    uint32_t noise = 12345;
    bool interpolating = false;
    std::deque<bool> late;  // the last frames' shown late, the newest first
    for (uint64_t i = 0; i < frames; i++) {
        KFrameRateController::Sample samples[KFrameRateController::kSamples];
        KFrameRateController::Frame f;
        f.samples = samples;
        for (const auto& s : done) {
            if (f.count == KFrameRateController::kSamples) break;
            samples[f.count++] = s;
        }
        f.level = level;
        f.frameMs = steps[step];
        f.slowerMs = step < 2 ? steps[step + 1] : 0;
        f.fasterMs = step > 0 ? steps[step - 1] : 0;
        f.clockKnown = true;
        f.interpolationAllowed = ip.allowed && step == 0;
        f.interpolationMs = ip.ms;
        uint32_t lateFrames = 0;
        for (bool l : late) lateFrames += l;
        f.lateShare = late.size() >= 8 ? (double)lateFrames / late.size() : 0;
        KFrameRateController::Decision d = c.frame(f);
        if (d.rate) { step += d.rate; run.rateSteps++; }
        if (d.interpolate && !interpolating) run.interpolationOn++;
        interpolating = d.interpolate;
        late.push_front(interpolating && ip.lateWhileOn && i % ip.lateEvery == 0);
        if (late.size() > 16) late.pop_back();
        if (d.level != level) run.changes++;
        level = d.level;
        double fixed = 0, pixels = 0;
        load(i, &fixed, &pixels);
        noise = noise * 1103515245 + 12345;
        double r = (double)level / kDynamicParts;
        double ms = (fixed + pixels * r * r) * (0.98 + 0.04 * ((noise >> 16) & 0x7fff) / 32767.0);
        inFlight.push_back({level, ms, ms});
        if (inFlight.size() > 2) {
            done.push_front(inFlight.front());
            inFlight.pop_front();
            if (done.size() > KFrameRateController::kSamples) done.pop_back();
        }
        run.levels.push_back(level);
        run.rates.push_back(steps[step]);
        run.between.push_back(interpolating);
    }
    run.level = level;
    run.frameMs = steps[step];
    return run;
}

bool check(bool ok, const char* scene, const char* what) {
    if (!ok) fprintf(stderr, "FAILED: frame-rate: %s: %s\n", scene, what);
    return ok;
}
}  // namespace

static int frameRate() {
    bool ok = true;
    const double at60 = 1000.0 / 60;
    // Light: 10 ms at the full size, under the target (15 ms): the full size all along
    Run light = simulate(3000, [](uint64_t, double* f, double* p) { *f = 4; *p = 6; });
    ok &= check(light.changes == 0 && light.rateSteps == 0, "light", "a level or rate changed");
    // Heavy in pixels: 20 ms at the full size, 4 of them fixed: down within a few frames to a level that holds 60
    // (48-52: 13-14.6 ms), and there, without pumping
    Run heavy = simulate(3000, [](uint64_t, double* f, double* p) { *f = 4; *p = 16; });
    ok &= check(heavy.levels[20] < kDynamicParts, "heavy", "not down within 20 frames");
    ok &= check(heavy.level >= 48 && heavy.level <= 52, "heavy", "not at a level that just holds the rate");
    ok &= check(heavy.changes <= 6 && heavy.rateSteps == 0, "heavy", "the level pumps or the rate stepped");
    // Bursts: 12 ms at the full size, and every 5-16 frames two frames 6.5 ms longer (the terrain's recompute when its
    // mesh snaps, the same at every level): no level change
    Run bursts = simulate(3000, [](uint64_t i, double* f, double* p) {
        static uint64_t next = 7;
        static uint32_t r = 99;
        *f = 4; *p = 8;
        if (i == next || i == next + 1) *f += 6.5;
        if (i == next + 1) { r = r * 1103515245 + 12345; next += 5 + (r >> 16) % 12; }
    });
    ok &= check(bursts.changes == 0 && bursts.rateSteps == 0, "bursts", "two slow frames in a row changed the level");
    // Bound by what no level reduces: 18 ms at the full size, 16 of them fixed. The lowest level doesn't hold 60: the
    // rate steps to 40 once, where the full size holds, and stays (the lowest expected at 13.1 ms, over the 12.75 a
    // faster step needs)
    Run fixedBound = simulate(3000, [](uint64_t, double* f, double* p) { *f = 16; *p = 2; });
    ok &= check(fixedBound.rateSteps == 1 && fixedBound.frameMs == 25.0, "fixed", "not one step to 40");
    ok &= check(fixedBound.level == kDynamicParts, "fixed", "not back at the full size at 40");
    // A heavy moment that passes: 24 ms at the full size for 600 frames (the lowest level holds 60), then 12: back at
    // the full size within 120 frames, at 60 all along
    Run passes = simulate(1500, [](uint64_t i, double* f, double* p) { *f = 4; *p = i < 600 ? 20 : 8; });
    ok &= check(passes.levels[590] <= 48, "passes", "not down in the heavy part");
    ok &= check(passes.levels[720] == kDynamicParts && passes.level == kDynamicParts, "passes",
                "not back at the full size");
    ok &= check(passes.rateSteps == 0 && passes.frameMs == at60, "passes", "the rate stepped");
    // Heavier than the lowest level holds at 60 for 900 frames (26 ms, mostly fixed), then light: down to 40, and back
    // to 60 once the lowest is expected to hold it
    Run recovers = simulate(3000, [](uint64_t i, double* f, double* p) {
        *f = i < 900 ? 18 : 5;
        *p = i < 900 ? 8 : 5;
    });
    ok &= check(recovers.rates[800] == 25.0, "recovers", "not at 40 in the heavy part");
    ok &= check(recovers.rateSteps == 2 && recovers.frameMs == at60, "recovers", "not back at 60 in one step");
    ok &= check(recovers.level == kDynamicParts, "recovers", "not back at the full size");
    // Heavier than 60 holds at any level for 600 frames (28 ms at the full size, mostly in pixels), then 18.5, 7 of
    // them fixed (13.5 at level 48, 12.2 at the lowest): 40 at a lower level, then back to 60 at a lower level
    Run faster = simulate(3000, [](uint64_t i, double* f, double* p) {
        *f = i < 600 ? 8 : 7;
        *p = i < 600 ? 20 : 11.5;
    });
    ok &= check(faster.levels[590] < kDynamicParts && faster.rates[590] == 25.0, "faster",
                "not at a lower level at 40 in the heavy part");
    ok &= check(faster.frameMs == at60 && faster.level <= 48, "faster", "not back at 60 at a lower level");
    // The model: a lower level expects less time, never less than the half that stays
    double previous = 10;
    for (uint32_t l = kDynamicParts; l >= 43; l--) {
        double e = KFrameRateController::expectedAt(10, l, kDynamicParts);
        ok &= check(e <= previous && e > 5, "model", "a lower level not expected faster, or under half");
        previous = e;
    }
    // Interpolate Above the Limit, at 60 on a 120 Hz display, its own time 3.5 ms. Light (8 ms): on after its first
    // wait, and on from then on
    Interpolation on{true};
    auto count = [](const Run& r, uint64_t from, uint64_t to) {
        uint32_t n = 0;
        for (uint64_t i = from; i < to; i++) n += r.between[i];
        return n;
    };
    Run betweenLight = simulate(3000, [](uint64_t, double* f, double* p) { *f = 4; *p = 4; }, on);
    ok &= check(betweenLight.interpolationOn == 1 && count(betweenLight, 200, 3000) == 2800, "between light",
                "not on all along after its wait");
    ok &= check(betweenLight.changes == 0 && betweenLight.rateSteps == 0, "between light", "a level or rate changed");
    // Heavy (13 ms: with it 16.5, over the target): never on, and the full size kept for the frame alone
    Run betweenHeavy = simulate(3000, [](uint64_t, double* f, double* p) { *f = 5; *p = 8; }, on);
    ok &= check(betweenHeavy.interpolationOn == 0, "between heavy", "on with no room for it");
    ok &= check(betweenHeavy.changes == 0, "between heavy", "the level dropped for the interpolation");
    // A scene that gets heavier (8 ms, then 12.5 from frame 1500): on in the light part, off in the heavier one, the full
    // size all along
    Run betweenRises = simulate(3000, [](uint64_t i, double* f, double* p) { *f = 4; *p = i < 1500 ? 4 : 8.5; }, on);
    ok &= check(count(betweenRises, 1000, 1500) == 500, "between rises", "not on in the light part");
    ok &= check(count(betweenRises, 1600, 3000) == 0, "between rises", "on in the heavier part");
    ok &= check(betweenRises.changes == 0 && betweenRises.rateSteps == 0, "between rises", "a level or rate changed");
    // In a window (every frame late while it runs): off within a few frames, and tried again rarely (3 tries at most in
    // 3000 frames)
    Interpolation window{true, 3.5, true};
    Run betweenWindow = simulate(3000, [](uint64_t, double* f, double* p) { *f = 4; *p = 4; }, window);
    ok &= check(betweenWindow.interpolationOn >= 1 && betweenWindow.interpolationOn <= 3, "between window",
                "not off for long after late frames");
    ok &= check(count(betweenWindow, 0, 3000) < 150, "between window", "on for long with the frames late");
    // Not allowed (at 60 on a 60 Hz display, say): never on
    Run betweenNot = simulate(3000, [](uint64_t, double* f, double* p) { *f = 4; *p = 4; });
    ok &= check(betweenNot.interpolationOn == 0, "between not allowed", "on");
    // Bursts (8 ms, and two frames 6.5 ms longer every 5-16 frames): two slow frames in a row don't turn it off
    Run betweenBursts = simulate(3000, [](uint64_t i, double* f, double* p) {
        static uint64_t next = 7;
        static uint32_t r = 99;
        *f = 4; *p = 4;
        if (i == next || i == next + 1) *f += 6.5;
        if (i == next + 1) { r = r * 1103515245 + 12345; next += 5 + (r >> 16) % 12; }
    }, on);
    ok &= check(betweenBursts.interpolationOn == 1, "between bursts", "two slow frames in a row turned it off");
    // A quarter of the frames late while on (under half): on all along
    Interpolation someLate{true, 3.5, true, 4};
    Run betweenSomeLate = simulate(3000, [](uint64_t, double* f, double* p) { *f = 4; *p = 4; }, someLate);
    ok &= check(betweenSomeLate.interpolationOn == 1 && count(betweenSomeLate, 200, 3000) == 2800, "between some late",
                "off with a quarter of the frames late");
    // In a window all along: three tries at most, ever (6000 frames)
    Run betweenWindowLong = simulate(6000, [](uint64_t, double* f, double* p) { *f = 4; *p = 4; }, window);
    ok &= check(betweenWindowLong.interpolationOn <= 3, "between window long", "tried again after three late tries");
    // Without Dynamic Resolution: on in a light scene as with it
    Interpolation noLevels{true, 3.5, false, 1, false};
    Run betweenNoLevels = simulate(3000, [](uint64_t, double* f, double* p) { *f = 4; *p = 4; }, noLevels);
    ok &= check(betweenNoLevels.interpolationOn == 1 && count(betweenNoLevels, 200, 3000) == 2800, "between no levels",
                "not on all along");
    // Light, then heavier than 60 holds at any level for 900 frames (26 ms, mostly fixed), then light: off before the
    // rate steps, 40 in the heavy part, back to 60 and on again after it
    Run betweenStep = simulate(4000, [](uint64_t i, double* f, double* p) {
        bool heavy = i >= 600 && i < 1500;
        *f = heavy ? 18 : 4;
        *p = heavy ? 8 : 4;
    }, on);
    ok &= check(count(betweenStep, 400, 600) == 200, "between step", "not on before the heavy part");
    ok &= check(betweenStep.rates[1400] == 25.0 && count(betweenStep, 620, 1500) == 0, "between step",
                "not off at 40 in the heavy part");
    ok &= check(betweenStep.frameMs == 1000.0 / 60 && betweenStep.between.back(), "between step",
                "not back at 60 and on after it");
    if (ok)
        printf("frame-rate: light, heavy, bursts, fixed, passes, recovers, faster, model, between light, between heavy, "
               "between rises, between window, between not allowed, between bursts, between some late, between window "
               "long, between no levels, between step: OK\n");
    return ok ? 0 : 1;
}

int main(int argc, char** argv) {
    // Neither the shader cache on disk nor its prewarm: the tests translate and compile everything themselves. The
    // driver reads its settings before main, so the program starts again with the cache off.
    const char* cache = getenv("KSA_MTL_SHADER_CACHE");
    if (!cache || strcmp(cache, "0") != 0) {
        char path[PATH_MAX];
        uint32_t size = sizeof(path);
        setenv("KSA_MTL_SHADER_CACHE", "0", 1);
        if (_NSGetExecutablePath(path, &size) == 0) execv(path, argv);
        return fail("could not start again with the shader cache off");
    }
    @autoreleasepool {
        std::string command = argc > 1 ? argv[1] : "";
        if (command == "smoke" && argc == 2) return smoke();
        if (command == "msl" && argc == 2) return msl();
        if (command == "frame-rate" && argc == 2) return frameRate();
        if (command == "corpus") {
            bool update = false;
            const char* tmp = getenv("TMPDIR");
            std::string out = std::string(tmp ? tmp : "/tmp") + "/ksa-metal-corpus", dir;
            for (int i = 2; i < argc; i++) {
                std::string a = argv[i];
                if (a == "--update") update = true;
                else if (a == "--out" && i + 1 < argc) out = argv[++i];
                else dir = a;
            }
            if (!dir.empty()) return corpus(dir, out, update);
        }
        fprintf(stderr, "usage: ksa-metal-tests smoke | msl | frame-rate | corpus [--update] [--out <dir>] <corpus>\n");
        return 2;
    }
}
