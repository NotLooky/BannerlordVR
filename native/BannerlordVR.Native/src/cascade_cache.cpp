/* TEST 1480: see cascade_cache.h for what this is and why it is exact. */
#include "cascade_cache.h"

#include <windows.h>

#include "bvr_config.h"
#include "bvr_log.h"
#include "frame_map.h"
#include "stereo_dup.h"

#include <math.h>
#include <string.h>

namespace bvr {
namespace {

constexpr int      kCascades = 4;        /* shadow_cascade_count */
constexpr uint32_t kPerFrame = 1760;     /* per_framef */
constexpr uint32_t kArrOff = 368;        /* g_dynamic_sun_view_proj_arr[4] */
constexpr uint32_t kVpOff = 240;         /* g_view_proj: the light's, in a cascade pass */
constexpr int      kRelativeCooldown = 600;
constexpr int      kKnownTex = 4;

struct Cfg
{
    bool  on = false;
    int   from = 2;
    int   every = 2;
    float abSeconds = 0.0f;
};
Cfg  g_cfg;
bool g_cfgRead = false;

DWORD    g_thread = 0;          /* the Present thread; calls from any other are ignored */
uint64_t g_frameNo = 0;

/* What each slice was last drawn with, and whether that still holds. */
float g_M[kCascades][16];
bool  g_valid[kCascades] = {};

/* This frame. */
float    g_F[kCascades][16];    /* the engine's own matrices, from the first upload */
bool     g_confirmed = false;   /* a per_framef upload of the player's scene was seen */
uint32_t g_planned = 0;         /* reuse decided at the last boundary */
uint32_t g_active = 0;          /* reuse in force (planned, then confirmed) */
uint32_t g_fresh = 0;           /* slices a cascade pass cleared this frame */
uint32_t g_dirty = 0;           /* slices something else wrote */
uint32_t g_firstDraw = 0;
int      g_light = -1;          /* the cascade whose pass the last upload set up */
float    g_lastCam[3];
bool     g_lastCamValid = false;
int      g_cooldown = 0;

/* Textures a cascade pass has cleared: the only ones ever left undrawn. Raw
   pointers used as identity only - a stale one can only make a draw go through. */
ID3D11Texture2D* g_known[kKnownTex] = {};
int              g_knownNext = 0;

ID3D11DeviceContext* g_omCtx = nullptr;
int                  g_boundSlice = -1;
ID3D11Texture2D*     g_boundTex = nullptr;

bool      g_abOn = true;
ULONGLONG g_abSince = 0;
ULONGLONG g_logSince = 0;

/* Window counters. */
uint64_t s_frames = 0, s_confirmed = 0, s_reused = 0, s_skipDraw = 0, s_skipClear = 0;
uint64_t s_drawn[kCascades] = {};
uint64_t s_checked = 0, s_unmatched = 0, s_jumps = 0, s_relative = 0, s_midFrame = 0;
uint64_t s_dirty = 0, s_newTex = 0;

bool on_render_thread()
{
    return g_thread != 0 && GetCurrentThreadId() == g_thread;
}

void read_cfg()
{
    g_cfgRead = true;
    g_cfg.on = config_bool("cascade_cache", true);
    g_cfg.from = static_cast<int>(config_float("cascade_cache_from", 2.0f));
    g_cfg.every = static_cast<int>(config_float("cascade_cache_every", 2.0f));
    g_cfg.abSeconds = config_float("cascade_cache_ab_seconds", 0.0f);
    if (g_cfg.from < 1) g_cfg.from = 1;          /* cascade 0 is the player's own shadow */
    if (g_cfg.from > kCascades - 1) g_cfg.from = kCascades - 1;
    if (g_cfg.every < 1) g_cfg.every = 1;
    if (g_cfg.every > 8) g_cfg.every = 8;
    BVR_INFO("Cascade cache (TEST 1480): %s - cascades %d-%d redrawn every %d frame(s), the "
             "frames between reuse the last drawing%s.",
             g_cfg.on ? "ON" : "off (cascade_cache = 0)", g_cfg.from, kCascades - 1, g_cfg.every,
             g_cfg.abSeconds > 0.0f ? " - A/B: on and off by turns (cascade_cache_ab_seconds)" : "");
}

/* A single-slice view of a square 4-slice single-mip depth array: the slice. */
int slice_of(ID3D11DepthStencilView* dsv, ID3D11Texture2D** texOut)
{
    *texOut = nullptr;
    D3D11_DEPTH_STENCIL_VIEW_DESC vd = {};
    dsv->GetDesc(&vd);
    if (vd.ViewDimension != D3D11_DSV_DIMENSION_TEXTURE2DARRAY ||
        vd.Texture2DArray.ArraySize != 1 || vd.Texture2DArray.MipSlice != 0 ||
        vd.Texture2DArray.FirstArraySlice >= static_cast<UINT>(kCascades))
        return -1;

    ID3D11Resource* r = nullptr;
    dsv->GetResource(&r);
    if (r == nullptr)
        return -1;
    ID3D11Texture2D* t = nullptr;
    r->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&t));
    r->Release();
    if (t == nullptr)
        return -1;
    D3D11_TEXTURE2D_DESC td = {};
    t->GetDesc(&td);
    t->Release();       /* the view holds it; the pointer is identity only */
    if (td.ArraySize != static_cast<UINT>(kCascades) || td.Width != td.Height ||
        td.MipLevels != 1 || td.SampleDesc.Count != 1)
        return -1;
    *texOut = t;
    return static_cast<int>(vd.Texture2DArray.FirstArraySlice);
}

bool known(ID3D11Texture2D* t)
{
    for (ID3D11Texture2D* k : g_known)
        if (k == t)
            return true;
    return false;
}

void remember(ID3D11Texture2D* t)
{
    if (known(t))
        return;
    g_known[g_knownNext] = t;
    g_knownNext = (g_knownNext + 1) % kKnownTex;
}

/* A cascade pass's texture that is not known yet: draw it fresh this frame,
   and stop writing the old matrix for that slice from here on (lighting comes
   after the cascade passes, so it reads the fresh one). */
void unknown_texture(int s, ID3D11Texture2D* t)
{
    ++s_newTex;
    g_active &= ~(1u << s);
    remember(t);
}

void invalidate_all()
{
    for (bool& v : g_valid)
        v = false;
}

/* g_view_proj times the texture bias equals arr[j]: the upload sets up cascade j's pass. */
int light_cascade(const uint8_t* data)
{
    float vp[16];
    memcpy(vp, data + kVpOff, sizeof(vp));
    if (vp[3] != 0.0f || vp[7] != 0.0f || vp[11] != 0.0f || vp[15] != 1.0f)
        return -1;      /* perspective: not a light pass */
    float b[16];
    for (int r = 0; r < 4; ++r)
    {
        b[r * 4 + 0] = 0.5f * vp[r * 4 + 0] + 0.5f * vp[r * 4 + 3];
        b[r * 4 + 1] = -0.5f * vp[r * 4 + 1] + 0.5f * vp[r * 4 + 3];
        b[r * 4 + 2] = vp[r * 4 + 2];
        b[r * 4 + 3] = vp[r * 4 + 3];
    }
    for (int j = 0; j < kCascades; ++j)
    {
        bool same = true;
        for (int k = 0; k < 16 && same; ++k)
            same = fabsf(b[k] - g_F[j][k]) <= 1e-5f * (1.0f + fabsf(g_F[j][k]));
        if (same)
            return j;
    }
    return -1;
}

void relative_seen()
{
    ++s_relative;
    g_cooldown = kRelativeCooldown;
    g_active = 0;
    g_light = -1;
    invalidate_all();
}

void log_window(ULONGLONG now)
{
    if (s_confirmed > 0)
    {
        const double f = static_cast<double>(s_frames > 0 ? s_frames : 1);
        BVR_INFO("Cascade cache (TEST 1480): %s | a frame: %.1f draws + %.2f clears left out, %.2f "
                 "slice(s) reused | drawn into slices %.0f/%.0f/%.0f/%.0f | cascade passes checked %llu, "
                 "%llu first draw(s) not tied to a cascade pass | reuse stopped by: %llu camera jump(s), "
                 "%llu camera-relative upload(s), %llu mid-frame change(s), %llu foreign write(s), %llu new "
                 "texture(s) | %llu of %llu frames the player's scene.",
                 !g_cfg.on ? "off" : (g_abOn ? "ON" : "OFF (A/B)"),
                 s_skipDraw / f, s_skipClear / f, s_reused / f,
                 s_drawn[0] / f, s_drawn[1] / f, s_drawn[2] / f, s_drawn[3] / f,
                 static_cast<unsigned long long>(s_checked), static_cast<unsigned long long>(s_unmatched),
                 static_cast<unsigned long long>(s_jumps), static_cast<unsigned long long>(s_relative),
                 static_cast<unsigned long long>(s_midFrame), static_cast<unsigned long long>(s_dirty),
                 static_cast<unsigned long long>(s_newTex), static_cast<unsigned long long>(s_confirmed),
                 static_cast<unsigned long long>(s_frames));
    }
    s_frames = s_confirmed = s_reused = s_skipDraw = s_skipClear = 0;
    for (uint64_t& d : s_drawn)
        d = 0;
    s_checked = s_unmatched = s_jumps = s_relative = s_midFrame = s_dirty = s_newTex = 0;
    g_logSince = now;
}

} // namespace

void cascade_cache_note_om(ID3D11DeviceContext* c, UINT numRtv,
                           ID3D11RenderTargetView* const* rtvs, ID3D11DepthStencilView* dsv)
{
    if (!g_cfg.on || !on_render_thread())
        return;
    g_omCtx = c;
    g_boundSlice = -1;
    g_boundTex = nullptr;
    if (dsv == nullptr)
        return;
    for (UINT i = 0; rtvs != nullptr && i < numRtv && i < D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT; ++i)
        if (rtvs[i] != nullptr)
            return;     /* cascade passes are depth only */
    g_boundSlice = slice_of(dsv, &g_boundTex);
}

bool cascade_cache_skip_draw(ID3D11DeviceContext* c)
{
    if (g_boundSlice < 0 || c != g_omCtx || !on_render_thread())
        return false;
    const int s = g_boundSlice;
    const uint32_t bit = 1u << s;
    if (g_light == s && (g_active & bit) != 0)
    {
        if (known(g_boundTex))
        {
            ++s_skipDraw;
            return true;
        }
        unknown_texture(s, g_boundTex);
    }
    ++s_drawn[s];
    if (g_light != s && known(g_boundTex))
    {
        if ((g_dirty & bit) == 0)
            ++s_dirty;
        g_dirty |= bit;     /* not the cascade pass: that drawing no longer matches g_M */
    }
    if ((g_firstDraw & bit) == 0)
    {
        g_firstDraw |= bit;
        if (g_light == s)
            ++s_checked;
        else
            ++s_unmatched;
    }
    return false;
}

bool cascade_cache_skip_clear(ID3D11DeviceContext* c, ID3D11DepthStencilView* dsv)
{
    (void)c;
    if (!g_cfg.on || dsv == nullptr || !on_render_thread())
        return false;
    ID3D11Texture2D* t = nullptr;
    const int s = slice_of(dsv, &t);
    if (s < 0)
        return false;
    const uint32_t bit = 1u << s;
    if (g_light == s)
    {
        if ((g_active & bit) != 0)
        {
            if (known(t))
            {
                ++s_skipClear;
                return true;
            }
            unknown_texture(s, t);
        }
        g_fresh |= bit;
        remember(t);
    }
    else if (known(t))
    {
        if ((g_dirty & bit) == 0)
            ++s_dirty;
        g_dirty |= bit;
    }
    return false;
}

void cascade_cache_on_upload(uint8_t* data, uint32_t bytes)
{
    if (bytes != kPerFrame || data == nullptr || !g_cfg.on || !on_render_thread())
        return;

    float fresh[kCascades][16];
    memcpy(fresh, data + kArrOff, sizeof(fresh));

    if (!g_confirmed)
    {
        float unitsPerMetre = 1.0f;
        const int scene = stereo_cb_scene(data, &unitsPerMetre);
        if (scene == 0)
        {
            g_light = -1;
            return;
        }
        if (scene == 2)
        {
            relative_seen();
            return;
        }
        g_confirmed = true;
        ++s_confirmed;
        memcpy(g_F, fresh, sizeof(g_F));
        float cam[3];
        memcpy(cam, data, sizeof(cam));
        if (g_lastCamValid)
        {
            const float dx = cam[0] - g_lastCam[0], dy = cam[1] - g_lastCam[1], dz = cam[2] - g_lastCam[2];
            if (sqrtf(dx * dx + dy * dy + dz * dz) > unitsPerMetre)
            {
                ++s_jumps;          /* teleport, cut, new scene: nothing old is trusted */
                invalidate_all();
                g_planned = 0;
            }
        }
        memcpy(g_lastCam, cam, sizeof(cam));
        g_lastCamValid = true;
        g_active = g_planned;
    }
    else if (memcmp(fresh, g_F, sizeof(fresh)) != 0)
    {
        const int scene = stereo_cb_scene(data, nullptr);
        if (scene == 0)
        {
            g_light = -1;       /* another scene: never its cascade passes */
            return;
        }
        if (scene == 2)
        {
            relative_seen();
            return;
        }
        ++s_midFrame;           /* the player's scene, other cascade matrices: trust nothing */
        g_active = 0;
        g_light = -1;
        invalidate_all();
        return;
    }

    g_light = light_cascade(data);
    for (int s = 0; s < kCascades; ++s)
        if ((g_active & (1u << s)) != 0)
            memcpy(data + kArrOff + 64u * s, g_M[s], sizeof(g_M[s]));
}

void cascade_cache_frame_boundary()
{
    if (!g_cfgRead)
        read_cfg();
    if (!g_cfg.on)
        return;
    g_thread = GetCurrentThreadId();
    const ULONGLONG now = GetTickCount64();

    /* What the finished frame leaves in each slice. */
    for (int s = 0; s < kCascades; ++s)
    {
        const uint32_t bit = 1u << s;
        if ((g_dirty & bit) != 0)
            g_valid[s] = false;
        else if ((g_fresh & bit) != 0)
        {
            memcpy(g_M[s], g_F[s], sizeof(g_M[s]));
            g_valid[s] = true;
        }
        else if ((g_active & bit) == 0)
            g_valid[s] = false;     /* not drawn and not reused: unknown */
    }
    ++s_frames;
    for (int s = 0; s < kCascades; ++s)
        if ((g_active & (1u << s)) != 0)
            ++s_reused;

    if (g_cfg.abSeconds > 0.0f)
    {
        if (g_abSince == 0)
            g_abSince = now;
        else if (now - g_abSince >= static_cast<ULONGLONG>(g_cfg.abSeconds * 1000.0f))
        {
            g_abOn = !g_abOn;
            g_abSince = now;
            BVR_INFO("Cascade cache A/B (TEST 1480): reuse %s for the next %.0f s.",
                     g_abOn ? "ON" : "OFF", g_cfg.abSeconds);
        }
    }

    ++g_frameNo;
    g_planned = 0;
    if (g_cooldown > 0)
        --g_cooldown;
    else if (g_abOn && !frame_map_capturing())
    {
        for (int s = g_cfg.from; s < kCascades; ++s)
            if (g_valid[s] && (g_frameNo + static_cast<uint64_t>(s)) % static_cast<uint64_t>(g_cfg.every) != 0)
                g_planned |= 1u << s;
    }

    g_active = 0;
    g_confirmed = false;
    g_fresh = g_dirty = g_firstDraw = 0;
    g_light = -1;
    g_boundSlice = -1;
    g_boundTex = nullptr;

    if (g_logSince == 0)
        g_logSince = now;
    else if (now - g_logSince >= 5000)
        log_window(now);
}

/* TEST 1502: for the crash lines - plain reads, any thread. */
const char* cascade_cache_state() { return !g_cfg.on ? "off" : (g_abOn ? "on" : "off (A/B)"); }

} // namespace bvr
