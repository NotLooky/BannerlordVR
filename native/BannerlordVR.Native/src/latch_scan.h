#pragma once
/* Finds the late latch's hook points in a mapped TaleWorlds.Native.dll by itself, so a
   small game patch that only moves code does not need a new kBuilds row.

   It repeats exactly what was done by hand for 1.5.5, 1.5.6 (twice) and 1.5.7:
     1. the builder = the one match of kLatchSig in the code;
     2. rglScene_view's vtable from its RTTI (type name -> complete object locator ->
        the vtable slot pointing at it), then virtual function 28 (render);
     3. vf28 calls a scene setup function T, and T calls the builder at T+0x5D0-5,
        so the scene call returns at T+0x5D0 (true on every build since the stable one).
   Anything not found exactly once refuses: a wrong return address would latch the wrong
   view, so this never guesses. A real rewrite of the engine still needs a person. */
#include <windows.h>
#include <stdint.h>
#include <string.h>

namespace bvr {

/* The builder's first 19 bytes: mov r11,rsp / push rbp / push rbx /
   lea rbp,[r11-298h] / sub rsp,388h. */
inline constexpr uint8_t kLatchSig[] = { 0x4C, 0x8B, 0xDC, 0x55, 0x53, 0x49, 0x8D, 0xAB, 0x68, 0xFD,
                                         0xFF, 0xFF, 0x48, 0x81, 0xEC, 0x88, 0x03, 0x00, 0x00 };
inline constexpr uintptr_t kLatchSceneCallAt = 0x5D0;

struct LatchScan { uintptr_t builder, sceneRet, sceneVtbl; const char* why; };

inline LatchScan latch_scan(const uint8_t* base)
{
    LatchScan r = {};
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) { r.why = "not a PE image"; return r; }
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) { r.why = "not a PE image"; return r; }

    const IMAGE_SECTION_HEADER* secs = IMAGE_FIRST_SECTION(nt);
    const unsigned nsec = nt->FileHeader.NumberOfSections;
    auto isCode = [&](uintptr_t rva, size_t len) {
        for (unsigned i = 0; i < nsec; ++i)
            if ((secs[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) && rva >= secs[i].VirtualAddress &&
                rva + len <= secs[i].VirtualAddress + secs[i].Misc.VirtualSize)
                return true;
        return false;
    };
    auto rel32 = [&](uintptr_t rva) { int32_t v; memcpy(&v, base + rva + 1, 4); return v; };
    /* rva of an E8 call's target, or 0 when rva is not an E8 into code. */
    auto callTarget = [&](uintptr_t rva) -> uintptr_t {
        if (!isCode(rva, 5) || base[rva] != 0xE8) return 0;
        const uintptr_t t = rva + 5 + static_cast<intptr_t>(rel32(rva));
        return isCode(t, 1) ? t : 0;
    };

    /* 1. builder */
    int hits = 0;
    for (unsigned i = 0; i < nsec; ++i)
    {
        if (!(secs[i].Characteristics & IMAGE_SCN_MEM_EXECUTE)) continue;
        const uintptr_t lo = secs[i].VirtualAddress, n = secs[i].Misc.VirtualSize;
        for (uintptr_t at = 0; at + sizeof(kLatchSig) <= n; ++at)
            if (base[lo + at] == kLatchSig[0] && memcmp(base + lo + at, kLatchSig, sizeof(kLatchSig)) == 0)
            { r.builder = lo + at; ++hits; }
    }
    if (hits != 1) { r = {}; r.why = "builder signature not found exactly once"; return r; }

    /* 2. rglScene_view vtable -> vf28. RTTI type descriptor = name - 0x10; its x64
       complete object locator is { 1, offset 0, cd, type rva, hierarchy rva, self rva }. */
    static const char kName[] = ".?AVrglScene_view@@";
    uintptr_t td = 0, col = 0, vtbl = 0;
    int nTd = 0, nCol = 0;
    for (unsigned i = 0; i < nsec; ++i)
    {
        if (secs[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) continue;
        const uintptr_t lo = secs[i].VirtualAddress, n = secs[i].Misc.VirtualSize;
        for (uintptr_t at = 0x10; at + sizeof(kName) <= n; ++at)
            if (base[lo + at] == '.' && memcmp(base + lo + at, kName, sizeof(kName)) == 0)
            { td = lo + at - 0x10; ++nTd; }
    }
    if (nTd != 1) { r = {}; r.why = "rglScene_view RTTI name not found exactly once"; return r; }
    for (unsigned i = 0; i < nsec; ++i)
    {
        if (secs[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) continue;
        const uintptr_t lo = secs[i].VirtualAddress, n = secs[i].Misc.VirtualSize;
        for (uintptr_t at = 0; at + 24 <= n; at += 4)
        {
            const uint32_t* c = reinterpret_cast<const uint32_t*>(base + lo + at);
            if (c[0] == 1 && c[1] == 0 && c[3] == td && c[5] == lo + at) { col = lo + at; ++nCol; }
        }
    }
    if (nCol != 1) { r = {}; r.why = "rglScene_view object locator not found exactly once"; return r; }
    /* Pointers in the image are absolute: relative to where it was loaded, or to its
       preferred base if it was mapped without relocation. Try both. */
    const uintptr_t bases[2] = { reinterpret_cast<uintptr_t>(base),
                                 static_cast<uintptr_t>(nt->OptionalHeader.ImageBase) };
    uintptr_t ptrBase = 0;
    int nVt = 0;
    for (uintptr_t pb : bases)
    {
        for (unsigned i = 0; i < nsec && nVt == 0; ++i)
        {
            if (secs[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) continue;
            const uintptr_t lo = secs[i].VirtualAddress, n = secs[i].Misc.VirtualSize;
            for (uintptr_t at = 0; at + 8 * 30 <= n; at += 8)
            {
                uint64_t q; memcpy(&q, base + lo + at, 8);
                if (q == pb + col) { vtbl = lo + at + 8; ++nVt; ptrBase = pb; }
            }
        }
        if (nVt) break;
    }
    if (nVt != 1) { r = {}; r.why = "rglScene_view vtable not found exactly once"; return r; }
    uint64_t slot; memcpy(&slot, base + vtbl + 28 * 8, 8);
    const uintptr_t vf28 = static_cast<uintptr_t>(slot - ptrBase);
    if (!isCode(vf28, 1)) { r = {}; r.why = "rglScene_view vf28 is not code"; return r; }

    /* 3. a callee T of vf28 with the builder call returning at T+0x5D0 */
    int nRet = 0;
    for (uintptr_t at = vf28; at < vf28 + 0x2000 && isCode(at, 5); ++at)
    {
        const uintptr_t t = callTarget(at);
        if (t == 0 || t + kLatchSceneCallAt == r.sceneRet) continue;
        if (callTarget(t + kLatchSceneCallAt - 5) == r.builder) { r.sceneRet = t + kLatchSceneCallAt; ++nRet; }
    }
    if (nRet != 1) { r = {}; r.why = "scene call to the builder not found exactly once under vf28"; return r; }
    r.sceneVtbl = vtbl;
    return r;
}

} // namespace bvr
