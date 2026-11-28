// The Frame Rate section's controller (framerate.mm): each frame's choice of Steady Frame Rate's rate and of dynamic
// resolution's level, from the frame times the rate holds and the last frames' GPU times, without the driver around
// it (the locks, the swapchain's steps, the levels' textures). framerate.mm runs it at the start of each of the
// game's frames; the driver's tests (tests/) run it on frame times of their own.
#pragma once
#include "kmtl.h"

struct KFrameRateController {
    // A frame's GPU time as its present completed: its level (in parts of the main view's size, kDynamicParts the full
    // size), the time at the GPU's full clock and as measured
    struct Sample { uint32_t level; double ms, measured; };
    static constexpr uint32_t kSamples = 16;  // the last frames' kept

    // What a frame's choice is made from
    struct Frame {
        const Sample* samples = nullptr;  // the last frames' GPU times, the newest first
        uint32_t count = 0;
        uint32_t level = kDynamicParts;   // the level now
        double frameMs = 0;               // the frame time the rate holds now (0: no target, nothing changes)
        double slowerMs = 0, fasterMs = 0;  // the next slower and faster rate's (0: none that way)
        bool clockKnown = false;          // the GPU's clock read (gpuclock.mm): the times tell the load
    };
    // The choice: the rate's step and the level, and for the log the frames' time it was decided by (at the full clock
    // and as measured) and what the model expected (0: nothing expected)
    struct Decision {
        int rate = 0;  // 1: the next slower rate, -1: the next faster, 0: this one
        uint32_t level = kDynamicParts;
        double ms = 0, measured = 0, expected = 0;
    };

    // A start, at each registration: the lowest level (kDynamicParts: no levels), whether the levels follow the
    // target and whether the rate steps (Lower Rate Under Heavy Load)
    void start(uint32_t lowestLevel, bool levelsFollow, bool rateSteps);
    Decision frame(const Frame& f);

    // The levels a target picks from, the highest first: the full size, every kGridStep down to the lowest, and the
    // lowest
    std::vector<uint32_t> grid{kDynamicParts};
    uint32_t lowest = kDynamicParts;
    // The GPU time expected at another level from the time at this one: half of it stays at any level (the shadows,
    // the terrain's modifiers, MetalFX), half follows the pixel count
    static double expectedAt(double ms, uint32_t level, uint32_t now);

    // State (start() resets it): frames seen, the levels' and the rate's last change and wait, a level's ceiling, the
    // rate's last expectation and bias
    bool levels = false, rateSteps = false;
    uint64_t frames = 0;
    uint64_t changedAt = 0;
    bool steppedUp = false;
    uint32_t upWait = 0;
    uint32_t ceiling = 0, ceilingWait = 0;
    uint64_t ceilingUntil = 0;
    uint64_t rateChangedAt = 0;
    bool rateSteppedUp = false;
    uint32_t rateUpWait = 0;
    double rateExpected = 0, rateBias = 1;

  private:
    uint32_t samplesAt(const Frame& f, uint32_t level, double* ms, double* measured = nullptr) const;
    int stepRate(const Frame& f, double t, Decision* d);
    uint32_t chooseLevel(const Frame& f, double t, Decision* d);
};
