#pragma once
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <cstdint>

// Startup-only adapter for the private, version-pinned Halo 3 DLL instance.
// Call before InitializeGame, and only for automatic saved-film recording.
// Used by the normal-speed audio pass. Removes the two-tick render catch-up
// ceiling while retaining native elapsed time, seek boundaries and pause.
bool InitializeNativePlaybackTiming(HMODULE module,
    void (*logger)(const char* event, const char* detail));
// Install before engine startup; enable only after the initial frame is primed.
bool InitializeNativeFrameStep(HMODULE module, void (*logger)(const char*, const char*));
void EnableNativeFrameStep(bool enabled);
// Offline export, every title: 1 = 60 fps (one frame per tick), 2 = 120 fps (interpolated in-between frames).
void SetNativeExportFramesPerTick(int frames);
void CompleteNativeExportFrame();
uint64_t NativeExportFrameStepCount();
// Forward-only state warm-up. No frames/audio are recorded; native per-tick
// simulation is retained and its budget is bounded at the requested tick.
bool InitializeNativeWarmup(HMODULE module, void (*logger)(const char*, const char*));
bool BeginNativeWarmup(int32_t targetTick);
bool NativeWarmupComplete(int32_t targetTick);
void EnableNativeWarmup(bool enabled);
// Halo 3: stops time while the warm-up still caps ticks at its target. Returns true once every
// main-loop pass that began earlier has finished; call until then before ending the warm-up.
bool HoldNativeWarmupClock();
// Ticks before the warm-up target that are rendered one frame per tick so per-view history
// (exposure, bloom) matches ordinary playback. Default 600 (10 s); 0 restores the old behaviour.
void SetNativeWarmupSettleTicks(int32_t ticks);
// Returns a consumed frame credit when that frame rendered without advancing the film, so the
// next frame repeats the step instead of the capture slipping one tick.
void RetryNativeExportFrame();
// Opening film ticks that a warm-up also renders one frame per tick: the engine sets up
// per-frame camera state there that fast-forwarding leaves wrong for the rest of the film.
void SetNativeWarmupHeadTicks(int32_t ticks);
// Halo 3 scoped-aim smoothing (NativeAimSmoothing.h). A warm-up-only pass records the watched
// player's aim: request it before InitializeNativeFrameStep, save it once the warm-up completes.
void RequestNativeAimRecording();
bool SaveNativeAimPath(const wchar_t* file, size_t& samples);
// The video pass follows the smoothed path. Call before playback starts.
bool LoadNativeAimPath(const wchar_t* file, size_t& samples);
