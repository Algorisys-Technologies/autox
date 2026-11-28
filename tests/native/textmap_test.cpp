// Host-side unit tests for native/gdihook/textmap.hpp. Built and run by scripts/build.sh with the host g++.
#include "../../native/gdihook/textmap.hpp"

#include <cstdio>
#include <cstdlib>

using namespace rpa;

static int g_failed = 0;
#define CHECK(cond)                                                              \
    do {                                                                         \
        if (!(cond)) { std::printf("FAIL %s:%d  %s\n", __FILE__, __LINE__, #cond); ++g_failed; } \
    } while (0)

static std::vector<std::wstring> Texts(const TextMap& m) {
    std::vector<std::wstring> out;
    for (auto& e : m.snapshot()) out.push_back(e.run.text);
    return out;
}

static void overpaint_replaces_older_text() {
    TextMap m;
    auto w = WindowSurface(0x100);
    m.add(w, {16, 210, 120, 228}, L"Status: ready");
    m.add(w, {16, 210, 200, 228}, L"Status: saved Ada Lovelace");
    auto t = Texts(m);
    CHECK(t.size() == 1);
    CHECK(t[0] == L"Status: saved Ada Lovelace");
}

static void adjacent_text_is_kept() {
    TextMap m;
    auto w = WindowSurface(0x100);
    m.add(w, {16, 130, 116, 152}, L"INV1001");
    m.add(w, {116, 130, 216, 152}, L"120.00");
    CHECK(Texts(m).size() == 2);
}

static void paint_pass_clears_area() {
    TextMap m;
    auto w = WindowSurface(0x100);
    m.add(w, {16, 210, 120, 228}, L"Status: ready");
    m.add(w, {16, 19, 100, 37}, L"First name:");
    m.clear(w, {0, 200, 500, 240});
    auto t = Texts(m);
    CHECK(t.size() == 1);
    CHECK(t[0] == L"First name:");
}

static void blit_moves_memory_text_to_window() {
    TextMap m;
    auto mem = MemorySurface(0xABC);
    auto w = WindowSurface(0x200);
    m.add(mem, {4, 4, 120, 20}, L"Buffered total: 505.75");
    m.add(mem, {4, 300, 120, 316}, L"outside the blitted area");
    m.blit(mem, {0, 0, 300, 70}, w, {16, 250, 316, 320});
    auto snap = m.snapshot();
    CHECK(snap.size() == 1);   // memory surfaces are not reported, only the blitted window copy
    CHECK(snap[0].surface == w);
    CHECK(snap[0].run.text == L"Buffered total: 505.75");
    CHECK(snap[0].run.box.l == 20 && snap[0].run.box.t == 254);
}

static void blit_clears_destination_first() {
    TextMap m;
    auto mem = MemorySurface(0xABC);
    auto w = WindowSurface(0x200);
    m.add(w, {20, 254, 120, 270}, L"old frame");
    m.blit(mem, {0, 0, 300, 70}, w, {16, 250, 316, 320});   // source has nothing: area is now blank
    CHECK(Texts(m).empty());
}

static void stretch_blit_scales() {
    TextMap m;
    auto mem = MemorySurface(1);
    auto w = WindowSurface(2);
    m.add(mem, {10, 10, 50, 20}, L"x2");
    m.blit(mem, {0, 0, 100, 100}, w, {0, 0, 200, 200});
    auto s = m.snapshot();
    CHECK(s.size() == 1);
    CHECK(s[0].run.box.l == 20 && s[0].run.box.r == 100 && s[0].run.box.b == 40);
}

static void mirrored_stretch_blit_flips_and_normalizes() {
    TextMap m;
    auto mem = MemorySurface(1);
    auto w = WindowSurface(2);
    m.add(mem, {10, 0, 30, 10}, L"left");
    m.blit(mem, {0, 0, 100, 10}, w, {100, 0, 0, 10});   // horizontal mirror: dst l > r
    auto s = m.snapshot();
    CHECK(s.size() == 1);
    CHECK(!s[0].run.box.empty());
    CHECK(s[0].run.box.l == 70 && s[0].run.box.r == 90);
}

static void prune_drops_dead_windows() {
    TextMap m;
    m.add(WindowSurface(1), {0, 0, 10, 10}, L"a");
    m.add(WindowSurface(2), {0, 0, 10, 10}, L"b");
    m.add(MemorySurface(3), {0, 0, 10, 10}, L"mem");
    m.prune([](SurfaceKey k) { return k == WindowSurface(2); });
    CHECK(m.surfaceCount() == 2);   // window 2 + the memory surface
    CHECK(Texts(m).size() == 1 && Texts(m)[0] == L"b");
}

static void cap_evicts_oldest() {
    TextMap m;
    auto w = WindowSurface(9);
    for (int i = 0; i < static_cast<int>(TextMap::kMaxRunsPerSurface) + 10; ++i)
        m.add(w, {i * 20, 0, i * 20 + 10, 10}, L"t" + std::to_wstring(i));
    auto t = Texts(m);
    CHECK(t.size() == TextMap::kMaxRunsPerSurface);
    CHECK(t.front() == L"t10");
}

int main() {
    overpaint_replaces_older_text();
    adjacent_text_is_kept();
    paint_pass_clears_area();
    blit_moves_memory_text_to_window();
    blit_clears_destination_first();
    stretch_blit_scales();
    mirrored_stretch_blit_flips_and_normalizes();
    prune_drops_dead_windows();
    cap_evicts_oldest();
    if (g_failed) { std::printf("%d check(s) failed\n", g_failed); return 1; }
    std::printf("textmap: all tests passed\n");
    return 0;
}
