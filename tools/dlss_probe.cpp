// TEST 794 (2026-10-19). Build (x64 VS prompt, from the repo root):
//   cl /EHsc /O2 /Inative/thirdparty/nvapi tools/dlss_probe.cpp /link native/thirdparty/nvapi/amd64/nvapi64.lib
// dlss_probe --once     the driver profiles' DLSS settings, then exit
// dlss_probe --set N    writes Override DLSS-SR presets = N (11 = K, 0 = off) to the game's profile
// dlss_probe            then polls the running game's live NGX override state every second
// Prints the driver's DLSS settings for Bannerlord.exe (and the global profile),
// and, if the game is running, the live NGX override state (the preset in use).
#include <windows.h>
#include <tlhelp32.h>
#include <stdio.h>
#include "nvapi.h"

static void dump(NvDRSSessionHandle s, NvDRSProfileHandle p, const char* label)
{
    static NVDRS_SETTING st[512];
    memset(st, 0, sizeof st);
    NvU32 n = 512;
    for (NvU32 i = 0; i < n; ++i) st[i].version = NVDRS_SETTING_VER;
    if (NvAPI_DRS_EnumSettings(s, p, 0, &n, st) != NVAPI_OK) { printf("%s: enum failed\n", label); return; }
    printf("== %s (%u settings)\n", label, n);
    for (NvU32 i = 0; i < n; ++i)
    {
        NvAPI_UnicodeString name = {};
        NvAPI_DRS_GetSettingNameFromId(st[i].settingId, &name);
        char nm[256] = {};
        WideCharToMultiByte(CP_UTF8, 0, (wchar_t*)name, -1, nm, sizeof nm, 0, 0);
        bool ngx = strstr(label, "->") || (st[i].settingId & 0xFFFF0000u) == 0x10E40000u || strstr(nm, "DLSS") || strstr(nm, "DLAA") || strstr(nm, "NGX");
        if (!ngx) continue;
        if (st[i].settingType == NVDRS_DWORD_TYPE)
            printf("  0x%08X %-40s = 0x%08X (%u)%s\n", st[i].settingId, nm, st[i].u32CurrentValue,
                   st[i].u32CurrentValue, st[i].isCurrentPredefined ? " predefined" : "");
        else
            printf("  0x%08X %-40s (type %d)\n", st[i].settingId, nm, st[i].settingType);
    }
}

int main(int argc, char** argv)
{
    if (NvAPI_Initialize() != NVAPI_OK) { printf("NvAPI init failed\n"); return 1; }
    NvDRSSessionHandle s;
    NvAPI_DRS_CreateSession(&s);
    NvAPI_DRS_LoadSettings(s);
    NvDRSProfileHandle base;
    if (NvAPI_DRS_GetBaseProfile(s, &base) == NVAPI_OK) dump(s, base, "Base profile");
    NvDRSProfileHandle glob;
    if (NvAPI_DRS_GetCurrentGlobalProfile(s, &glob) == NVAPI_OK) dump(s, glob, "Global profile");
    const wchar_t* exes[] = { L"Bannerlord.exe", L"Bannerlord.Native.exe", L"TaleWorlds.MountAndBlade.Launcher.exe" };
    for (auto e : exes)
    {
        NvDRSProfileHandle p; NVDRS_APPLICATION app = {}; app.version = NVDRS_APPLICATION_VER;
        NvAPI_Status r = NvAPI_DRS_FindApplicationByName(s, (NvU16*)e, &p, &app);
        char ex[128]; WideCharToMultiByte(CP_UTF8, 0, e, -1, ex, sizeof ex, 0, 0);
        if (r != NVAPI_OK) { printf("== %s: no profile (%d)\n", ex, r); continue; }
        NVDRS_PROFILE info = {}; info.version = NVDRS_PROFILE_VER;
        NvAPI_DRS_GetProfileInfo(s, p, &info);
        char pn[256]; WideCharToMultiByte(CP_UTF8, 0, (wchar_t*)info.profileName, -1, pn, sizeof pn, 0, 0);
        char label[400]; sprintf_s(label, "%s -> profile \"%s\"", ex, pn);
        dump(s, p, label);
    }
    if (argc > 2 && !strcmp(argv[1], "--set"))
    {
        NvDRSProfileHandle p; NVDRS_APPLICATION app = {}; app.version = NVDRS_APPLICATION_VER;
        NvAPI_Status f = NvAPI_DRS_FindApplicationByName(s, (NvU16*)L"TaleWorlds.MountAndBlade.Launcher.exe", &p, &app);
        NVDRS_SETTING v = {}; v.version = NVDRS_SETTING_VER;
        v.settingId = 0x10E41DF3; v.settingType = NVDRS_DWORD_TYPE; v.u32CurrentValue = (NvU32)atoi(argv[2]);
        NvAPI_Status a = f == NVAPI_OK ? NvAPI_DRS_SetSetting(s, p, &v) : f;
        NvAPI_Status b = a == NVAPI_OK ? NvAPI_DRS_SaveSettings(s) : a;
        printf("SET Override DLSS-SR presets = %u: find %d, set %d, save %d\n", v.u32CurrentValue, f, a, b);
        return 0;
    }
    if (argc > 1) return 0;   /* --once: settings only, no live loop */

    char last[512] = {};
    for (;;) {
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    PROCESSENTRY32W pe = { sizeof pe };
    for (BOOL ok = Process32FirstW(snap, &pe); ok; ok = Process32NextW(snap, &pe))
    {
        if (_wcsicmp(pe.szExeFile, L"Bannerlord.exe") && _wcsicmp(pe.szExeFile, L"Bannerlord.Native.exe") && _wcsicmp(pe.szExeFile, L"TaleWorlds.MountAndBlade.Launcher.exe")) continue;
        NV_NGX_DLSS_OVERRIDE_GET_STATE_PARAMS q = {};
        q.version = NV_NGX_DLSS_OVERRIDE_GET_STATE_PARAMS_VER;
        q.processIdentifier = pe.th32ProcessID;
        NvAPI_Status r = NvAPI_NGX_GetNGXOverrideState(&q);
        if (r != NVAPI_OK) { q.version = NV_NGX_DLSS_OVERRIDE_GET_STATE_PARAMS_VER1; r = NvAPI_NGX_GetNGXOverrideState(&q); }
        char line[512];
        sprintf_s(line, "LIVE pid %u: status %d, SR feedback 0x%llX, preset %u (%c), perfMode %u, ratio %.3f",
               pe.th32ProcessID, r, q.feedbackMaskSR, q.renderPreset,
               q.renderPreset >= 1 && q.renderPreset <= 26 ? 'A' + q.renderPreset - 1 : '?',
               q.performanceMode, q.scalingRatio);
        if (strcmp(line, last)) { SYSTEMTIME t; GetLocalTime(&t); printf("%02d:%02d:%02d %s\n", t.wHour, t.wMinute, t.wSecond, line); fflush(stdout); strcpy_s(last, line); }
    }
    CloseHandle(snap);
    Sleep(1000);
    }
    NvAPI_DRS_DestroySession(s);
    return 0;
}
