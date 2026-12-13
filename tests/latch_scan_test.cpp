// From an x64 VS developer prompt at the repo root (build/tests must exist):
// cl /std:c++17 /EHsc /MD /D WIN32_LEAN_AND_MEAN /D NOMINMAX /I native/BannerlordVR.Native/src
//   /Fo:build/tests/ /Fe:build/tests/latch_scan_test.exe tests/latch_scan_test.cpp
// Then: latch_scan_test.exe <TaleWorlds.Native.dll> [builder sceneRet vtbl, hex, expected row]
#include "latch_scan.h"
#include <cstdio>
#include <cwchar>

static int failures = 0;
static void check(bool ok, const char* name)
{
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", name);
    if (!ok) ++failures;
}

int wmain(int argc, wchar_t** argv)
{
    alignas(8) static uint8_t junk[4096]{};
    check(bvr::latch_scan(junk).why != nullptr, "a non-PE image refuses");

    if (argc != 2 && argc != 5) { std::fprintf(stderr, "Pass the installed TaleWorlds.Native.dll path.\n"); return 1; }
    // Map only: nothing in the engine runs in this process.
    HMODULE module = LoadLibraryExW(argv[1], nullptr, DONT_RESOLVE_DLL_REFERENCES);
    if (!module) { std::fprintf(stderr, "Engine mapping failed: %lu\n", GetLastError()); return 1; }
    const bvr::LatchScan s = bvr::latch_scan(reinterpret_cast<const uint8_t*>(module));
    std::printf("builder 0x%llX sceneRet 0x%llX vtbl 0x%llX (%s)\n", (unsigned long long)s.builder,
                (unsigned long long)s.sceneRet, (unsigned long long)s.sceneVtbl, s.why ? s.why : "ok");
    check(s.why == nullptr, "the installed engine scans");
    if (argc == 5)
        check(s.builder == wcstoull(argv[2], nullptr, 16) && s.sceneRet == wcstoull(argv[3], nullptr, 16) &&
              s.sceneVtbl == wcstoull(argv[4], nullptr, 16), "the scan equals the hand-derived row");
    return failures ? 1 : 0;
}
