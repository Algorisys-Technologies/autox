// Text map: which strings are currently painted where, per drawing surface.
//
// Pure C++ with no Windows headers, so it is unit-tested on Linux (tests/native/textmap_test.cpp).
//
// A surface is either a window (coordinates = client coordinates of the HWND) or a memory DC
// (coordinates = device coordinates of the DC's bitmap). Text drawn into a memory DC moves to a
// window when the app blits it (double buffering, VB6 AutoRedraw, owner-drawn grids).
//
// Rules that keep the map close to what is on screen:
//   * New text replaces older text it overpaints (overlap >= half of the smaller run).
//   * A paint pass (BeginPaint), an opaque fill or a blit clears runs whose center is inside the area.
//   * A surface keeps at most kMaxRunsPerSurface runs; the oldest are dropped first.
#pragma once

#include <algorithm>
#include <cstdint>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

namespace rpa {

struct Box {
    int l = 0, t = 0, r = 0, b = 0;

    int width() const { return r - l; }
    int height() const { return b - t; }
    bool empty() const { return r <= l || b <= t; }
    long long area() const { return empty() ? 0 : static_cast<long long>(width()) * height(); }
    int cx() const { return l + width() / 2; }
    int cy() const { return t + height() / 2; }
    bool contains(int x, int y) const { return x >= l && x < r && y >= t && y < b; }
    Box offset(int dx, int dy) const { return {l + dx, t + dy, r + dx, b + dy}; }

    static Box intersect(const Box& a, const Box& c) {
        return {std::max(a.l, c.l), std::max(a.t, c.t), std::min(a.r, c.r), std::min(a.b, c.b)};
    }
    static Box normalized(int x1, int y1, int x2, int y2) {
        return {std::min(x1, x2), std::min(y1, y2), std::max(x1, x2), std::max(y1, y2)};
    }
};

/// Surface key: a window handle, or a memory DC handle tagged with the top bit.
using SurfaceKey = std::uint64_t;
constexpr SurfaceKey kMemoryTag = 1ull << 63;
inline SurfaceKey WindowSurface(std::uint64_t hwnd) { return hwnd & ~kMemoryTag; }
inline SurfaceKey MemorySurface(std::uint64_t hdc) { return hdc | kMemoryTag; }
inline bool IsMemorySurface(SurfaceKey k) { return (k & kMemoryTag) != 0; }

struct Run {
    Box box;
    std::wstring text;
    std::uint64_t seq = 0;  // insertion order, used for "oldest first" eviction
};

class TextMap {
public:
    static constexpr std::size_t kMaxRunsPerSurface = 4000;

    void add(SurfaceKey s, const Box& box, std::wstring text) {
        if (box.empty() || text.empty()) return;
        std::lock_guard lock(mu_);
        auto& runs = surfaces_[s];
        std::erase_if(runs, [&](const Run& r) { return overpaints(box, r.box); });
        runs.push_back({box, std::move(text), ++seq_});
        if (runs.size() > kMaxRunsPerSurface) runs.erase(runs.begin(), runs.begin() + (runs.size() - kMaxRunsPerSurface));
    }

    /// Removes runs whose center lies inside the area (it was repainted, filled or blitted over).
    void clear(SurfaceKey s, const Box& area) {
        std::lock_guard lock(mu_);
        auto it = surfaces_.find(s);
        if (it == surfaces_.end()) return;
        std::erase_if(it->second, [&](const Run& r) { return area.contains(r.box.cx(), r.box.cy()); });
    }

    void clearAll(SurfaceKey s) {
        std::lock_guard lock(mu_);
        surfaces_.erase(s);
    }

    /// Copies runs from src (centered inside srcArea) to dst, mapping srcArea onto dstArea.
    /// Handles both BitBlt (same size) and StretchBlt (scaled). Runs already in dstArea are cleared first.
    /// Areas are passed as drawn, so a mirrored StretchBlt has l > r. Mapping handles that; containment uses normalized areas.
    void blit(SurfaceKey src, const Box& srcRaw, SurfaceKey dst, const Box& dstRaw) {
        const Box srcArea = srcRaw, dstArea = dstRaw;
        const Box srcN = Box::normalized(srcRaw.l, srcRaw.t, srcRaw.r, srcRaw.b);
        const Box dstN = Box::normalized(dstRaw.l, dstRaw.t, dstRaw.r, dstRaw.b);
        if (srcN.empty() || dstN.empty()) return;
        std::lock_guard lock(mu_);
        std::vector<Run> moved;
        if (auto it = surfaces_.find(src); it != surfaces_.end()) {
            const double sx = static_cast<double>(dstArea.width()) / srcArea.width();
            const double sy = static_cast<double>(dstArea.height()) / srcArea.height();
            for (const auto& r : it->second) {
                if (!srcN.contains(r.box.cx(), r.box.cy())) continue;
                auto map = [&](int x, int y) {
                    return std::pair{dstArea.l + static_cast<int>((x - srcArea.l) * sx), dstArea.t + static_cast<int>((y - srcArea.t) * sy)};
                };
                auto [l, t] = map(r.box.l, r.box.t);
                auto [rr, b] = map(r.box.r, r.box.b);
                moved.push_back({Box::normalized(l, t, rr, b), r.text, 0});   // mirrored blits invert the box
            }
        }
        auto& out = surfaces_[dst];
        std::erase_if(out, [&](const Run& r) { return dstN.contains(r.box.cx(), r.box.cy()); });
        for (auto& m : moved) {
            m.seq = ++seq_;
            out.push_back(std::move(m));
        }
        if (out.size() > kMaxRunsPerSurface) out.erase(out.begin(), out.begin() + (out.size() - kMaxRunsPerSurface));
    }

    struct Entry {
        SurfaceKey surface;
        Run run;
    };

    /// Window surfaces only, in insertion order.
    std::vector<Entry> snapshot() const {
        std::lock_guard lock(mu_);
        std::vector<Entry> out;
        for (const auto& [k, runs] : surfaces_) {
            if (IsMemorySurface(k)) continue;
            for (const auto& r : runs) out.push_back({k, r});
        }
        std::sort(out.begin(), out.end(), [](const Entry& a, const Entry& b) { return a.run.seq < b.run.seq; });
        return out;
    }

    /// Drops window surfaces the predicate says are gone (destroyed windows).
    template <class IsAlive>
    void prune(IsAlive alive) {
        std::lock_guard lock(mu_);
        std::erase_if(surfaces_, [&](const auto& kv) { return !IsMemorySurface(kv.first) && !alive(kv.first); });
    }

    std::size_t surfaceCount() const {
        std::lock_guard lock(mu_);
        return surfaces_.size();
    }

    std::size_t runCount() const {
        std::lock_guard lock(mu_);
        std::size_t n = 0;
        for (const auto& [k, runs] : surfaces_) n += runs.size();
        return n;
    }

private:
    static bool overpaints(const Box& a, const Box& b) {
        const long long inter = Box::intersect(a, b).area();
        const long long smaller = std::min(a.area(), b.area());
        return smaller > 0 && inter * 2 >= smaller;
    }

    mutable std::mutex mu_;
    std::unordered_map<SurfaceKey, std::vector<Run>> surfaces_;
    std::uint64_t seq_ = 0;
};

}  // namespace rpa
