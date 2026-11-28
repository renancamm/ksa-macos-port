// The Frame Rate section's controller: Steady Frame Rate's rate, stepped 60 -> 40 -> 30 and back by Lower Rate Under
// Heavy Load, and with Dynamic Resolution the level of its size the main view is drawn at, frame by frame. The
// cadence that holds the rate is pacing.mm's; the mechanism that draws at a level, dynamicresolution.mm's. The choice
// itself is KFrameRateController's (framerate.h), which knows nothing of the driver; the rest of this file runs it.
//
// The hooks pass the main window's swapchain and the main view's size after each rebuild (ksaMtlFrameRateView) and call
// in at the start of each of the game's frames, before it records any of it (ksaMtlFrameRateBeginFrame): the rate's
// step, then the level, changed there, and the main view's size at it, which the game's own sizes take. Steady Frame
// Rate alone registers the swapchain only, for the rate's steps.
//
// The level: each frame the highest whose GPU time is expected to stay under the target, from the last frames' GPU
// times (kmtlFrameRateNoteFrame, as each present completes), each at the full clock (gpuclock.mm: with the frames paced,
// macOS slows the GPU down to each frame's deadline, and the time measured tells the deadline). The target: 90 % of the
// cadence Steady Frame Rate shows frames at, and when even the lowest level runs over it, the next slower rate. The
// lowest level: with MetalFX Temporal, the lowest from which MetalFX scales the main view up to the display no more than
// its temporal scaler reaches (3x on an M5), so the temporal scaler alone reaches the display at every level and no
// spatial step softens the full level; with Spatial, the hooks' least size (half the window, or 3/4 of the render size
// where that is lower); the experiment dynamic_level instead (without a target, that level all the time).
//
// Levels here are in parts of the main view's size (kDynamicParts: the full size); dynamicresolution.mm and the hooks
// count the full size as 0 (parts and levelOf convert).
#include "presentation/framerate.h"
#include <cmath>

// The target's model: a share of a frame's GPU time that doesn't follow the pixel count
static constexpr double kFixedShare = 0.5;
// A step down: when the median of the last frames at a level runs over the target (most of them: three of five), to
// the highest level expected under this share of it. Two frames over it in a row, alone, are not load a level takes
// away: with Terrain Cache the terrain's heights are computed again, once for each of the game's frame slots, when its
// mesh snaps to the camera (every few frames in a flight near the ground), and a camera cut's first frames run long;
// both cost the same at every level
static constexpr uint32_t kDownFrames = 5;
static constexpr double kDownShare = 0.95;
// A step up: after this many frames at a level (doubled after one that had to come back down, to kMostWaits times),
// when the median of at least kUpSamples frames is under kUpWhenUnder of the target, to the highest level expected
// under kUpShare of it (a change costs ~1 ms of the CPU and no frame: down without a wait, up only when it has stayed
// well under). It counts as held after kUpHeldFrames
static constexpr uint32_t kUpFrames = 30, kUpSamples = 8, kMostWaits = 8, kUpHeldFrames = 2 * kUpFrames;
static constexpr double kUpWhenUnder = 0.85, kUpShare = 0.9;
// The target's grid of levels, in parts
static constexpr uint32_t kGridStep = 4;
// A failed level's ceiling: frames at first and at most (about 4 and 16 s at 60 FPS)
static constexpr uint32_t kCeilingFrames = 240, kCeilingMostFrames = 960;
// Steady Frame Rate's steps: frames at a slower rate before a faster one is tried (doubled after one that had to come
// back down, to kMostWaits times), held after kRateHeldWaits of its wait
static constexpr uint32_t kRateUpFrames = 120, kRateHeldWaits = 4;
// ... and before a slower one: the frames since the last change of level (the change's own work and the frames still in
// flight from before it read high), since the last change of rate, and how many frames at the lowest level decide it
static constexpr uint32_t kRateSettleFrames = 8, kRateHoldFrames = 30, kRateDownFrames = 5;
// Steady Frame Rate's target: this share of its cadence, leaving room for the frames that cost more than the last ones
static constexpr double kCadenceShare = 0.9;
// ... and a faster rate's: taken when the lowest level is expected under this share of its target (the times at the full
// clock leave out what doesn't follow the clock, memory's part)
static constexpr double kRateUpShare = 0.85;
// ... scaled after a try that didn't hold by how far it ran over its expectation, to this at most, fading by this a frame
// at the slower rate (half of the excess in about 20 s at 40 FPS)
static constexpr double kRateBiasMost = 2.5, kRateBiasKeep = 0.99914;
// Frame interpolation: on after this many frames without it (doubled after a try that didn't hold, to kMostWaits
// times), held after kInterpolationHeldFrames; after frames that came late while it ran (the display's pipeline can't
// take two images a frame), not before kInterpolationLateFrames (doubled, to kInterpolationLateMostFrames), and after
// kInterpolationLateTries of those not until the next start (a window that stays composited); late means this share of
// the last frames, judged once kInterpolationSettleFrames have run with it
static constexpr uint32_t kInterpolationFrames = 120, kInterpolationHeldFrames = 240;
static constexpr uint32_t kInterpolationLateFrames = 960, kInterpolationLateMostFrames = 3840;
static constexpr uint32_t kInterpolationSettleFrames = 20, kInterpolationLateTries = 3;
static constexpr double kLateShare = 0.5;

// ---------------------------------------------------------------------------------------------------------------
// The controller

// The GPU time expected at another level, from the time at this one: a fixed share and a share by the pixels
double KFrameRateController::expectedAt(double ms, uint32_t level, uint32_t now) {
    double r = (double)level / now;
    return ms * (kFixedShare + (1 - kFixedShare) * r * r);
}

void KFrameRateController::start(uint32_t lowestLevel, bool levelsFollow, bool steps) {
    lowest = std::min(lowestLevel, kDynamicParts);
    grid = {kDynamicParts};
    for (uint32_t l = kDynamicParts - kGridStep; l >= lowest + kGridStep; l -= kGridStep) grid.push_back(l);
    if (lowest < kDynamicParts) grid.push_back(lowest);
    levels = levelsFollow && lowest < kDynamicParts;
    rateSteps = steps;
    // A start: no step up of before to fail (the first frames after a rebuild often run over), no ceiling
    changedAt = rateChangedAt = frames;
    steppedUp = false;
    upWait = kUpFrames;
    ceiling = ceilingWait = 0;
    ceilingUntil = 0;
    rateSteppedUp = false;
    rateUpWait = kRateUpFrames;
    rateExpected = 0;
    rateBias = 1;
    interpolating = false;
    interpolationChangedAt = frames;
    interpolationWait = kInterpolationFrames;
    interpolationLateTries = 0;
}

// The GPU times of the last frames drawn at this level, at the full clock, the newest first (completed presents lag the
// frames begun by about two); as measured, with measured
uint32_t KFrameRateController::samplesAt(const Frame& f, uint32_t level, double* ms, double* measured) const {
    uint32_t n = 0;
    for (uint32_t i = 0; i < f.count && i < kSamples; i++) {
        if (f.samples[i].level != level) continue;
        if (measured) measured[n] = f.samples[i].measured;
        ms[n++] = f.samples[i].ms;
    }
    return n;
}

// Steady Frame Rate's rate (with Lower Rate Under Heavy Load): a slower step (60 -> 40 -> 30) when the frames at the
// lowest level, settled there, run over the target even at the GPU's full clock (they start to miss their slot), so
// that they keep an even rate; the faster one when the lowest level is expected well under that rate's target, after
// rateUpWait frames at this one (after one that didn't hold: twice as long, and expecting as much more as it ran over).
// Without the GPU's clock the times can't tell (they measure the deadline: an M5 at 30 FPS runs at 340-800 MHz instead
// of 1620, every frame about three quarters of its slot, however light): the faster one is then tried after rateUpWait
// frames whatever they say. Before the level's choice, which then follows the rate's target
int KFrameRateController::stepRate(const Frame& f, double t, Decision* d) {
    // Without levels (Dynamic Resolution off, MetalFX off, or no room below the render size: Spatial at half the
    // window), the full size is the lowest
    uint32_t now = f.level;
    double ms[kSamples], measured[kSamples];
    uint32_t n = samplesAt(f, now, ms, measured);
    if (n == 0) return 0;
    if (now == lowest && n >= kRateDownFrames && kmtlMedian(ms, kRateDownFrames) > t &&
        frames >= changedAt + kRateSettleFrames && frames >= rateChangedAt + kRateHoldFrames) {
        if (f.slowerMs <= 0) return 0;
        d->ms = kmtlMedian(ms, kRateDownFrames);
        d->measured = kmtlMedian(measured, kRateDownFrames);
        // A faster rate that didn't hold: the next waits longer, and expects as much more as this one ran over
        if (rateSteppedUp) {
            rateUpWait = std::min(rateUpWait * 2, kRateUpFrames * kMostWaits);
            if (rateExpected > 0) rateBias = std::min(kRateBiasMost, std::max(rateBias, d->ms / rateExpected));
        }
        rateChangedAt = frames;
        ceiling = 0;  // another target: the levels as they come
        rateSteppedUp = false;
        return 1;
    }
    // A faster rate that held: the wait back to the shortest, the expectations as the model has them
    if (rateSteppedUp && frames > rateChangedAt + kRateHeldWaits * rateUpWait) {
        rateUpWait = kRateUpFrames;
        rateBias = 1;
        rateSteppedUp = false;
    }
    // At the slower rate, what a try that didn't hold taught fades (the scene it ran in passes)
    if (!rateSteppedUp) rateBias = 1 + (rateBias - 1) * kRateBiasKeep;
    if (f.fasterMs <= 0 || frames < rateChangedAt + rateUpWait) return 0;
    // The level follows (chooseLevel: down at once if the frames run over), and if even the lowest can't hold the faster
    // rate, the slower one comes back (above)
    double expected = 0;
    if (f.clockKnown) {
        if (n < kUpSamples) return 0;
        expected = expectedAt(kmtlMedian(ms, n), lowest, now);
        if (expected * rateBias > kRateUpShare * kCadenceShare * f.fasterMs) return 0;
        d->measured = kmtlMedian(measured, n);
    }
    d->expected = expected;
    rateExpected = expected;
    rateChangedAt = frames;
    ceiling = 0;  // another target: the levels as they come
    rateSteppedUp = true;
    return -1;
}

// The level for the next frame, by the target t: down as soon as the last kDownFrames frames drawn at this level ran
// over it (their median: a hitch or two alone don't), to the highest level expected under it; up, to the highest
// expected well under it, when the frames at this level have stayed well under it for kUpFrames frames, longer after a
// step up that had to come back down, whose level is then a ceiling for a while (the model's fixed share is a guess)
uint32_t KFrameRateController::chooseLevel(const Frame& f, double t, Decision* d) {
    uint32_t now = f.level;
    double ms[kSamples];
    uint32_t n = samplesAt(f, now, ms);
    if (n == 0) return now;
    if (now > grid.back() && n >= kDownFrames && kmtlMedian(ms, kDownFrames) > t) {
        // Down: the highest level below this one expected under the target, or the lowest. A step up that didn't hold
        // (as long as it takes to count as held, below) was a mistake of the model's: the next waits longer (else a
        // still view near the target climbs and drops again every second or so, its sharpness pumping)
        if (steppedUp && frames <= changedAt + kUpHeldFrames) {
            upWait = std::min(upWait * 2, kUpFrames * kMostWaits);
            // ... and this level is a ceiling for a while, longer each time it fails again (a repeat: the same level
            // failing again within one more wait of its last ceiling's end)
            bool again = ceiling == now && frames < ceilingUntil + ceilingWait;
            ceilingWait = again ? std::min(ceilingWait * 2, kCeilingMostFrames) : kCeilingFrames;
            ceiling = now;
            ceilingUntil = frames + ceilingWait;
        }
        d->ms = kmtlMedian(ms, kDownFrames);
        for (uint32_t l : grid)
            if (l < now && expectedAt(d->ms, l, now) <= t * kDownShare) return l;
        return grid.back();
    }
    // A step up that held: the wait back to the shortest; at the ceiling or above, the ceiling gone
    if (steppedUp && frames > changedAt + kUpHeldFrames) {
        upWait = kUpFrames;
        if (ceiling && now >= ceiling) ceiling = 0;
    }
    if (frames < changedAt + upWait || n < kUpSamples) return now;
    d->ms = kmtlMedian(ms, n);
    if (d->ms >= t * kUpWhenUnder) return now;
    // Up to the highest level expected to stay under the target, below a ceiling: in one change, which a still view
    // shows once instead of at every step. Upwards the model errs on the safe side where more of a frame stays at any
    // level than its fixed share (the lower atmosphere: nearly all); where less, the step comes back down and its level
    // becomes a ceiling
    uint32_t best = now;
    for (auto it = grid.rbegin(); it != grid.rend(); ++it) {
        if (*it <= now) continue;
        if (ceiling && *it >= ceiling && frames < ceilingUntil) break;
        if (expectedAt(d->ms, *it, now) > t * kUpShare) break;
        best = *it;
    }
    return best;
}

// Frame interpolation, after the rate and the level and never at their cost: on at the full size and the rate's own
// step, when the frames at the full size and the interpolation together are expected to stay well under the target
// (kUpShare of it; its time unknown, a try), after interpolationWait frames without it; off as soon as it can't run
// there (a slower rate, a lower level), when the last frames with it ran over the target (their median and its time),
// or when the frames come late while it runs: in a window the window server holds each image about 21 ms, and three
// drawables don't carry 120 images a second (the game at 35-41 FPS, its GPU half idle). A try that didn't hold makes
// the next wait twice as long; frames that came late, much longer
bool KFrameRateController::interpolation(const Frame& f, double t, Decision* d) {
    bool can = f.interpolationAllowed && !d->rate && f.level == kDynamicParts && d->level == kDynamicParts;
    double ms[kSamples];
    uint32_t n = samplesAt(f, kDynamicParts, ms);
    if (interpolating) {
        bool over = n >= kDownFrames && kmtlMedian(ms, kDownFrames) + f.interpolationMs > t;
        bool late = f.lateShare >= kLateShare && frames >= interpolationChangedAt + kInterpolationSettleFrames;
        if (can && !over && !late) {
            if (frames > interpolationChangedAt + kInterpolationHeldFrames) interpolationWait = kInterpolationFrames;
            return true;
        }
        if (late) {
            interpolationWait =
                std::min(std::max(interpolationWait * 2, kInterpolationLateFrames), kInterpolationLateMostFrames);
            interpolationLateTries++;
        } else if (over && frames <= interpolationChangedAt + kInterpolationHeldFrames) {
            interpolationWait = std::min(interpolationWait * 2, kInterpolationFrames * kMostWaits);
        }
        d->interpolation = -1;
        d->late = late;
        if (n >= kDownFrames) d->interpolationFrameMs = kmtlMedian(ms, kDownFrames) + f.interpolationMs;
        interpolating = false;
        interpolationChangedAt = frames;
        return false;
    }
    bool waiting = frames < interpolationChangedAt + interpolationWait;
    if (interpolationLateTries >= kInterpolationLateTries) waiting = true;
    if (!can || waiting || n < kUpSamples) return false;
    double with = kmtlMedian(ms, n) + f.interpolationMs;
    if (with > kUpShare * t) return false;
    d->interpolation = 1;
    d->interpolationFrameMs = with;
    interpolating = true;
    interpolationChangedAt = frames;
    return true;
}

KFrameRateController::Decision KFrameRateController::frame(const Frame& f) {
    frames++;
    Decision d;
    d.level = f.level;
    if (f.frameMs <= 0) {
        if (interpolating) {
            interpolating = false;
            interpolationChangedAt = frames;
            d.interpolation = -1;
        }
        return d;
    }
    // The rate first, whose target the level then follows (also without levels), then the interpolation
    double t = kCadenceShare * f.frameMs;
    if (rateSteps) {
        d.rate = stepRate(f, t, &d);
        if (d.rate) t = kCadenceShare * (d.rate > 0 ? f.slowerMs : f.fasterMs);
    }
    if (levels) {
        Decision level;
        d.level = chooseLevel(f, t, &level);
        if (d.level != f.level) {
            if (!d.rate) d.ms = level.ms;
            steppedUp = d.level > f.level;
            changedAt = frames;
        }
    }
    d.interpolate = interpolation(f, t, &d);
    return d;
}

// ---------------------------------------------------------------------------------------------------------------
// The driver's side

namespace {
struct FrameRateState {
    std::mutex m;
    uint32_t width = 0, height = 0;  // the main view's size with levels (0: none)
    // The main window's swapchain (none: no rate, no target); the presents' handlers read it without m
    std::atomic<VkSwapchainKHR> main{VK_NULL_HANDLE};
    bool steady = false;  // Steady Frame Rate held (with Vsync) at the last registration: its rate steps
    KFrameRateController controller;
    uint64_t levelChangedAt = 0;  // the frame of the last change of level or registration, for the log
    uint64_t rateChanges = 0;
    // The last frames' GPU times and levels, as their presents completed, and the interpolator's GPU times at the full
    // clock: a lock of their own, for completion handlers
    std::mutex samplesMutex;
    KFrameRateController::Sample samples[KFrameRateController::kSamples];
    uint32_t sampleCount = 0;
    double interpolationMs[8] = {};
    uint32_t interpolationCount = 0;
    // The controller's choice for the frames now recorded: interpolate them (interpolate.mm, swapchain.mm read it)
    std::atomic<bool> interpolate{false};
};
FrameRateState& g_fr = *new FrameRateState;
}  // namespace

// A level as dynamicresolution.mm has it (0: the full size) in parts, and back
static uint32_t parts(uint32_t level) { return level ? level : kDynamicParts; }
static uint32_t levelOf(uint32_t parts) { return parts >= kDynamicParts ? 0 : parts; }

// The setting's level (kDynamicMinLevel to kDynamicParts - 1; anything else: off)
static uint32_t settingLevel() {
    uint32_t n = (uint32_t)kmtlConfig().dynamicLevel;
    return n >= kDynamicMinLevel && n < kDynamicParts ? n : 0u;
}

// The frame time Steady Frame Rate holds the main window's frames to (0: none, no target)
static double frameMs() {
    return kmtlSteadyFps() && g_fr.main ? kmtlFrameMs(g_fr.main) : 0;
}

void kmtlFrameRateNoteFrame(uint32_t level, double gpuMs, VkSwapchainKHR swapchain) {
    // The main window's frames only: a pop-out window's present would add a small sample at the same level
    if (!swapchain || swapchain != g_fr.main.load(std::memory_order_relaxed)) return;
    if (gpuMs <= 0) return;
    std::lock_guard<std::mutex> lock(g_fr.samplesMutex);
    g_fr.samples[g_fr.sampleCount++ % KFrameRateController::kSamples] =
        {parts(level), gpuMs * kmtlGpuClockShare(), gpuMs};
}

// The interpolator's GPU time for a frame of the main window, as its command buffer completed
void kmtlFrameRateNoteInterpolation(double gpuMs, VkSwapchainKHR swapchain) {
    if (!swapchain || swapchain != g_fr.main.load(std::memory_order_relaxed) || gpuMs <= 0) return;
    std::lock_guard<std::mutex> lock(g_fr.samplesMutex);
    g_fr.interpolationMs[g_fr.interpolationCount++ % std::size(g_fr.interpolationMs)] = gpuMs * kmtlGpuClockShare();
}

// The interpolator's GPU time lately, at the full clock (0: not measured yet)
static double interpolationMs() {
    std::lock_guard<std::mutex> lock(g_fr.samplesMutex);
    uint32_t n = std::min<uint32_t>(g_fr.interpolationCount, std::size(g_fr.interpolationMs));
    return n ? kmtlMedian(g_fr.interpolationMs, n) : 0;
}

bool kmtlInterpolating(VkSwapchainKHR swapchain) {
    if (swapchain && swapchain != g_fr.main.load(std::memory_order_relaxed)) return false;
    return g_fr.interpolate.load(std::memory_order_relaxed);
}

// The samples, the newest first, into out (under g_fr.m); how many
static uint32_t takeSamples(KFrameRateController::Sample* out) {
    std::lock_guard<std::mutex> lock(g_fr.samplesMutex);
    uint32_t count = std::min(g_fr.sampleCount, KFrameRateController::kSamples);
    for (uint32_t i = 0; i < count; i++)
        out[i] = g_fr.samples[(g_fr.sampleCount - 1 - i) % KFrameRateController::kSamples];
    return count;
}

// The levels a frame may take (none without levels), for MetalFX's scalers: the target's grid, or without a target
// the full size and the lowest
KFrameRateLevels kmtlFrameRateLevels() {
    std::lock_guard<std::mutex> lock(g_fr.m);
    const KFrameRateController& c = g_fr.controller;
    KFrameRateLevels l;
    if (!g_fr.width) return l;
    if (c.levels) {
        for (uint32_t parts : c.grid)
            if (l.count < std::size(l.parts)) l.parts[l.count++] = parts;
    } else {
        l.parts[l.count++] = kDynamicParts;
        l.parts[l.count++] = c.lowest;
    }
    return l;
}

// The lowest level for a main view of this size shown at this one (kDynamicParts: none, no room below the render size).
// The hooks' least size (MetalFX Spatial: half the window or 3/4 of the render size, RenderScale.cs) when given, else the
// display's: the lowest level whose size the temporal scaler takes to the display by itself. Not below what the temporal
// scaler reaches from its input (most: 3x on an M5), whose output is made for the lowest, one step over it as a level's
// size is rounded; dynamic_level instead, if set
static uint32_t lowestLevel(uint32_t width, uint32_t height, uint32_t outW, uint32_t outH, uint32_t leastW,
                            uint32_t leastH) {
    float most = kmtlUpscaleMaxScale();
    uint32_t reach = most > 0 ? (uint32_t)std::ceil(kDynamicParts / most) + 1 : kDynamicMinLevel;
    uint32_t lowest = settingLevel();
    if (!lowest && leastW && leastH) {
        lowest = kDynamicParts;
        for (uint32_t l = kDynamicMinLevel; l < kDynamicParts; l++)
            if (kmtlDynamicScaled(width, l) >= leastW && kmtlDynamicScaled(height, l) >= leastH) { lowest = l; break; }
    } else if (!lowest) {
        // As upscale.mm's prepare() works out the temporal scaler's output: from the level's size, rounded
        lowest = kDynamicParts;
        for (uint32_t l = kDynamicMinLevel; l < kDynamicParts && most > 0; l++)
            if (kmtlUpscaleReach(kmtlDynamicScaled(width, l), most) >= outW &&
                kmtlUpscaleReach(kmtlDynamicScaled(height, l), most) >= outH) { lowest = l; break; }
    }
    return std::min(std::max(lowest, reach), kDynamicParts);
}

// The hooks, after each rebuild of the main view's targets (and before they are made): the main window's swapchain
// (none: no rate and no levels), the main view's size (0 x 0: none), the display's, and the least size a level may
// have (0 x 0: the display's rule). Levels only with Dynamic Resolution (and Steady Frame Rate's frame time, with
// Vsync) or the experiment's level; Steady Frame Rate alone registers the swapchain, for its rate's steps (the main
// view's size is then none); without either, nothing changes
KMTL_EXPORT void ksaMtlFrameRateView(VkSwapchainKHR swapchain, uint32_t width, uint32_t height, uint32_t outW,
                                     uint32_t outH, uint32_t leastW, uint32_t leastH) {
    KTRACE_FIRST();  // with a pool: a level change's command buffer and encoders, from a .NET thread
    std::lock_guard<std::mutex> lock(g_fr.m);
    g_fr.main = swapchain;
    {
        // The interpolator's time at the last size tells nothing of this one's
        std::lock_guard<std::mutex> samples(g_fr.samplesMutex);
        g_fr.interpolationCount = 0;
    }
    // Steady Frame Rate's, with the main window's swapchain to take its frame time from (with Vsync): its rate's
    // steps, and with Dynamic Resolution the levels; or the experiment's level. Vsync turned on later waits for the next
    // rebuild, levels and rate steps alike
    bool steady = kmtlSteadyFps() && kmtlFrameMs(swapchain) > 0;
    g_fr.steady = steady;
    if (!settingLevel() && !(steady && kmtlConfig().dynamicResolution)) width = height = 0;
    uint32_t viewW = width, viewH = height;  // for the log: the main view's size even where no level fits below it
    uint32_t lowest = width && height ? lowestLevel(width, height, outW, outH, leastW, leastH) : kDynamicParts;
    if (lowest >= kDynamicParts) width = height = 0;
    g_fr.width = width;
    g_fr.height = height;
    // With a target from the full size, without one at the lowest level
    double t = frameMs();
    KFrameRateController& c = g_fr.controller;
    c.start(lowest, width && t > 0, steady && kmtlConfig().lowerRateUnderHeavyLoad);
    g_fr.levelChangedAt = c.frames;
    // The GPU's clock, for the times of frames paced by Steady Frame Rate (gpuclock.mm), when the levels or the rate's
    // steps use them
    if (steady && (width || c.rateSteps)) kmtlGpuClockStart();
    // Images still there from before (a rebuild that kept them) take the level now, or the hooks' sizes and the
    // textures would part. The levels a target picks from made ahead; without one, the lowest
    std::vector<uint32_t> levels;
    if (t > 0)
        for (uint32_t l : c.grid) levels.push_back(levelOf(l));
    else
        levels = {0, levelOf(lowest)};
    kmtlDynamicSetView(width, height, levels);
    kmtlDynamicSetLevel(t > 0 ? 0 : levelOf(lowest));
    {
        std::lock_guard<std::mutex> samples(g_fr.samplesMutex);
        g_fr.sampleCount = 0;
    }
    KLOG(0, "dynamic resolution: main view %ux%u to %ux%u, level %u of %u, lowest %u (%s), target %.1f ms", viewW, viewH,
         outW, outH, kmtlDynamicLevelNow(), kDynamicParts, levelOf(lowest),
         settingLevel() ? "dynamic_level" : leastW ? "Spatial's least size" : "the display's", kCadenceShare * t);
}

// The main view's size at the level now: what the game's own sizes for it become
KMTL_EXPORT void ksaMtlFrameRateSize(uint32_t* width, uint32_t* height, uint32_t* level) {
    KTRACE_FIRST_PLAIN();
    std::lock_guard<std::mutex> lock(g_fr.m);
    *level = kmtlDynamicLevelNow();
    *width = kmtlDynamicScaled(g_fr.width, *level);
    *height = kmtlDynamicScaled(g_fr.height, *level);
}

// The rate's step as the log tells it
static void logRate(const KFrameRateController::Decision& d, double frame, double faster) {
    const KFrameRateController& c = g_fr.controller;
    int level = ++g_fr.rateChanges <= 20 ? 0 : 1;
    if (d.rate > 0)
        KLOG(level, "steady frame rate: slower, %.1f ms a frame (the lowest level at %.1f ms at the full clock, %.1f ms at %.0f MHz)",
             frame, d.ms, d.measured, kmtlGpuClockMhz());
    else if (d.expected > 0)
        KLOG(level, "steady frame rate: faster, %.1f ms a frame (the lowest level expected at %.1f ms at the full clock, x%.2f; now %.1f ms at %.0f MHz)",
             faster, d.expected, c.rateBias, d.measured, kmtlGpuClockMhz());
    else
        KLOG(level, "steady frame rate: faster, %.1f ms a frame (tried after %u frames, no GPU clock)", faster, c.rateUpWait);
}

// The hooks, at the start of the game's frame, before it records any of it: the rate's step, this frame's level,
// changed here, and the main view's size at it
KMTL_EXPORT void ksaMtlFrameRateBeginFrame(uint32_t* width, uint32_t* height, uint32_t* level) {
    KTRACE_FIRST();  // as above
    std::lock_guard<std::mutex> lock(g_fr.m);
    KFrameRateController& c = g_fr.controller;
    KFrameRateController::Sample samples[KFrameRateController::kSamples];
    KFrameRateController::Frame f;
    f.samples = samples;
    f.count = takeSamples(samples);
    f.level = parts(kmtlDynamicLevelNow());
    // Without a target (no main swapchain registered, as after a screenshot's rebuild, Steady Frame Rate off or no
    // cadence) nothing steps: the experiment's level, or the full size
    VkSwapchainKHR main = g_fr.main;
    f.frameMs = g_fr.steady ? frameMs() : 0;
    if (f.frameMs > 0 && c.rateSteps) {
        f.slowerMs = kmtlSteadyStep(main, 1, false);
        f.fasterMs = kmtlSteadyStep(main, -1, false);
    }
    f.clockKnown = kmtlGpuClockKnown();
    if (kmtlConfig().frameInterpolation) {
        f.interpolationMs = interpolationMs();
        if (f.frameMs > 0 && kmtlInterpolationFits(main)) {
            f.interpolationAllowed = true;
            f.lateShare = kmtlShownLateShare(main);
        }
    }
    KFrameRateController::Decision d = c.frame(f);
    if (d.rate) logRate(d, kmtlSteadyStep(main, d.rate, true), f.fasterMs);
    g_fr.interpolate = d.interpolate;
    if (d.interpolation)
        KLOG(1, "frame interpolation: frame %llu, %s (the frames %.1f ms with it at the full clock, its own %.1f; "
             "target %.1f ms, wait %u)%s", (unsigned long long)c.frames, d.interpolation > 0 ? "on" : "off",
             d.interpolationFrameMs, f.interpolationMs, kCadenceShare * f.frameMs, c.interpolationWait,
             d.late ? ", the frames came late" : "");
    uint32_t before = f.level;
    uint32_t want = !g_fr.width ? before : f.frameMs > 0 ? d.level : settingLevel() ? c.lowest : kDynamicParts;
    kmtlDynamicPrepare();
    if (want != before) {
        if (g_logLevel >= 1) {
            // The frames a step down is decided by, the newest first
            double ms[5] = {}, measured[5] = {};
            for (uint32_t i = 0, n = 0; i < f.count && n < 5; i++)
                if (samples[i].level == before) { ms[n] = samples[i].ms; measured[n++] = samples[i].measured; }
            KLOG(1, "dynamic resolution: frame %llu, %u -> %u after %llu frames (target %.1f ms, wait %u): newest %.1f, %.1f, %.1f, %.1f, %.1f ms (%.1f, %.1f, %.1f, %.1f, %.1f measured)",
                 (unsigned long long)c.frames, before, want, (unsigned long long)(c.frames - g_fr.levelChangedAt),
                 kCadenceShare * frameMs(),
                 c.upWait, ms[0], ms[1], ms[2], ms[3], ms[4], measured[0], measured[1], measured[2], measured[3], measured[4]);
        }
        kmtlDynamicSetLevel(levelOf(want));
        g_fr.levelChangedAt = c.frames;
    }
    *level = kmtlDynamicLevelNow();
    *width = kmtlDynamicScaled(g_fr.width, *level);
    *height = kmtlDynamicScaled(g_fr.height, *level);
}
