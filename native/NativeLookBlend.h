#pragma once
#include <cmath>
#include <cstring>

// 120 fps look-direction blend, shared by every title's frame-step adapter.
//
// The engines interpolate positions between the previous and the current tick, but a film's
// first-person look direction changes only on ticks: at 120 fps a strafe moved on every frame
// while a turn moved on every second one. After the native observer update, the observer's
// forward/up basis is therefore blended between the last two ticks by the engine's own tick
// fraction (interpolation state: +0 current snapshot index, +4 fraction in [0,1)).
struct NativeLookBlend {
    struct Basis { float f[3], u[3]; };
    Basis previous{}, current{}, written{};
    int index = -1;
    bool valid = false, wrote = false;

    void Reset() { index = -1; valid = wrote = false; }
    // forward points at six floats: forward then up. Game thread only.
    void Apply(float* forward, const unsigned char* interpolation) {
        Basis native{};
        std::memcpy(&native, forward, sizeof(native));
        // The main loop can run again before the frame is captured without recomputing the
        // observer; the basis found is then the one written last time, not the engine's.
        const bool stale = wrote && !std::memcmp(&native, &written, sizeof(native));
        if (interpolation[0] != index) {
            if (stale) return; // a tick without a fresh observer result: keep what is shown
            previous = valid ? current : native;
            current = native; index = interpolation[0]; valid = true;
        } else if (!stale) current = native;
        float a = 0;
        std::memcpy(&a, interpolation + 4, sizeof(a));
        const float dot = previous.f[0]*current.f[0] + previous.f[1]*current.f[1] + previous.f[2]*current.f[2];
        Basis out = current;
        // More than about forty degrees in one tick is a camera cut, not a turn.
        if (a >= 0.0f && a < 1.0f && dot >= 0.766f) {
            for (int i = 0; i < 3; ++i) {
                out.f[i] = previous.f[i]*(1 - a) + current.f[i]*a;
                out.u[i] = previous.u[i]*(1 - a) + current.u[i]*a;
            }
            if (!Normalize(out.f)) out = current;
            else {
                const float along = out.u[0]*out.f[0] + out.u[1]*out.f[1] + out.u[2]*out.f[2];
                for (int i = 0; i < 3; ++i) out.u[i] -= along*out.f[i];
                if (!Normalize(out.u)) out = current;
            }
        }
        std::memcpy(forward, &out, sizeof(out));
        written = out; wrote = true;
    }
private:
    static bool Normalize(float* v) {
        const float n = std::sqrt(v[0]*v[0] + v[1]*v[1] + v[2]*v[2]);
        if (!(n > 1e-6f)) return false;
        v[0] /= n; v[1] /= n; v[2] /= n;
        return true;
    }
};
