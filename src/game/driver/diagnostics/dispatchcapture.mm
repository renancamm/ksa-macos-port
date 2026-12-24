// Dispatch capture (ksaMtlDispatchCapture, the setting dispatch_capture): the next frame's dispatches of the compute
// pipelines whose shader module hashes dispatch_capture lists, recorded to be run again outside the game. For each
// dispatch: its Metal source as compiled, its threadgroups, its push constants, and the descriptor sets its source
// reads, slot by slot, each slot resolved to its buffer range, texture or sampler; the contents of every buffer range
// and texture copied raw (a texture's every level and slice) just before the dispatch, between full barriers, and the
// storage images and buffers again just after it (the game's result). Files: d<n>.json for each dispatch, c<hash>.metal
// for each source (a module's further specializations c<hash>_2.metal and on, numbered in the frame's dispatch
// order), r<k>.bin for each resource, r<k>_after_d<n>.bin for each result, d<n>_set<s>.bin and d<n>_push.bin
// for the sets' and push constants' bytes, and at the end capture.json: the resources and the dispatches. The format:
// the README's Diagnostics.
//
// Limits: the copies wait for all earlier work and hold back all later work, so the frame recorded runs less in
// parallel than others. Contents past kBudgetBytes are left out, said in capture.json; the copies wait in shared memory
// until the GPU is done with them and they are written. Sampled textures, samplers and uniform buffers are copied once
// in a capture (one frame's dispatches share them), and again after a captured dispatch binds them as storage; storage
// images and buffers before every dispatch. Texel buffers and acceleration structures are named, not copied. A file
// that can't be written is a note in capture.json.

#include "kmtl.h"
#include <atomic>
#include <chrono>
#include <cmath>
#include <cinttypes>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <tuple>
#include <unordered_map>
#include <vector>

namespace {

enum State { Idle, Armed, Recording, Writing, Closing };  // Closing: capture.json being written
constexpr uint64_t kBudgetBytes = 4ull << 30;  // contents copied in one capture; past it, left out and said so
constexpr int kLimitSeconds = 180, kOtherPresents = 8;

struct WeakTexture { __weak id<MTLTexture> t; };

// What descriptor writes and samplers leave for a capture (only with dispatch_capture set). Textures and samplers count
// their gpuResourceIDs apart: a map each. Identical samplers are one Metal object: a destroyed one's record stays
struct Known {
    std::mutex m;
    std::unordered_map<uint64_t, WeakTexture> textures;            // gpuResourceID -> texture
    std::unordered_map<uint64_t, MTLSamplerDescriptor*> samplers;  // gpuResourceID -> how it was made
};
Known& g_known = *new Known;

// A copy waiting for its command buffer: the staging buffer, its file and the bytes copied into it (a staging buffer
// is 16 bytes at least)
struct Out { id<MTLBuffer> staging; std::string file; uint64_t bytes; };
// Bytes the CPU has now (sets, push constants), written with the copies
struct Bytes { std::string data, file; };

struct CaptureState {
    std::mutex m;  // the fields after the atomics
    std::atomic<int> state{Idle};
    std::atomic<int> writes{0};  // dispatches of this capture whose files aren't written yet
    std::atomic<uint32_t> session{0};  // the capture's number: a late handler of an earlier one changes nothing
    std::atomic<uint64_t> used{0};
    std::string dir;
    std::chrono::steady_clock::time_point started;
    uint32_t dispatches = 0, nextRef = 0;
    std::map<std::string, std::string> resources;  // ref -> its JSON object
    // A sampled texture's or a sampler's gpuResourceID -> ref
    std::unordered_map<uint64_t, std::string> sharedTextures, sharedSamplers;
    std::map<std::tuple<uint64_t, uint64_t, uint64_t>, std::string> sharedBuffers;  // (memory, offset, size) -> ref
    std::map<std::string, std::string> sources;  // a source written -> its name (c<hash>, c<hash>_2, ...)
    std::map<uint64_t, int> specializations;      // a module's hash -> its sources written
    KSwapchain* swapchain = nullptr;  // whose presents bound the frame
    int otherPresents = 0;
    std::vector<std::string> notes;
};
CaptureState& g_cap = *new CaptureState;

const std::set<uint64_t>& wanted() {
    static const std::set<uint64_t> w = [] {
        std::set<uint64_t> s;
        const char* v = kmtlConfig().dispatchCapture;
        std::string t = v ? v : "";
        for (size_t i = 0; i < t.size();) {
            size_t j = t.find(',', i);
            if (j == std::string::npos) j = t.size();
            std::string h = t.substr(i, j - i);
            h.erase(0, h.find_first_not_of(" \t"));
            h.erase(h.find_last_not_of(" \t") + 1);
            // As pipelines and their files are named (c, 16 digits, maybe _2 or .metal after); a bare hash may start
            // with the digit c itself
            auto hex16 = [&](size_t from) {
                if (h.size() < from + 16) return false;
                for (size_t k = from; k < from + 16; k++)
                    if (!isxdigit((unsigned char)h[k])) return false;
                return h.size() == from + 16 || !isxdigit((unsigned char)h[from + 16]);
            };
            if ((h[0] == 'c' || h[0] == 'C') && hex16(1) && !hex16(0)) h.erase(0, 1);
            if (!h.empty()) s.insert(strtoull(h.c_str(), nullptr, 16));
            i = j + 1;
        }
        for (uint64_t h : s) KLOG(0, "dispatch capture: pipeline c%016" PRIx64 " listed", h);
        return s;
    }();
    return w;
}

bool on() { return !wanted().empty(); }

std::string hex(uint64_t v) {
    char s[24];
    snprintf(s, sizeof s, "%016" PRIx64, v);
    return s;
}

std::string quote(const std::string& s) {
    std::string o = "\"";
    for (char c : s) {
        if (c == '"' || c == '\\') o += '\\';
        if ((unsigned char)c < 0x20) { o += ' '; continue; }
        o += c;
    }
    return o + "\"";
}

bool writeFile(const std::string& path, const void* data, size_t size) {
    FILE* f = fopen(path.c_str(), "wb");
    if (!f) return false;
    bool ok = fwrite(data, 1, size, f) == size;
    return fclose(f) == 0 && ok;
}

const char* typeName(VkDescriptorType t) {
    switch (t) {
    case VK_DESCRIPTOR_TYPE_SAMPLER: return "sampler";
    case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER: return "combined image sampler";
    case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE: return "sampled image";
    case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE: return "storage image";
    case VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER: return "uniform texel buffer";
    case VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER: return "storage texel buffer";
    case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER: return "uniform buffer";
    case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER: return "storage buffer";
    case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC: return "uniform buffer dynamic";
    case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC: return "storage buffer dynamic";
    case VK_DESCRIPTOR_TYPE_INPUT_ATTACHMENT: return "input attachment";
    case VK_DESCRIPTOR_TYPE_ACCELERATION_STRUCTURE_KHR: return "acceleration structure";
    default: return "other";
    }
}

bool isBufferType(VkDescriptorType t) {
    return t == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER || t == VK_DESCRIPTOR_TYPE_STORAGE_BUFFER ||
           t == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC || t == VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC;
}
bool isStorage(VkDescriptorType t) {
    return t == VK_DESCRIPTOR_TYPE_STORAGE_IMAGE || t == VK_DESCRIPTOR_TYPE_STORAGE_BUFFER ||
           t == VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC;
}
bool isImageType(VkDescriptorType t) {
    return t == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER || t == VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE ||
           t == VK_DESCRIPTOR_TYPE_STORAGE_IMAGE || t == VK_DESCRIPTOR_TYPE_INPUT_ATTACHMENT;
}

// The bytes a level of a texture takes in a copy, a row and an image of it, and its size
struct Level { NSUInteger w, h, d, bytesPerRow, bytesPerImage; };
Level levelOf(id<MTLTexture> t, const KFormatInfo* f, NSUInteger level) {
    Level l;
    l.w = std::max<NSUInteger>(1, t.width >> level);
    l.h = std::max<NSUInteger>(1, t.height >> level);
    l.d = t.textureType == MTLTextureType3D ? std::max<NSUInteger>(1, t.depth >> level) : 1;
    l.bytesPerRow = (l.w + f->blockW - 1) / f->blockW * f->blockBytes;
    l.bytesPerImage = l.bytesPerRow * ((l.h + f->blockH - 1) / f->blockH);
    return l;
}

const char* textureTypeName(MTLTextureType t) {
    switch (t) {
    case MTLTextureType1D: return "1D";
    case MTLTextureType1DArray: return "1DArray";
    case MTLTextureType2D: return "2D";
    case MTLTextureType2DArray: return "2DArray";
    case MTLTextureType2DMultisample: return "2DMultisample";
    case MTLTextureTypeCube: return "Cube";
    case MTLTextureTypeCubeArray: return "CubeArray";
    case MTLTextureType3D: return "3D";
    case MTLTextureType2DMultisampleArray: return "2DMultisampleArray";
    case MTLTextureTypeTextureBuffer: return "TextureBuffer";
    }
    return "other";
}

void finishIfDone();

// A file of the capture that couldn't be written: a note in capture.json (on the writer queue, before the capture's
// end)
void noteUnwritten(const std::string& path, uint32_t session) {
    KERR("dispatch capture: %s not written", path.c_str());
    std::lock_guard<std::mutex> lock(g_cap.m);
    if (session == g_cap.session) g_cap.notes.push_back(path.substr(path.rfind('/') + 1) + ": not written");
}
void write(const std::string& path, const void* data, size_t size, uint32_t session) {
    if (!writeFile(path, data, size)) noteUnwritten(path, session);
}

// One dispatch being recorded (from kmtlDispatchCaptureBefore until its command buffer completes)
struct Dispatch {
    uint32_t n = 0, session = 0;
    bool written = false;             // its files written (its command buffer completed)
    std::string json;                 // its sets, push constants and pipeline
    std::vector<Out> outs;            // copies made for it
    std::vector<Bytes> bytes;         // CPU bytes to write
    struct Output { std::string ref; id<MTLBuffer> buffer; NSUInteger offset, size; id<MTLTexture> texture; };
    std::vector<Output> outputs;      // storage resources, copied again after it
    // A command buffer recorded and never run (reset, or its pool destroyed) drops its handler and this with it: the
    // capture stops waiting for it. On the writer queue, as the thread that drops it may hold any lock
    ~Dispatch() {
        if (written) return;
        uint32_t n_ = n, session_ = session;
        dispatch_async(kmtlPassDumpWriter(), ^{
            std::lock_guard<std::mutex> lock(g_cap.m);
            if (session_ != g_cap.session) return;
            g_cap.notes.push_back("d" + std::to_string(n_) + ": its command buffer didn't run");
            g_cap.writes--;
            finishIfDone();
        });
    }
};

// A new ref (g_cap.m held)
std::string newRef() { return "r" + std::to_string(g_cap.nextRef++); }

// A JSON object built field by field: "key": value (the first field opens it; the caller closes it)
void field(std::string& o, const char* key, const std::string& value) {
    o += (o.empty() ? "{" : ", ") + quote(key) + ": " + value;
}
std::string num(uint64_t v) { return std::to_string(v); }
std::string number(double v) { return std::isfinite(v) ? std::to_string(v) : "null"; }

// A shared buffer for a copy, within the capture's budget: nil and why not
id<MTLBuffer> staging(KDevice* dev, uint64_t bytes, const char** why) {
    if (g_cap.used + bytes > kBudgetBytes) { *why = "past the capture's budget"; return nil; }
    id<MTLBuffer> b = [dev->mtl newBufferWithLength:std::max<uint64_t>(bytes, 16) options:MTLResourceStorageModeShared];
    if (!b) { *why = "no memory for its copy"; return nil; }
    g_cap.used += bytes;
    return b;
}

// A texture's contents into a staging buffer by blit: its JSON object (the file's layout, or why it was left out,
// also in *leftOut)
std::string copyTexture(KDevice* dev, id<MTLBlitCommandEncoder> b, id<MTLTexture> t, const std::string& file,
                        std::vector<Out>* outs, std::string* leftOut = nullptr) {
    std::string o;
    field(o, "kind", quote("texture"));
    field(o, "textureType", quote(textureTypeName(t.textureType)));
    field(o, "pixelFormat", num(t.pixelFormat));
    field(o, "width", num(t.width));
    field(o, "height", num(t.height));
    field(o, "depth", num(t.depth));
    field(o, "mipmapLevels", num(t.mipmapLevelCount));
    field(o, "arrayLength", num(t.arrayLength));
    field(o, "sampleCount", num(t.sampleCount));
    field(o, "usage", num(t.usage));
    field(o, "gpuOptimized", t.allowGPUOptimizedContents ? "true" : "false");  // lossless compression: its reads' speed
    MTLTextureSwizzleChannels sw = t.swizzle;
    field(o, "swizzle", "[" + num(sw.red) + ", " + num(sw.green) + ", " + num(sw.blue) + ", " + num(sw.alpha) + "]");
    const KFormatInfo* f = kmtlFormatOfPixelFormat(t.pixelFormat);
    const char* why = !f ? "a pixel format the capture doesn't copy" : t.sampleCount > 1 ? "multisampled"
        : t.storageMode == MTLStorageModeMemoryless ? "memoryless" : f->depth && f->stencil ? "depth and stencil"
        : t.textureType == MTLTextureTypeTextureBuffer ? "a texture buffer" : nullptr;
    bool cube = t.textureType == MTLTextureTypeCube || t.textureType == MTLTextureTypeCubeArray;
    NSUInteger slices = t.arrayLength * (cube ? 6 : 1);
    uint64_t total = 0;
    if (!why)
        for (NSUInteger l = 0; l < t.mipmapLevelCount; l++) {
            Level lv = levelOf(t, f, l);
            total += (uint64_t)lv.bytesPerImage * lv.d * slices;
        }
    id<MTLBuffer> to = why ? nil : staging(dev, total, &why);
    if (why) {
        if (leftOut) *leftOut = why;
        field(o, "leftOut", quote(why));
        return o + "}";
    }
    field(o, "file", quote(file));
    field(o, "bytes", num(total));
    o += ", \"parts\": [";
    NSUInteger off = 0;
    for (NSUInteger l = 0; l < t.mipmapLevelCount; l++) {
        Level lv = levelOf(t, f, l);
        for (NSUInteger s = 0; s < slices; s++) {
            [b copyFromTexture:t sourceSlice:s sourceLevel:l sourceOrigin:MTLOriginMake(0, 0, 0)
                    sourceSize:MTLSizeMake(lv.w, lv.h, lv.d) toBuffer:to destinationOffset:off
        destinationBytesPerRow:lv.bytesPerRow destinationBytesPerImage:lv.bytesPerImage];
            std::string part;
            field(part, "level", num(l));
            field(part, "slice", num(s));
            field(part, "offset", num(off));
            field(part, "width", num(lv.w));
            field(part, "height", num(lv.h));
            field(part, "depth", num(lv.d));
            field(part, "bytesPerRow", num(lv.bytesPerRow));
            field(part, "bytesPerImage", num(lv.bytesPerImage));
            o += (off ? ", " : "") + part + "}";
            off += lv.bytesPerImage * lv.d;
        }
    }
    outs->push_back({to, file, total});
    return o + "]}";
}

// A buffer range's contents into a staging buffer by blit: its JSON object (why it was left out also in *leftOut)
std::string copyBuffer(KDevice* dev, id<MTLBlitCommandEncoder> b, id<MTLBuffer> src, NSUInteger offset,
                       NSUInteger size, const std::string& file, std::vector<Out>* outs, std::string* leftOut = nullptr) {
    std::string o;
    field(o, "kind", quote("buffer"));
    field(o, "bytes", num(size));
    // Blits copy multiples of 4 bytes; the range may end short of that at the end of its memory
    NSUInteger copy = std::min<NSUInteger>(kmtlAlignUp<NSUInteger>(size, 4), src.length - offset) & ~(NSUInteger)3;
    const char* why = size == 0 ? "empty" : copy == 0 ? "under 4 bytes at the end of its memory" : nullptr;
    id<MTLBuffer> to = why ? nil : staging(dev, copy, &why);
    if (why) {
        if (leftOut) *leftOut = why;
        field(o, "leftOut", quote(why));
        return o + "}";
    }
    [b copyFromBuffer:src sourceOffset:offset toBuffer:to destinationOffset:0 size:copy];
    outs->push_back({to, file, copy});
    field(o, "file", quote(file));
    field(o, "copied", num(copy));
    return o + "}";
}

// The sampler's JSON object: how it was made
std::string samplerJson(MTLSamplerDescriptor* d) {
    std::string o;
    field(o, "kind", quote("sampler"));
    if (!d) {
        field(o, "leftOut", quote("made before the capture knew it"));
        return o + "}";
    }
    field(o, "minFilter", num(d.minFilter));
    field(o, "magFilter", num(d.magFilter));
    field(o, "mipFilter", num(d.mipFilter));
    field(o, "sAddressMode", num(d.sAddressMode));
    field(o, "tAddressMode", num(d.tAddressMode));
    field(o, "rAddressMode", num(d.rAddressMode));
    field(o, "maxAnisotropy", num(d.maxAnisotropy));
    field(o, "lodMinClamp", number(d.lodMinClamp));
    field(o, "lodMaxClamp", number(d.lodMaxClamp));
    field(o, "lodBias", number(d.lodBias));
    field(o, "normalizedCoordinates", d.normalizedCoordinates ? "true" : "false");
    field(o, "compareFunction", num(d.compareFunction));
    field(o, "borderColor", num(d.borderColor));
    return o + "}";
}

void giveUpIfLate() {
    std::lock_guard<std::mutex> lock(g_cap.m);
    auto age = std::chrono::steady_clock::now() - g_cap.started;
    if (g_cap.state == Idle || age < std::chrono::seconds(kLimitSeconds)) return;
    KERR("dispatch capture: not finished after %d s, given up", kLimitSeconds);
    g_cap.state = Idle;
    g_cap.writes = 0;
}

// The capture's end, once its last files are written (g_cap.m held): capture.json
void finishIfDone() {
    if (g_cap.state != Writing || g_cap.writes != 0) return;
    std::string j = "{\n  \"dispatches\": [";
    for (uint32_t i = 0; i < g_cap.dispatches; i++)
        j += std::string(i ? ", " : "") + quote("d" + std::to_string(i) + ".json");
    j += "],\n  \"pipelines\": [";
    bool first = true;
    std::set<std::string> names;
    for (auto& [msl, name] : g_cap.sources) names.insert(name);
    for (auto& name : names) { j += std::string(first ? "" : ", ") + quote(name); first = false; }
    j += "],\n  \"bytes\": " + std::to_string(g_cap.used.load()) + ",\n  \"notes\": [";
    for (size_t i = 0; i < g_cap.notes.size(); i++) j += std::string(i ? ", " : "") + quote(g_cap.notes[i]);
    j += "],\n  \"resources\": {";
    first = true;
    for (auto& [ref, obj] : g_cap.resources) {
        j += std::string(first ? "\n    " : ",\n    ") + quote(ref) + ": " + obj;
        first = false;
    }
    j += "\n  }\n}\n";
    // On the writer queue, after the files before it; the capture is Idle once it is written
    std::string dir = g_cap.dir;
    uint32_t session = g_cap.session, dispatches = g_cap.dispatches;
    uint64_t mb = g_cap.used.load() >> 20;
    g_cap.state = Closing;
    dispatch_async(kmtlPassDumpWriter(), ^{
        bool ok = kmtlWriteFileAtomically(dir + "/capture.json", j);
        if (ok) KLOG(0, "dispatch capture: %u dispatches, %" PRIu64 " MB in %s", dispatches, mb, dir.c_str());
        else KERR("dispatch capture: %s/capture.json not written", dir.c_str());
        std::lock_guard<std::mutex> lock(g_cap.m);
        if (session == g_cap.session) g_cap.state = Idle;
    });
}

}  // namespace

// ---------------------------------------------------------------------------------------------------------------
// What the rest of the driver tells it

bool kmtlDispatchCaptureWants(uint64_t moduleHash) { return wanted().count(moduleHash) != 0; }

void kmtlDispatchCaptureNoteTexture(id<MTLTexture> t) {
    if (!t || !on()) return;
    std::lock_guard<std::mutex> lock(g_known.m);
    g_known.textures[t.gpuResourceID._impl].t = t;
}

void kmtlDispatchCaptureNoteSampler(id<MTLSamplerState> s, MTLSamplerDescriptor* d) {
    if (!s || !on()) return;
    std::lock_guard<std::mutex> lock(g_known.m);
    g_known.samplers[s.gpuResourceID._impl] = [d copy];
}

bool kmtlDispatchCaptureRecording() { return g_cap.state.load(std::memory_order_relaxed) == Recording; }

// The frame recorded: from the present after the call to the next present of the same window (another window's present,
// a pop-out's, doesn't end it, unless that window stays alone for a while)
void kmtlDispatchCaptureAtPresent(KSwapchain* swapchain) {
    int state = g_cap.state.load(std::memory_order_relaxed);
    if (state != Armed && state != Recording) return;
    std::lock_guard<std::mutex> lock(g_cap.m);
    if (g_cap.state == Armed) {
        g_cap.swapchain = swapchain;
        g_cap.otherPresents = 0;
        g_cap.state = Recording;
        return;
    }
    if (g_cap.swapchain && g_cap.swapchain != swapchain && ++g_cap.otherPresents < kOtherPresents) return;
    if (g_cap.state == Recording) {
        g_cap.state = Writing;
        finishIfDone();
    }
}

// ---------------------------------------------------------------------------------------------------------------
// One dispatch

namespace {
Dispatch* record(KCommandBuffer* cb, id<MTLBlitCommandEncoder> b, KPipeline* p, uint64_t hash, const std::string& msl,
                 const std::string& entry, KBuffer* indirect, VkDeviceSize indirectOffset);
}

void* kmtlDispatchCaptureBefore(KCommandBuffer* cb, KBuffer* indirect, VkDeviceSize indirectOffset) {
    KPipeline* p = cb->bound.computePipeline;
    if (!p || p->profName.size() != 17 || p->profName[0] != 'c') return nullptr;
    uint64_t hash = strtoull(p->profName.c_str() + 1, nullptr, 16);
    if (!wanted().count(hash)) return nullptr;
    const std::string& msl = p->captureSource;
    const std::string& entry = p->captureEntry;
    {
        std::lock_guard<std::mutex> lock(g_cap.m);
        if (g_cap.state != Recording) return nullptr;
        if (msl.empty()) {
            std::string note = "c" + hex(hash) + ": no Metal source kept";
            if (std::find(g_cap.notes.begin(), g_cap.notes.end(), note) == g_cap.notes.end()) g_cap.notes.push_back(note);
            return nullptr;
        }
    }
    // Everything before this dispatch done, then the copies, then everything after: the copies see what it reads. The
    // encoder ends without g_cap.m held (ending a render pass may take the pass dump's lock)
    cb->endEncoder();
    id<MTLBlitCommandEncoder> b = [cb->metal() blitCommandEncoder];
    b.label = @"dispatch capture";
    kmtlBarrierAfterAll(b);
    Dispatch* d = record(cb, b, p, hash, msl, entry, indirect, indirectOffset);
    [b endEncoding];
    cb->orderAfterAll();
    kmtlFlushCompute(cb);  // a new encoder for the dispatch (its pipeline checked by the caller)
    return d;
}

namespace {

// A dispatch writes a buffer range or a texture (g_cap.m held): the shared copies of what it writes (a uniform range of
// the same memory, a sampled view of the same texture) are made again where a later dispatch reads them
void forgetShared(uint64_t memory, uint64_t offset, uint64_t size) {
    for (auto it = g_cap.sharedBuffers.begin(); it != g_cap.sharedBuffers.end();) {
        auto [m, o, n] = it->first;
        if (m == memory && o < offset + size && offset < o + n) it = g_cap.sharedBuffers.erase(it);
        else ++it;
    }
}
id<MTLTexture> rootOf(id<MTLTexture> t) {
    while (t.parentTexture) t = t.parentTexture;
    return t;
}
void forgetShared(id<MTLTexture> written) {
    id<MTLTexture> root = rootOf(written);
    std::lock_guard<std::mutex> known(g_known.m);
    for (auto it = g_cap.sharedTextures.begin(); it != g_cap.sharedTextures.end();) {
        auto k = g_known.textures.find(it->first);
        id<MTLTexture> t = k != g_known.textures.end() ? k->second.t : nil;
        if (!t || rootOf(t) == root) it = g_cap.sharedTextures.erase(it);
        else ++it;
    }
}

// The dispatch's record and its copies, by blit encoder b; nullptr when the frame ended meanwhile
Dispatch* record(KCommandBuffer* cb, id<MTLBlitCommandEncoder> b, KPipeline* p, uint64_t hash, const std::string& msl,
                 const std::string& entry, KBuffer* indirect, VkDeviceSize indirectOffset) {
    std::lock_guard<std::mutex> lock(g_cap.m);
    if (g_cap.state != Recording) return nullptr;
    auto* d = new Dispatch();
    d->n = g_cap.dispatches++;
    d->session = g_cap.session;
    g_cap.writes++;  // now, so that the frame's end waits for this dispatch's files
    std::string dn = "d" + std::to_string(d->n);
    KDevice* dev = cb->device;
    // One module, several pipelines: each specialization is its own source (the driver bakes the values in)
    auto src = g_cap.sources.find(msl);
    if (src == g_cap.sources.end()) {
        int k = ++g_cap.specializations[hash];
        std::string name = "c" + hex(hash) + (k > 1 ? "_" + std::to_string(k) : "");
        src = g_cap.sources.emplace(msl, name).first;
        std::string path = g_cap.dir + "/" + name + ".metal", text = msl;
        uint32_t session = d->session;
        dispatch_async(kmtlPassDumpWriter(), ^{ write(path, text.data(), text.size(), session); });
    }
    const std::string pipelineName = src->second;

    MTLCompileOptions* options = kmtlStageCompileOptions();
    field(d->json, "pipeline", quote(pipelineName));
    field(d->json, "source", quote(pipelineName + ".metal"));
    field(d->json, "entry", quote(entry));
    field(d->json, "languageVersion", quote(std::to_string((unsigned)options.languageVersion >> 16) + "." +
                                            std::to_string((unsigned)options.languageVersion & 0xffff)));
    field(d->json, "fastMath", options.mathMode == MTLMathModeFast ? "true" : "false");
    field(d->json, "preserveInvariance", options.preserveInvariance ? "true" : "false");
    field(d->json, "functionConstants", quote("defaults"));
    MTLSize wg = p->workgroup;
    field(d->json, "threadsPerThreadgroup", "[" + num(wg.width) + ", " + num(wg.height) + ", " + num(wg.depth) + "]");
    if (indirect) {
        std::string ref = newRef();
        g_cap.resources[ref] = copyBuffer(dev, b, indirect->mtl, (NSUInteger)(indirect->offset + indirectOffset), 12,
                                          ref + ".bin", &d->outs);
        field(d->json, "indirect", quote(ref));
    }
    if (cb->bound.pushSize) {
        std::string file = dn + "_push.bin";
        d->bytes.push_back({std::string((const char*)cb->bound.push, kmtlAlignUp(cb->bound.pushSize, 16u)), file});
        field(d->json, "push", "{\"index\": " + num(kPushConstantBufferIndex) + ", \"file\": " + quote(file) + "}");
    }
    if (p->computeUsesDrawId) field(d->json, "drawId", "{\"index\": " + num(kDrawIdBufferIndex) + ", \"value\": 0}");

    // The sets its source reads: [[buffer(s)]] in the source
    d->json += ",\n  \"sets\": [";  // one per line, for a reader
    bool firstSet = true;
    for (uint32_t s = 0; s < kMaxSets; s++) {
        const KBoundSet& bs = cb->bound.computeSets[s];
        if (!bs.buffer || !bs.slots || !bs.layout) continue;
        if (msl.find("[[buffer(" + std::to_string(s) + ")]]") == std::string::npos) continue;
        KSetLayout* l = bs.layout;
        std::string file = dn + "_set" + std::to_string(s) + ".bin";
        d->bytes.push_back({std::string((const char*)bs.slots, l->bytes()), file});
        auto* slots = (const uint64_t*)bs.slots;
        auto* sizes = (const uint32_t*)(bs.slots + l->slotCount * 8);
        uint64_t zero = g_zeroPageAddress.load(std::memory_order_acquire);
        std::string set;
        field(set, "index", num(s));
        field(set, "file", quote(file));
        field(set, "slotCount", num(l->slotCount));
        field(set, "sizeSlot", num(l->sizeSlot));
        d->json += std::string(firstSet ? "\n    " : ",\n    ") + set + ", \"bindings\": [";
        firstSet = false;
        bool firstBinding = true;
        for (const KBinding& kb : l->bindings) {
            std::string binding;
            field(binding, "binding", num(kb.binding));
            field(binding, "type", quote(typeName(kb.type)));
            field(binding, "count", num(kb.count));
            field(binding, "slot", num(kb.id));
            if (kb.type == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER) field(binding, "samplerSlot", num(kb.samplerId));
            d->json += std::string(firstBinding ? "\n      " : ",\n      ") + binding + ", \"elements\": [";
            firstBinding = false;
            bool firstElement = true;
            auto element = [&](uint32_t i, const std::string& ref, const char* what) {
                std::string e;
                field(e, "i", num(i));
                field(e, what, quote(ref));
                d->json += (firstElement ? "" : ", ") + e + "}";
                firstElement = false;
            };
            for (uint32_t i = 0; i < kb.count; i++) {
                uint32_t slot = kb.id + i;
                uint64_t v = slots[slot];
                if (!v) continue;
                if (isBufferType(kb.type)) {
                    if (v == zero) { element(i, "zero page", "note"); continue; }
                    NSUInteger offset = 0;
                    KDeviceMemory* m = kmtlMemoryAt(v, &offset);
                    if (!m) { element(i, "an address outside the game's memory", "note"); continue; }
                    NSUInteger size = std::min<NSUInteger>(sizes[slot], (NSUInteger)m->size - offset);
                    bool storage = isStorage(kb.type);
                    auto key = std::make_tuple((uint64_t)m->whole.gpuAddress, (uint64_t)offset, (uint64_t)size);
                    if (storage) forgetShared(std::get<0>(key), offset, size);
                    auto it = storage ? g_cap.sharedBuffers.end() : g_cap.sharedBuffers.find(key);
                    std::string ref;
                    if (it != g_cap.sharedBuffers.end()) ref = it->second;
                    else {
                        ref = newRef();
                        g_cap.resources[ref] = copyBuffer(dev, b, m->whole, offset, size, ref + ".bin", &d->outs);
                        if (!storage) g_cap.sharedBuffers[key] = ref;
                    }
                    if (storage) d->outputs.push_back({ref, m->whole, offset, size, nil});
                    element(i, ref, "ref");
                } else if (isImageType(kb.type)) {
                    id<MTLTexture> t = nil;
                    {
                        std::lock_guard<std::mutex> known(g_known.m);
                        auto it = g_known.textures.find(v);
                        if (it != g_known.textures.end()) t = it->second.t;
                    }
                    if (!t) { element(i, "a texture the capture doesn't know", "note"); continue; }
                    bool storage = isStorage(kb.type);
                    if (storage) forgetShared(t);
                    auto it = storage ? g_cap.sharedTextures.end() : g_cap.sharedTextures.find(v);
                    std::string ref;
                    if (it != g_cap.sharedTextures.end()) ref = it->second;
                    else {
                        ref = newRef();
                        g_cap.resources[ref] = copyTexture(dev, b, t, ref + ".bin", &d->outs);
                        if (!storage) g_cap.sharedTextures[v] = ref;
                    }
                    if (storage) d->outputs.push_back({ref, nil, 0, 0, t});
                    element(i, ref, "ref");
                } else if (kb.type == VK_DESCRIPTOR_TYPE_SAMPLER) {
                    // (combined image samplers' samplers: below)
                } else {
                    element(i, std::string(typeName(kb.type)) + ": not copied", "note");
                }
            }
            // Samplers: a sampler binding's slots, or a combined image sampler's own
            if (kb.type == VK_DESCRIPTOR_TYPE_SAMPLER || kb.type == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER) {
                uint32_t first = kb.type == VK_DESCRIPTOR_TYPE_SAMPLER ? kb.id : kb.samplerId;
                if (kb.type == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER) {
                    d->json += "], \"samplers\": [";
                    firstElement = true;
                }
                for (uint32_t i = 0; i < kb.count; i++) {
                    uint64_t v = slots[first + i];
                    if (!v) continue;
                    auto it = g_cap.sharedSamplers.find(v);
                    std::string ref;
                    if (it != g_cap.sharedSamplers.end()) ref = it->second;
                    else {
                        MTLSamplerDescriptor* sd = nil;
                        {
                            std::lock_guard<std::mutex> known(g_known.m);
                            auto k = g_known.samplers.find(v);
                            if (k != g_known.samplers.end()) sd = k->second;
                        }
                        ref = newRef();
                        g_cap.resources[ref] = samplerJson(sd);
                        g_cap.sharedSamplers[v] = ref;
                    }
                    element(i, ref, "ref");
                }
            }
            d->json += "]}";
        }
        d->json += "]}";
    }
    d->json += "]";
    return d;
}

}  // namespace

void kmtlDispatchCaptureAfter(KCommandBuffer* cb, void* handle, MTLSize threadgroups) {
    auto* d = (Dispatch*)handle;
    if (!d) return;
    KDevice* dev = cb->device;
    std::string dn = "d" + std::to_string(d->n);
    // The game's result: the storage resources again, after the dispatch and before anything else
    cb->endEncoder();
    id<MTLBlitCommandEncoder> b = [cb->metal() blitCommandEncoder];
    b.label = @"dispatch capture: result";
    kmtlBarrierAfterAll(b);
    std::lock_guard<std::mutex> lock(g_cap.m);
    if (threadgroups.width)
        field(d->json, "threadgroups", "[" + num(threadgroups.width) + ", " + num(threadgroups.height) + ", " +
                                       num(threadgroups.depth) + "]");
    d->json += ",\n  \"results\": {";
    bool first = true;
    std::set<std::string> done;
    for (auto& o : d->outputs) {
        if (!done.insert(o.ref).second) continue;
        std::string file = o.ref + "_after_" + dn + ".bin", why;
        std::vector<Out> outs;
        if (o.texture) copyTexture(dev, b, o.texture, file, &outs, &why);
        else copyBuffer(dev, b, o.buffer, o.offset, o.size, file, &outs, &why);
        if (!why.empty()) g_cap.notes.push_back(dn + ": " + o.ref + "'s result left out: " + why);
        d->outs.insert(d->outs.end(), outs.begin(), outs.end());
        d->json += std::string(first ? "" : ", ") + quote(o.ref) + ": " + quote(outs.empty() ? "" : file);
        first = false;
    }
    d->json += "}\n}\n";
    [b endEncoding];
    cb->orderAfterAll();
    std::string dir = g_cap.dir;
    std::shared_ptr<Dispatch> keep(d);
    [cb->metal() addCompletedHandler:^(id<MTLCommandBuffer> completed) {
        bool failed = completed.status == MTLCommandBufferStatusError;
        dispatch_async(kmtlPassDumpWriter(), ^{
            uint32_t session = keep->session;
            if (!failed)
                for (auto& o : keep->outs) write(dir + "/" + o.file, o.staging.contents, o.bytes, session);
            for (auto& by : keep->bytes) write(dir + "/" + by.file, by.data.data(), by.data.size(), session);
            std::string json = keep->json;
            if (failed) json.insert(json.size() - 2, ",\n  \"failed\": \"its command buffer failed: no contents\"");
            std::string path = dir + "/d" + std::to_string(keep->n) + ".json";
            if (!kmtlWriteFileAtomically(path, json)) noteUnwritten(path, session);
            keep->outs.clear();
            keep->written = true;
            std::lock_guard<std::mutex> l(g_cap.m);
            if (session != g_cap.session) return;
            g_cap.writes--;
            finishIfDone();
        });
    }];
}

// ---------------------------------------------------------------------------------------------------------------
// The benchmark's interface

KMTL_EXPORT bool ksaMtlDispatchCapture(const char* dir) {
    KTRACE_FIRST();
    giveUpIfLate();
    if (!on() || ksaMtlGpuErrors()) return false;
    std::lock_guard<std::mutex> lock(g_cap.m);
    if (g_cap.state != Idle) return false;
    g_cap.dir = dir;
    g_cap.session++;
    g_cap.writes = 0;
    g_cap.swapchain = nullptr;
    g_cap.dispatches = 0;
    g_cap.nextRef = 0;
    g_cap.used = 0;
    g_cap.resources.clear();
    g_cap.sharedTextures.clear();
    g_cap.sharedSamplers.clear();
    g_cap.sharedBuffers.clear();
    g_cap.sources.clear();
    g_cap.specializations.clear();
    g_cap.notes.clear();
    g_cap.started = std::chrono::steady_clock::now();
    NSError* error = nil;
    if (![[NSFileManager defaultManager] createDirectoryAtPath:@(dir) withIntermediateDirectories:YES attributes:nil
                                                         error:&error]) {
        KERR("dispatch capture: no folder %s: %s", dir, error.localizedDescription.UTF8String ?: "");
        return false;
    }
    g_cap.state = Armed;
    return true;
}

KMTL_EXPORT bool ksaMtlDispatchCaptureRunning() {
    KTRACE_FIRST_PLAIN();
    giveUpIfLate();
    return g_cap.state != Idle;
}
