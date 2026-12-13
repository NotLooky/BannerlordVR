#pragma once
#include <windows.h>
#include <cstdint>
#include <cstring>

namespace bvr_physics {

// Everything the physics calls or reads inside TaleWorlds.Native.dll, found in
// the loaded image by its code rather than pinned to one game build's
// addresses: a game update that only moves code keeps working (the 1.5.6 beta
// patch of 2026-11-06 moved every function and broke a per-hash table).
// Each item must match exactly once; a miss or a double match leaves it 0 and
// sets its bit in `missing`, and whatever needs it refuses as before.
// Verified 2026-11-06 against 1.4.8 (24573425) and the 1.5.6 beta (fa3eb85f...).
struct EngineBuild
{
    uintptr_t release, force, mass, torque, refresh, paletteIndex, paletteGlobal, frameGlobal, pose;
    uintptr_t clockTable;                              // corpse death timer clocks (CorpseKeeper)
    int32_t timerStart, timerClock, timerDuration, filed; // agent fields of that timer
    int32_t missionRagdolls;                            // mission's ragdoll list (begin, end)
    uint32_t missing;                                   // bit per item below
};

enum : uint32_t
{
    MissRelease = 1, MissPalette = 2, MissRefresh = 4, MissPose = 8,
    MissBodyVtable = 16, MissCorpseTimer = 32, MissMissionList = 64, MissImage = 128
};

namespace detail {

constexpr int16_t X = -1; // any byte (an address or offset that moves between builds)

struct Range { const uint8_t* begin; size_t size; };

inline bool sections(const uint8_t* module, Range& text, Range& rdata)
{
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(module);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0 || dos->e_lfanew > 0x1000) return false;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(module + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64) return false;
    text = rdata = Range{};
    const IMAGE_SECTION_HEADER* s = IMAGE_FIRST_SECTION(nt);
    for (int i = 0; i < nt->FileHeader.NumberOfSections; i++, s++)
    {
        const Range r{ module + s->VirtualAddress, s->Misc.VirtualSize };
        if (std::memcmp(s->Name, ".text", 6) == 0) text = r;
        else if (std::memcmp(s->Name, ".rdata", 7) == 0) rdata = r;
    }
    return text.size && rdata.size;
}

template <size_t N>
bool match(const uint8_t* at, const int16_t (&pattern)[N])
{
    for (size_t i = 0; i < N; i++)
        if (pattern[i] != X && at[i] != static_cast<uint8_t>(pattern[i])) return false;
    return true;
}

// The one place in .text the pattern matches and `accept` agrees; 0 for none or several.
template <size_t N, typename Accept>
const uint8_t* unique(const Range& text, const int16_t (&pattern)[N], Accept accept)
{
    const uint8_t* found = nullptr;
    const uint8_t* end = text.begin + text.size - N;
    for (const uint8_t* p = text.begin; p <= end; p++)
    {
        p = static_cast<const uint8_t*>(std::memchr(p, pattern[0], static_cast<size_t>(end - p) + 1));
        if (!p) break;
        if (!match(p, pattern) || !accept(p)) continue;
        if (found) return nullptr;
        found = p;
    }
    return found;
}
template <size_t N>
const uint8_t* unique(const Range& text, const int16_t (&pattern)[N])
{
    return unique(text, pattern, [](const uint8_t*) { return true; });
}

inline int32_t i32(const uint8_t* at) { int32_t v; std::memcpy(&v, at, 4); return v; }
// Target of a rip-relative operand whose disp32 sits at `disp` in an instruction ending at `next`.
inline const uint8_t* rip(const uint8_t* disp, const uint8_t* next) { return next + i32(disp); }

// Function prologues the physics already checked byte for byte at its fixed addresses.
constexpr int16_t ReleaseCode[] = {
    0x48,0x89,0x5c,0x24,0x08,0x57,0x48,0x83,0xec,0x20,0x4c,0x8b,0x82,0x10,0x08,0x00,
    0x00,0x48,0x8b,0xda,0x48,0x8b,0xf9,0x4d,0x85,0xc0,0x74,0x5e,0x41,0x0f,0xb7,0x40,
    0x40,0x66,0x83,0xe8,0x02,0x66,0x83,0xf8,0x02,0x77,0x4f,0xf3,0x41,0x0f,0x10,0x48 };
constexpr int16_t RefreshCode[] = { 0x48,0x8b,0xc4,0x48,0x89,0x58,0x18,0x48,0x89,0x78,0x20,0x55,0x48,0x8d,0x68,0xc8 };
constexpr int16_t PoseCode[] = { 0x48,0x8b,0xc4,0x55,0x57,0x41,0x56,0x41,0x57,0x48,0x8d,0xa8,0x08,0xfc,0xff,0xff };
constexpr int16_t MassCode[] = { 0x40,0x57,0x41,0x56,0x41,0x57,0x48,0x83,0xec,0x40,0x48,0xc7,
    0x44,0x24,0x20,0xfe,0xff,0xff,0xff,0x48,0x89,0x5c,0x24,0x60 };
constexpr int16_t TorqueCode[] = { 0x40,0x57,0x48,0x83,0xec,0x50,0x48,0xc7,0x44,0x24,0x20,0xfe,0xff,0xff,0xff };
// The palette slot allocator: mov rax,[frameGlobal] ... mov rdx,[paletteGlobal] / add rdx,0C28h.
constexpr int16_t PaletteCode[] = {
    0x48,0x89,0x5c,0x24,0x08,0x57,0x48,0x83,0xec,0x20,0x48,0x8b,0x05,X,X,X,X,
    0x48,0x8b,0xd9,0x8b,0xb8,0x8c,0x02,0x00,0x00,0x8b,0x41,0x44,0x39,0x79,0x4c,0x74,X,
    0x48,0x8b,0x15,X,X,X,X,0x48,0x81,0xc2,0x28,0x0c,0x00,0x00 };
// The corpse filing check: movss xmm1,[rcx+duration] / movsxd rax,[rcx+clock] /
// lea r14,[clockTable] / mov rax,[r14+rax*8] / sub rax,[rcx+start].
constexpr int16_t TimerCode[] = {
    0xf3,0x0f,0x10,0x89,X,X,X,X, 0x48,0x63,0x81,X,X,X,X, 0x4c,0x8d,0x35,X,X,X,X,
    0x49,0x8b,0x04,0xc6, 0x48,0x2b,0x81,X,X,X,X };

inline EngineBuild resolve(const uint8_t* module)
{
    EngineBuild b{};
    Range text, rdata;
    if (!sections(module, text, rdata)) { b.missing = 0xff; return b; }
    const auto rva = [module](const uint8_t* p) { return p ? static_cast<uintptr_t>(p - module) : 0; };

    const uint8_t* release = unique(text, ReleaseCode);
    b.release = rva(release);
    if (!release) b.missing |= MissRelease;
    // mov r9,[rdi+list] in the release body: the mission's ragdoll list.
    for (const uint8_t* p = release; p && p < release + 0x100; p++)
        if (p[0] == 0x4c && p[1] == 0x8b && p[2] == 0x8f) { b.missionRagdolls = i32(p + 3); break; }
    if (b.missionRagdolls <= 0) b.missing |= MissMissionList;

    if (const uint8_t* palette = unique(text, PaletteCode))
    {
        b.paletteIndex = rva(palette);
        b.frameGlobal = rva(rip(palette + 13, palette + 17));
        b.paletteGlobal = rva(rip(palette + 37, palette + 41));
        // The bone refresh is the prologue that calls the allocator near its start.
        const uint8_t* refresh = unique(text, RefreshCode, [palette](const uint8_t* p) {
            for (const uint8_t* c = p; c < p + 0x80; c++)
                if (*c == 0xe8 && rip(c + 1, c + 5) == palette) return true;
            return false; });
        b.refresh = rva(refresh);
        if (!refresh) b.missing |= MissRefresh;
    }
    else b.missing |= MissPalette | MissRefresh;

    b.pose = rva(unique(text, PoseCode));
    if (!b.pose) b.missing |= MissPose;

    // The PhysX body vtable: addTorque at +0x178, addForce at +0x190, getMass at +0x198.
    const uintptr_t lo = reinterpret_cast<uintptr_t>(text.begin), hi = lo + text.size;
    // hi - 32, not va + 32: any qword is read here, and one near 2^64 wraps.
    const auto code_at = [lo, hi](uint64_t va) { return va >= lo && va < hi - 32 ? reinterpret_cast<const uint8_t*>(va) : nullptr; };
    int tables = 0;
    for (const uint8_t* t = rdata.begin; t + 0x1a0 <= rdata.begin + rdata.size; t += 8)
    {
        uint64_t m, f, q;
        std::memcpy(&m, t + 0x198, 8);
        const uint8_t* mass = code_at(m);
        if (!mass || !match(mass, MassCode)) continue;
        std::memcpy(&q, t + 0x178, 8);
        std::memcpy(&f, t + 0x190, 8);
        const uint8_t* torque = code_at(q);
        const uint8_t* force = code_at(f);
        if (!torque || !force || !match(torque, TorqueCode)) continue;
        if (++tables > 1) break;
        b.mass = rva(mass); b.torque = rva(torque); b.force = rva(force);
    }
    if (tables != 1) { b.mass = b.torque = b.force = 0; b.missing |= MissBodyVtable; }

    if (const uint8_t* timer = unique(text, TimerCode))
    {
        b.timerDuration = i32(timer + 4);
        b.timerClock = i32(timer + 11);
        b.clockTable = rva(rip(timer + 18, timer + 22));
        b.timerStart = i32(timer + 29);
        // cmp byte ptr [rcx+filed],0 a few instructions on.
        for (const uint8_t* p = timer + 33; p < timer + 0x80; p++)
            if (p[0] == 0x80 && p[1] == 0xb9 && p[6] == 0x00) { b.filed = i32(p + 2); break; }
    }
    if (!b.clockTable || !b.filed) b.missing |= MissCorpseTimer;
    return b;
}

} // namespace detail

// Resolved once per process from the loaded engine.
inline const EngineBuild& engine_build(const uint8_t* module)
{
    static const EngineBuild build = detail::resolve(module);
    return build;
}

} // namespace bvr_physics
