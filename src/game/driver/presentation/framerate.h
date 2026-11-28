// The Frame Rate section's controller (framerate.mm): each frame's choice of Steady Frame Rate's rate, of dynamic
// resolution's level and of frame interpolation, from the frame times the rate holds and the last frames' GPU times,
// without the driver around it (the locks, the swapchain's steps, the levels' textures, the interpolator). framerate.mm
// runs it at the start of each of the game's frames; the driver's tests (tests/) run it on frame times of their own.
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
        // Frame interpolation (Interpolate Above the Limit): whether it may run (the row on, at the rate's own step of
        // 60 FPS, two refreshes of the display), its own GPU time lately at the full clock (0: not measured yet), and
        // the share of the last frames the display showed later than their slot
        bool interpolationAllowed = false;
        double interpolationMs = 0, lateShare = 0;
    };
    // The choice: the rate's step, the level and whether to interpolate, and for the log the frames' time it was
    // decided by (at the full clock and as measured), what the model expected (0: nothing expected), and the
    // interpolation's change (1: on, -1: off, 0: as it was) and the frames' time with it
    struct Decision {
        int rate = 0;  // 1: the next slower rate, -1: the next faster, 0: this one
        uint32_t level = kDynamicParts;
        bool interpolate = false;
        int interpolation = 0;
        double ms = 0, measured = 0, expected = 0, interpolationFrameMs = 0;
        bool late = false;  // the interpolation went off because the frames came late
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
    // rate's last expectation and bias, and whether the frames are interpolated, since when, the wait to try again and
    // the tries that ended with frames shown late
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
    bool interpolating = false;
    uint64_t interpolationChangedAt = 0;
    uint32_t interpolationWait = 0, interpolationLateTries = 0;

  private:
    uint32_t samplesAt(const Frame& f, uint32_t level, double* ms, double* measured = nullptr) const;
    int stepRate(const Frame& f, double t, Decision* d);
    uint32_t chooseLevel(const Frame& f, double t, Decision* d);
    bool interpolation(const Frame& f, double t, Decision* d);
};
