#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

// Scoped-aim smoothing for Halo 3 exports.
//
// A Halo 3 film stores each player's aim rounded to fixed steps (yaw 360/8192 degrees, pitch
// 180/2048). A steady turn is therefore replayed as uneven steps, which a scope magnifies into
// visible jitter. A separate fast pass records the aim of the whole range; the video pass then
// follows the smoothest path that stays within about half a rounding step of the recording.
// Because future aim is known there is no lag, and flicks cannot move by more than that bound.
// Recoil is added to the camera by the engine, not stored in the aim, so it is left untouched.
namespace NativeAim {
struct Sample { int32_t tick, player; float yaw, pitch; };
struct Offset { float yaw, pitch; };
constexpr double kPi = 3.14159265358979323846;
constexpr double kYawStep = 2*kPi/8192, kPitchStep = kPi/2048;
// Slightly over half a step, so rounding at an exact boundary cannot pinch the path.
constexpr double kBound = .55;
constexpr char kMagic[8] = {'M','C','C','A','I','M','0','1'};

inline double WrapAngle(double a) { while (a > kPi) a -= 2*kPi; while (a < -kPi) a += 2*kPi; return a; }

// Minimises the sum of squared changes in speed while every point stays within bound of raw.
inline std::vector<double> SmoothWithin(const std::vector<double>& raw, double bound, int iterations = 4000) {
    const int n = static_cast<int>(raw.size());
    std::vector<double> x(raw);
    if (n < 3) return x;
    auto clamp = [&](int i, double v) { return std::clamp(v, raw[i]-bound, raw[i]+bound); };
    for (int i = 0; i < n; ++i) {
        double sum = 0, weight = 0;
        for (int k = std::max(-4, -i); k <= 4 && i+k < n; ++k) { const double w = std::exp(-k*k/8.0); sum += w*raw[i+k]; weight += w; }
        x[i] = clamp(i, sum/weight);
    }
    std::vector<double> bend(static_cast<size_t>(n)+2, 0.0); // bend[i+1] belongs to point i; ends stay zero
    for (int pass = 0; pass < iterations; ++pass) {
        for (int i = 1; i+1 < n; ++i) bend[i+1] = x[i-1] - 2*x[i] + x[i+1];
        for (int i = 0; i < n; ++i) x[i] = clamp(i, x[i] - (bend[i] - 2*bend[i+1] + bend[i+2])/16);
    }
    return x;
}

// Offsets to add to the recorded aim, one per sample. Gaps and player changes are smoothed separately.
inline std::vector<Offset> SmoothOffsets(const std::vector<Sample>& samples) {
    std::vector<Offset> result(samples.size(), Offset{0, 0});
    for (size_t first = 0; first < samples.size();) {
        size_t last = first+1;
        while (last < samples.size() && samples[last].tick == samples[last-1].tick+1 && samples[last].player == samples[first].player) ++last;
        std::vector<double> yaw(last-first), pitch(last-first);
        for (size_t i = first; i < last; ++i) {
            yaw[i-first] = i == first ? samples[i].yaw : yaw[i-first-1] + WrapAngle(static_cast<double>(samples[i].yaw) - samples[i-1].yaw);
            pitch[i-first] = samples[i].pitch;
        }
        const auto y = SmoothWithin(yaw, kYawStep*kBound), p = SmoothWithin(pitch, kPitchStep*kBound);
        for (size_t i = first; i < last; ++i) result[i] = {static_cast<float>(y[i-first]-yaw[i-first]), static_cast<float>(p[i-first]-pitch[i-first])};
        first = last;
    }
    return result;
}

inline bool Save(const std::filesystem::path& file, const std::vector<Sample>& samples) {
    std::ofstream out(file, std::ios::binary|std::ios::trunc);
    out.write(kMagic, sizeof(kMagic));
    out.write(reinterpret_cast<const char*>(samples.data()), static_cast<std::streamsize>(samples.size()*sizeof(Sample)));
    out.close();
    return !out.fail();
}
inline bool Load(const std::filesystem::path& file, std::vector<Sample>& samples) {
    std::error_code error;
    const auto bytes = std::filesystem::file_size(file, error);
    if (error || bytes <= sizeof(kMagic) || (bytes-sizeof(kMagic))%sizeof(Sample) || bytes > 64u*1024*1024) return false;
    std::ifstream in(file, std::ios::binary);
    char magic[sizeof(kMagic)]{};
    if (!in.read(magic, sizeof(magic)) || std::memcmp(magic, kMagic, sizeof(magic))) return false;
    samples.resize(static_cast<size_t>((bytes-sizeof(kMagic))/sizeof(Sample)));
    if (!in.read(reinterpret_cast<char*>(samples.data()), static_cast<std::streamsize>(samples.size()*sizeof(Sample)))) return false;
    for (size_t i = 0; i < samples.size(); ++i)
        if (!std::isfinite(samples[i].yaw) || !std::isfinite(samples[i].pitch) || std::fabs(samples[i].yaw) > 7 || std::fabs(samples[i].pitch) > 2 || (i && samples[i].tick <= samples[i-1].tick)) return false;
    return true;
}

class Path {
public:
    void Set(std::vector<Sample> samples) { offsets_ = SmoothOffsets(samples); samples_ = std::move(samples); written_ = false; }
    bool Empty() const { return samples_.empty(); }
    void Reset() { written_ = false; }
    // forward points at six floats: forward then up. Returns true when an offset was applied.
    bool Apply(int32_t tick, float* forward) {
        // The main loop can run again without recomputing the observer; never add the offset twice.
        if (written_ && !std::memcmp(forward, last_, sizeof(last_))) return false;
        const auto at = std::lower_bound(samples_.begin(), samples_.end(), tick, [](const Sample& s, int32_t t) { return s.tick < t; });
        if (at == samples_.end() || at->tick != tick) return false;
        double yaw = std::atan2(forward[1], forward[0]), pitch = std::atan2(forward[2], std::hypot(forward[0], forward[1]));
        // Recoil moves the view a degree or two off the aim. Further away it is another camera
        // (dead, vehicle or free camera), which the recorded aim does not describe.
        if (std::fabs(WrapAngle(yaw-at->yaw)) > .09 || std::fabs(pitch-at->pitch) > .09) return false;
        const Offset& offset = offsets_[static_cast<size_t>(at-samples_.begin())];
        yaw += offset.yaw; pitch += offset.pitch;
        const float f[3] = {static_cast<float>(std::cos(yaw)*std::cos(pitch)), static_cast<float>(std::sin(yaw)*std::cos(pitch)), static_cast<float>(std::sin(pitch))};
        float u[3] = {forward[3], forward[4], forward[5]};
        const float along = u[0]*f[0]+u[1]*f[1]+u[2]*f[2];
        for (int i = 0; i < 3; ++i) u[i] -= along*f[i];
        const float length = std::sqrt(u[0]*u[0]+u[1]*u[1]+u[2]*u[2]);
        if (!(length > 1e-6f)) return false;
        for (int i = 0; i < 3; ++i) { forward[i] = f[i]; forward[i+3] = u[i]/length; }
        return true;
    }
    // Call once per frame after every camera change, with the basis the engine will show.
    void Shown(const float* forward) { std::memcpy(last_, forward, sizeof(last_)); written_ = true; }
private:
    std::vector<Sample> samples_;
    std::vector<Offset> offsets_;
    float last_[6]{};
    bool written_ = false;
};
}
