// From an x64 VS developer prompt at the repo root (build/tests must exist):
// cl /std:c++17 /EHsc /MD /D BVR_PHYSICS_BUILD /D WIN32_LEAN_AND_MEAN /D NOMINMAX
//   /I native/BannerlordVR.Physics.Native/src /I native/BannerlordVR.Physics.Native/include
//   /Fo:build/tests/ /Fe:build/tests/physics_engine_build_test.exe tests/physics_engine_build_test.cpp
//   native/BannerlordVR.Physics.Native/src/living_ragdoll.cpp native/BannerlordVR.Physics.Native/src/skeleton_bones.cpp
// Then pass the installed TaleWorlds.Native.dll path to the executable.
#include "engine_build.h"
#include "bvr_physics_api.h"
#include <cstdio>
#include <cstring>

static int failures = 0;
static void check(bool ok, const char* name)
{
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", name);
    if (!ok) ++failures;
}

int wmain(int argc, wchar_t** argv)
{
    using namespace bvr_physics;
    std::setvbuf(stdout, nullptr, _IONBF, 0); // a crash still shows the last check
    alignas(8) uint8_t image[512]{};
    check(detail::resolve(image).missing == 0xff, "a non-PE image resolves nothing");

    if (argc != 2) { std::fprintf(stderr, "Pass the installed TaleWorlds.Native.dll path.\n"); return 1; }
    // Map only: no engine initialization or engine function is executed in this process.
    HMODULE module = LoadLibraryExW(argv[1], nullptr, DONT_RESOLVE_DLL_REFERENCES);
    if (!module) { std::fprintf(stderr, "Engine mapping failed: %lu\n", GetLastError()); return 1; }
    auto base = reinterpret_cast<uint8_t*>(module);
    const EngineBuild& b = engine_build(base);
    std::printf("release %llx force %llx mass %llx torque %llx refresh %llx palette %llx paletteGlobal %llx frameGlobal %llx pose %llx\n"
        "clockTable %llx timer start %x clock %x duration %x filed %x mission ragdolls %x missing %x\n",
        (unsigned long long)b.release, (unsigned long long)b.force, (unsigned long long)b.mass, (unsigned long long)b.torque,
        (unsigned long long)b.refresh, (unsigned long long)b.paletteIndex, (unsigned long long)b.paletteGlobal,
        (unsigned long long)b.frameGlobal, (unsigned long long)b.pose, (unsigned long long)b.clockTable,
        b.timerStart, b.timerClock, b.timerDuration, b.filed, b.missionRagdolls, b.missing);
    check(b.missing == 0, "every engine item is found exactly once in the installed engine");
    check(b.force == b.mass - 0x120 && b.torque == b.mass - 0x350, "PhysX body methods keep their layout");
    check(b.timerStart == 0xbd8 && b.timerClock == 0xbe0 && b.timerDuration == 0xbe8 && b.filed == 0xc50,
        "the corpse timer fields read from the engine's code");
    uint32_t missing = 1; uint64_t clock = 0; int32_t start = 0, clk = 0, duration = 0, filed = 0;
    check(bvr_engine_layout(&missing, &clock, &start, &clk, &duration, &filed) == BVR_OK && missing == 0 &&
        clock == b.clockTable && filed == b.filed, "the layout export reports the scan");
    check(bvr_ragdoll_prepare() == BVR_OK, "production ragdoll preparation accepts the mapped engine code");

    DWORD protection = 0;
    auto release = base + b.release;
    if (!VirtualProtect(release, 1, PAGE_EXECUTE_READWRITE, &protection)) return 1;
    const uint8_t first = *release;
    *release ^= 1;
    check(bvr_ragdoll_prepare() == BVR_GRAPHICS_MISMATCH, "a changed release signature is still refused");
    *release = first;
    VirtualProtect(release, 1, protection, &protection);
    check(bvr_ragdoll_prepare() == BVR_OK, "restored code is accepted again");

    alignas(16) uint8_t skeleton[0x180]{}, record[0x100]{};
    auto records = record;
    std::memcpy(skeleton + 0x18, &records, sizeof records);
    skeleton[0x20] = 1;
    check(bvr_limb_sever(reinterpret_cast<uintptr_t>(skeleton), 0, 1) == BVR_OK,
        "production limb hooks install on the mapped engine code");
    const uint8_t jump[] = { 0x48, 0xb8 };
    check(std::memcmp(base + b.refresh, jump, sizeof jump) == 0 &&
        std::memcmp(base + b.pose, jump, sizeof jump) == 0,
        "both refresh and animated-pose entries were hooked");
    bvr_limb_forget(reinterpret_cast<uintptr_t>(skeleton));
    FreeLibrary(module);
    std::printf("%s: %d failure(s)\n", failures ? "FAIL" : "PASS", failures);
    return failures ? 1 : 0;
}
