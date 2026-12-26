# KSA Metal's tests

Tests of the driver that run without the game. `ksa-metal-tests` is linked with the driver's own objects, so it
calls the same code the library runs, including functions the library doesn't export. CMake builds it with the
driver, into `deps/build/cmake/src/game/driver/tests/`.

| Test | What it checks | Runs |
|---|---|---|
| `driver-smoke` | an instance and a device on the Mac's GPU, buffers in host-visible memory, a fill and a copy in a command buffer, a submit, a fence, the copy read back; then 40,000 copies in 20,000 recordings begun before one submit, read back in order; it fails after 60 s, as a full Metal queue blocks for good | after every build (`build.sh`) |
| `msl-patches` | the text rewrites of translated MSL (`shaders/mslpatch.cpp`), on small shaders written for the test: the selection mask's stores taken out, an override's specialization values, intersectors, a struct's fields, writes to 16-bit float images rounded to nearest | after every build |
| `frame-rate` | the Frame Rate section's controller (`presentation/framerate.h`) on frames of its own: a light scene stays at the full size, a heavy one goes down within 20 frames to a level that holds 60 and stays there, two slow frames in a row every 5-16 frames change nothing, a scene no level helps steps to 40 once, a heavy moment that passes comes back to the full size, 40 comes back to 60 (at the full size, and at a lower level after a scene that needed one), the model expects less time at a lower level, never under half; frame interpolation goes on in a light scene and stays, never in a heavy one (and no level drops for it), goes off when a scene gets heavier with the level kept, after frames that came late tries again rarely and after three such tries not at all, stays on with a quarter of the frames late, runs without Dynamic Resolution too, goes off before the rate steps to 40 and comes back with 60, never runs where it isn't allowed, and two slow frames in a row don't turn it off | after every build |
| `shader-corpus` | every translation of a recorded run again: its key from the recorded inputs, its MSL against the recorded one, Metal's compile of it | by hand, on a recorded corpus |

```bash
ctest --test-dir deps/build/cmake -R driver-smoke # the smoke test
ctest --test-dir deps/build/cmake -R msl-patches  # the MSL rewrites
ctest --test-dir deps/build/cmake -R frame-rate   # the frame rate controller
ctest --test-dir deps/build/cmake -L corpus     # the shader corpus test
```

## The shader corpus

A corpus is recorded by the driver while the game runs: with `KSA_MTL_SHADER_CORPUS=<dir>` (the port settings'
`shader_corpus`), each translation's inputs and result go to the folder once, translated by that build (the shader
cache is left out). A benchmark run records the shaders of the places it plays, and more runs into the same folder add
to it:

```bash
dist/ksa-macos-port/benchmark.sh mixed --defaults --port "shader_corpus=$HOME/Library/Caches/Kitten Space Agency/corpus"
dist/ksa-macos-port/benchmark.sh tour --defaults --port "shader_corpus=$HOME/Library/Caches/Kitten Space Agency/corpus"
```

`~/Library/Caches/Kitten Space Agency/corpus` is where the test looks (`-DKSA_MTL_CORPUS_DIR=<dir>` changes it). The
corpus holds the game's shaders, so it stays on the Mac that recorded it and never goes into the repository.

| File | Holds |
|---|---|
| `<module hash>.spv` | a shader module, as the game created it |
| `<translation key>.in` | the rest of the inputs: entry point, stage, options, set layouts, specialization data, and the settings that shape a translation (`shader_constant_memory`, `skip_shadows_on_unlit_sides`, `shared_shadow_samples`, `simpler_light_under_clouds`, `spec`) |
| `<translation key>.out` | the result, as the shader cache stores it |

The test recomputes each translation's key from its `.in` file first: a different key means the record leaves out an
input, or the translator's version (`kTranslatorVersion` in `translate.mm`) changed, and the corpus needs recording
again. A translation recorded with other settings than the test's is skipped. A changed translation fails the test and
goes, before and now, to `$TMPDIR/ksa-metal-corpus/` as `<key>.recorded.txt` and `<key>.now.txt`: the entry point and
flags, then the MSL (`ksa-metal-tests corpus --out <dir> <corpus>` picks the folder). Once the change is the intended
one, `ksa-metal-tests corpus --update <corpus>` records the new results.
