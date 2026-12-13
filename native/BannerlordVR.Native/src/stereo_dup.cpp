#include "stereo_dup.h"
#include "water_spec_aa.h"

#include <windows.h>
#include <shlobj.h>
#include <d3d11shader.h>
#include <d3dcompiler.h>

#include "bvr_config.h"
#include "bvr_log.h"
#include "cascade_cache.h"
#include "d3d_hooks.h"
#include "frame_map.h"
#include "ngx_hook.h"
#include "stereo_perf.h"
#include "perf_options.h"
#include "quad_compose.h"
#include "stereo_srv_runs.h"
#include "stereo_shadow.h"
#include "vp_patch.h"
#include "vrs.h"
#include "xr_input.h"
#include "xr_context.h"

#include <algorithm>
#include <atomic>
#include <initializer_list>
#include <intrin.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <vector>

namespace bvr {
namespace {

/* Twins and shadows are attached to what they copy, so the runtime frees them
   with it. A pointer-keyed table cannot do that safely - D3D11 recycles
   addresses, and this project has been bitten by exactly that before. */
/* {0D0A9C41-6F3B-4E52-9C7A-2B1E4D8F6A30} */
const GUID kTwinRes  = { 0x0d0a9c41, 0x6f3b, 0x4e52, { 0x9c, 0x7a, 0x2b, 0x1e, 0x4d, 0x8f, 0x6a, 0x30 } };
/* {1E1BAD52-7A4C-4F63-8D6B-3C2F5E907B41} */
const GUID kTwinView = { 0x1e1bad52, 0x7a4c, 0x4f63, { 0x8d, 0x6b, 0x3c, 0x2f, 0x5e, 0x90, 0x7b, 0x41 } };
/* {2F2CBE63-8B5D-4A74-9E7C-4D3F6FA18C52} */
const GUID kCbShadow = { 0x2f2cbe63, 0x8b5d, 0x4a74, { 0x9e, 0x7c, 0x4d, 0x3f, 0x6f, 0xa1, 0x8c, 0x52 } };
/* Per-subresource surface state (TEST 181). A new GUID rather than TEST 165's:
   the payload changed shape. {5C5FE196-BE80-4DA7-81AF-706C9CD4BF85} */
/* {4B4ED085-AD7F-4C96-B09E-6F5B8BC3AE74} */
const GUID kShaderDecl = { 0x4b4ed085, 0xad7f, 0x4c96, { 0xb0, 0x9e, 0x6f, 0x5b, 0x8b, 0xc3, 0xae, 0x74 } };
/* Which subresources a view covers, cached on the view.
   {6D60F2A7-CF91-4EB8-92B0-817DADE5C096} */
const GUID kViewInfo = { 0x6d60f2a7, 0xcf91, 0x4eb8, { 0x92, 0xb0, 0x81, 0x7d, 0xad, 0xe5, 0xc0, 0x96 } };
/* IID_ID3D11ShaderReflection as d3dcompiler_47 knows it. */
const GUID kIidReflect = { 0x8d536ca1, 0x0cca, 0x4956, { 0xa8, 0x37, 0x78, 0x69, 0x63, 0x75, 0x55, 0x84 } };

/* --- extra views (TEST 1262, quad views 2.1) --------------------------------
   Every twin / twin view / camera copy lookup resolves to the view in t_view.
   View 1 uses the GUIDs above, unchanged; view v > 1 the same GUID with the last
   byte xor (v - 1). Code that writes twins loops over the views (each_view);
   code that only reads keeps t_view = 1 unless a caller set it. */
thread_local int t_view = 1;
int g_viewCount = 1;                  /* render thread: changed only at a frame boundary */
std::atomic<int> g_viewPending{ 1 };  /* what stereo_set_active asked for */

/* What each extra view is (TEST 1263, quad views 2.2).
     offset   multiple of the eye offset d: 1 = the other eye, 0 = the engine's own
     zoom     a focus view: NDC' = k NDC + o (TEST 1260), the box made full-screen
     parent   the view whose eye it sits in: 0 = the engine's, 1 = view 1 */
struct ViewDef
{
    float offset;
    bool  zoom;
    float kx, ky, ox, oy;
    int   parent;
};
ViewDef g_vdef[kStereoMaxViews + 1] = {
    { 0, false, 1, 1, 0, 0, 0 }, { 1, false, 1, 1, 0, 0, 0 },
    { 1, false, 1, 1, 0, 0, 1 }, { 1, false, 1, 1, 0, 0, 1 } };

/* TEST 1284: quad views mode, live - 0 off, 1 four full renders (dev), 2 reduced
   views. -1 = the cfg's quad_views. Changed only by stereo_set_quad_mode, which
   xr_context calls inside a rescale, so the eye sizes change with it. */
std::atomic<int> g_quadMode{ -1 };

int quad_mode()
{
    int m = g_quadMode.load(std::memory_order_relaxed);
    if (m < 0)
    {
        const float c = config_float("quad_views", 0.0f);
        m = c >= 2.0f ? 2 : (c > 0.0f ? 1 : 0);
        g_quadMode.store(m, std::memory_order_relaxed);
    }
    return m;
}

bool quad_cfg() { return quad_mode() > 0; }

/* TEST 1370: three renders - the other eye's outer is not rendered but warped
   from the engine eye's (both boxes stay real renders). TEST 1373: default OFF,
   cfg only - the owner judged its disocclusion edges too visible and removed
   the panel toggle. quad_warp = 1 brings it back. */
std::atomic<int> g_quadWarpOn{ -1 };   /* -1 until read from the cfg */

bool quad_warp_cfg()
{
    int on = g_quadWarpOn.load(std::memory_order_relaxed);
    if (on < 0)
    {
        on = config_bool("quad_warp", false) ? 1 : 0;
        g_quadWarpOn.store(on, std::memory_order_relaxed);
    }
    return on != 0 && quad_mode() >= 2;
}

/* quad_views = 1: four renders - both eyes as today, and a focus view per eye
   (view 2 the engine's eye, view 3 the other), its box quad_box of each axis,
   quad_box_down of the eye's half-height below centre. Else stereo_views copies. */
static float clamp_box(float box) { return box < 0.2f ? 0.2f : (box > 0.9f ? 0.9f : box); }

/* TEST 1266: the box the panel asks for; stereo_frame_boundary applies it. */
std::atomic<float> g_quadBoxWant{ 0.0f };
float g_quadBoxApplied = 0.0f;   /* render thread */

/* TEST 1280: where the box sits. Follows the gaze (XR_EXT_eye_gaze_interaction:
   PSVR2 through PSVR2Toolkit, any SteamVR/OpenXR eye tracker) when quad_eye is on,
   else the eye's centre; then quad_box_inward (NDC of the half-width, + toward the
   nose in BOTH eyes - lines the two boxes up where the lens centres sit off the
   frustum's) and quad_box_down. Live from the panel (bvr_set_quad_place). */
extern std::atomic<int> g_drawnSide;         /* TEST 425, below */
std::atomic<int>   g_quadEye{ -1 };          /* -1 = the cfg's */
std::atomic<float> g_quadInward{ 0.0f }, g_quadDown{ 0.0f };
float g_boxCx[4] = {}, g_boxCy[4] = {};      /* render thread: the centres applied */
bool  g_boxGaze = false;                     /* render thread: the last placement followed a gaze */

/* The defs the PREVIOUS frame rendered with: its motion vectors point into that
   focus image, and compose (after the boundary) shows that frame. */
ViewDef g_vdefPrev[kStereoMaxViews + 1] = {
    { 0, false, 1, 1, 0, 0, 0 }, { 1, false, 1, 1, 0, 0, 0 },
    { 1, false, 1, 1, 0, 0, 1 }, { 1, false, 1, 1, 0, 0, 1 } };

/* TEST 1330: the focus frame is the box grown by quad_guard of its size on each
   side; quad_compose draws only the box. */
static void set_focus_defs(float box)
{
    const float k = 1.0f / (box * (1.0f + 2.0f * stereo_quad_guard()));
    /* centre c in the eye's NDC: NDC' = k (NDC - c), so o = -k c */
    g_vdef[2] = { 0, true, k, k, -k * g_boxCx[2], -k * g_boxCy[2], 0 };
    /* TEST 1370: with the warp there is no rendered view 1 - the other eye's box
       takes shafts, bloom, exposure and map terrain from the engine eye's */
    g_vdef[3] = { 1, true, k, k, -k * g_boxCx[3], -k * g_boxCy[3], quad_warp_cfg() ? 0 : 1 };
    g_quadBoxApplied = box;
}

/* The box centres for this frame; true when they moved. */
static bool place_boxes(float box)
{
    int eye = g_quadEye.load(std::memory_order_relaxed);
    if (eye < 0)
    {
        g_quadEye.store(eye = config_bool("quad_eye", true) ? 1 : 0, std::memory_order_relaxed);
        g_quadInward.store(config_float("quad_box_inward", 0.0f), std::memory_order_relaxed);
        g_quadDown.store(config_float("quad_box_down", 0.0f), std::memory_order_relaxed);
    }
    float gx = 0.0f, gy = 0.0f, tx = 0.0f, ty = 0.0f, l = 0.0f, r = 0.0f, u = 0.0f, d = 0.0f;
    const bool gaze = eye > 0 && input_gaze(&tx, &ty) &&
                      vp_measured_tangents(&l, &r, &u, &d) && r > l && u > d;
    if (gaze)
    {
        gx = (2.0f * tx - (r + l)) / (r - l);
        gy = (2.0f * ty - (u + d)) / (u - d);

        /* TEST 1291: the box is drawn a frame after the gaze is read and shown a
           frame after that, so a fast eye lands outside it - a saccade leads along
           its movement by quad_gaze_lead frames.
           TEST 1296: small movements (tracker noise, fixation drift, microsaccades)
           shook the box. A jump over quad_gaze_snap is a saccade and is taken at
           once (plus the lead); anything smaller goes through a One Euro filter -
           heavy smoothing at rest, less the faster the eye moves. */
        static const float lead = config_float("quad_gaze_lead", 1.0f);
        static const float snap = config_float("quad_gaze_snap", 0.05f);      /* NDC, ~3 deg */
        static const float minCut = config_float("quad_gaze_smooth", 1.5f);   /* Hz at rest */
        static const float beta = config_float("quad_gaze_fast", 8.0f);       /* Hz per NDC/s */
        static float px = 0.0f, py = 0.0f, fx = 0.0f, fy = 0.0f, dx = 0.0f, dy = 0.0f;
        static int64_t last = 0;
        static bool have = false;
        LARGE_INTEGER now, freq;
        QueryPerformanceCounter(&now);
        QueryPerformanceFrequency(&freq);
        const float dt = have ? static_cast<float>(now.QuadPart - last) / static_cast<float>(freq.QuadPart) : 0.0f;
        last = now.QuadPart;
        const float vx = gx - px, vy = gy - py;   /* raw, this frame */
        px = gx;
        py = gy;
        const float jx = gx - fx, jy = gy - fy;
        if (!have || dt <= 0.0f || dt > 0.25f || jx * jx + jy * jy > snap * snap)
        {
            fx = gx;                              /* saccade (or first/stale): instant */
            fy = gy;
            dx = dy = 0.0f;
            if (have && lead > 0.0f)
            {
                gx += std::clamp(vx * lead, -0.3f, 0.3f);
                gy += std::clamp(vy * lead, -0.3f, 0.3f);
            }
        }
        else
        {
            const auto alpha = [dt](float cut) { return 1.0f / (1.0f + 1.0f / (6.2831853f * cut * dt)); };
            const float ad = alpha(5.0f);
            dx += ad * (jx / dt - dx);
            dy += ad * (jy / dt - dy);
            const float a = alpha(minCut + beta * sqrtf(dx * dx + dy * dy));
            fx += a * jx;
            fy += a * jy;
            gx = fx;
            gy = fy;
        }
        have = true;
    }
    if (gaze != g_boxGaze)
        BVR_INFO("Quad views (TEST 1280): the sharp box %s.", gaze ? "follows the gaze"
                 : eye <= 0 ? "is fixed (quad_eye = 0)"
                 : input_gaze_bound() ? "is fixed - eye tracker bound but no gaze now"
                                      : "is fixed - no eye tracker from the runtime");
    g_boxGaze = gaze;

    /* + toward the nose: the left eye's nose is +x. Unknown side = no inward. */
    const int side = g_drawnSide.load(std::memory_order_relaxed);   /* +1: the engine draws the left */
    const float in = g_quadInward.load(std::memory_order_relaxed);
    const float lim = 1.0f - box;   /* the box stays inside the eye */
    const float cx[4] = { 0, 0, gx + side * in, gx - side * in };
    const float cy = std::clamp(gy - g_quadDown.load(std::memory_order_relaxed), -lim, lim);
    /* a small deadzone after the filter (TEST 1296): no def change for sub-pixel moves */
    static const float step = config_float("quad_gaze_step", 0.003f);   /* TEST 1296: filtered now */
    bool moved = false;
    for (int v = 2; v <= 3; ++v)
    {
        const float x = std::clamp(cx[v], -lim, lim);
        if (fabsf(x - g_boxCx[v]) > step || fabsf(cy - g_boxCy[v]) > step)
        {
            g_boxCx[v] = x;
            g_boxCy[v] = cy;
            moved = true;
        }
    }
    return moved;
}

int views_cfg()
{
    if (quad_cfg())
    {
        /* The focus views' defs, made the first time quad views is on (at launch or
           from the panel); the box and its place change at frame boundaries after. */
        static bool defs = false;
        if (!defs)
        {
            defs = true;
            /* TEST 1265: with reduced views (quad_views 2) the box defaults to their
               scale, so the focus image lands 1:1 in it - full density. */
            const float scale = config_float("quad_scale", 0.5f);
            const float box = clamp_box(config_float("quad_box", quad_mode() >= 2 ? scale : 0.5f));
            place_boxes(box);
            set_focus_defs(box);
            memcpy(g_vdefPrev, g_vdef, sizeof(g_vdefPrev));
            float expected = 0.0f;
            g_quadBoxWant.compare_exchange_strong(expected, box, std::memory_order_relaxed);
            BVR_INFO("Quad views (TEST 1263): 3 extra views - the other eye, and a focus view "
                     "per eye, box %.2f of each axis (zoom %.2f), %.2f of the half-height down.",
                     box, g_vdef[2].kx, config_float("quad_box_down", 0.0f));
        }
        return 3;
    }
    static const int n = [] {
        const int v = static_cast<int>(config_float("stereo_views", 1.0f));
        return v < 1 ? 1 : (v > kStereoMaxViews ? kStereoMaxViews : v);
    }();
    return n;
}

/* How far view v sits along the eye offset d: view 1 is the other eye (d). */
float view_offset(int v) { return g_vdef[v].offset; }

/* Focus views are live: quad_views and the view count it set. */
bool quad_live() { return g_viewCount >= 3 && g_vdef[2].zoom; }
bool quad_vrs() { static const bool on = config_bool("quad_vrs", false); return on; }   /* TEST 1297 */

/* TEST 1263: the zoom on camera lanes, row vectors (clip = p M), as TEST 1260's
   tools/quad_lanes_check.py proved them on captures.
     world->clip   M' = M Z      columns 0/1: k col + o col3
     clip->world   M' = Z^-1 M   rows 0/1 over k, row 3 less (o/k) of them */
void zoom_fwd(float* m, float kx, float ky, float ox, float oy)
{
    for (int r = 0; r < 4; ++r)
    {
        const float w = m[r * 4 + 3];
        m[r * 4 + 0] = kx * m[r * 4 + 0] + ox * w;
        m[r * 4 + 1] = ky * m[r * 4 + 1] + oy * w;
    }
}

void zoom_inv(float* m, float kx, float ky, float ox, float oy)
{
    for (int c = 0; c < 4; ++c)
    {
        const float r0 = m[0 * 4 + c], r1 = m[1 * 4 + c];
        m[0 * 4 + c] = r0 / kx;
        m[1 * 4 + c] = r1 / ky;
        m[3 * 4 + c] -= (ox / kx) * r0 + (oy / ky) * r1;
    }
}

/* TEST 1260: Z on a JITTERED lane scales the TAA jitter j (NDC) by k; this
   offset keeps it one pixel of the view. Unjittered lanes take o itself. */
float zoom_o(float k, float o, float j) { return o + (1.0f - k) * j; }

float g_zoomJx = 0.0f, g_zoomJy = 0.0f;   /* this frame's main jitter, NDC (-P20, -P21) */
float g_mainVpJ[16] = {};                 /* the main view's jittered +240 */
bool  g_mainVpJValid = false;

GUID view_guid(const GUID& base, int v)
{
    GUID g = base;
    g.Data4[7] = static_cast<unsigned char>(g.Data4[7] ^ (v - 1));
    return g;
}

struct ViewGuids
{
    GUID twinRes[kStereoMaxViews + 1], twinView[kStereoMaxViews + 1], cbShadow[kStereoMaxViews + 1];
    ViewGuids()
    {
        for (int v = 1; v <= kStereoMaxViews; ++v)
        {
            twinRes[v] = view_guid(kTwinRes, v);
            twinView[v] = view_guid(kTwinView, v);
            cbShadow[v] = view_guid(kCbShadow, v);
        }
    }
};
const ViewGuids g_vg;

struct ViewScope
{
    int was;
    explicit ViewScope(int v) : was(t_view) { t_view = v; }
    ~ViewScope() { t_view = was; }
    ViewScope(const ViewScope&) = delete;
    ViewScope& operator=(const ViewScope&) = delete;
};

/* f() once per extra view with t_view set; true when it returned true for all. */
template <typename F>
bool each_view(F f)
{
    bool all = true;
    for (int v = 1; v <= g_viewCount; ++v)
    {
        ViewScope vs(v);
        all = f() && all;
    }
    return all;
}

std::atomic<bool> g_active{ false };

/* Bumped every time native stereo is switched ON. A surface state written under
   an older epoch reads as untracked, so nothing that diverged in an earlier
   session - or while the mode was off and nothing kept the twins in step - is
   trusted: the twin is refilled from the original the first time it is needed. */
std::atomic<uint32_t> g_epoch{ 1 };

/* TEST 1330: bumped by every surface state write (state_put_p), every epoch bump
   and every frame boundary. A result worked out from surface states stays right
   while this has not moved - what lets the shadow path answer "is this texture
   per-eye" and "do these targets still need marking" once per pass. */
std::atomic<uint32_t> g_surfGen{ 1 };

thread_local bool t_inDup = false;
thread_local int  t_ignore = 0;

bool group_live();      /* TEST 1250, defined with the grouping code */
void group_flush_twin();
uint64_t g_activeTick = 0;                    /* TEST 1340: GetTickCount64 when stereo went on */
std::atomic<int> g_qpPhase{ 0 };              /* TEST 1360: 0 all views, 1 view 1 skipped */
bool g_qpSkip = false;                        /* TEST 1360: render thread, taken at the frame boundary */
/* TEST 1370: three renders - the other eye's outer is the engine eye's, warped.
   Render thread. */
bool  g_warpSkip = false;                     /* this frame does not render view 1 */
bool  g_warpRendered = false;                 /* the frame being captured did not */
bool  g_warpBroken = false;                   /* the warp failed once: four renders from then on */
/* TEST 1381: map terrain census, render thread, reported per perf window */
uint64_t g_tdSeen = 0, g_tdDup = 0, g_tdTake = 0, g_tdArgTwin[4] = {}, g_tdArgOrig[4] = {};
float g_warpP00 = 0.0f, g_warpLinY = 0.0f, g_warpLinZ = 0.0f, g_warpTx = 0.0f;
uint64_t g_warpCamFrame = 0, g_warpDepthFrame = 0;
ID3D11Resource* g_warpDepth = nullptr;        /* view 0's DLSS depth, held */
uint32_t g_warpW = 0, g_warpH = 0;            /* its render size */
std::atomic<uint32_t> g_groupEpoch{ 1 };      /* TEST 1250: bumped whenever tracking restarts */

uint64_t g_frame = 0;                 /* render thread only */

/* TEST 425: which eye the ENGINE draws this frame - +1 the left, -1 the right,
   0 not known yet. Set from the main view's own right axis against the
   published eyes, the same test that picks the side of the eye offset. */
std::atomic<int>   g_drawnSide{ 0 };
std::atomic<float> g_maskNasalTan{ 0.0f };
std::atomic<float> g_maskEyeAspect{ 0.0f };
/* The runtime eye's up and down half-angle tangents (positive), for the top
   and bottom cut; and the VR panel's guard (degrees, -1 = the cfg's) and
   top/bottom switch (-1 = the cfg's). */
/* The eye's render size (its scene depth) and output size: a viewport shaped
   like the eye must also BE one of them. With a near-square eye (Quest 3 at
   3540x3536) the aspect alone matched square shadow maps, and the scissor/VRS
   cost the right eye its torch shadows. */
std::atomic<uint32_t> g_maskRenderW{ 0 }, g_maskRenderH{ 0 }, g_maskOutW{ 0 }, g_maskOutH{ 0 };
std::atomic<uint64_t> g_cMasked{0}, g_cMaskEngineScissor{0}, g_cMaskShape{0};
/* The scissor-enabled copy of an engine rasterizer state, held by that state;
   and a mark on a state the engine already scissors itself.
   {9B2E4F61-3C7A-4D85-A1B6-5E8F0C2D7A93} {9B2E4F62-3C7A-4D85-A1B6-5E8F0C2D7A93} */
const GUID kScissorClone = { 0x9b2e4f61, 0x3c7a, 0x4d85, { 0xa1, 0xb6, 0x5e, 0x8f, 0x0c, 0x2d, 0x7a, 0x93 } };
const GUID kScissorOwn   = { 0x9b2e4f62, 0x3c7a, 0x4d85, { 0xa1, 0xb6, 0x5e, 0x8f, 0x0c, 0x2d, 0x7a, 0x93 } };

std::atomic<uint64_t> g_cOps{0}, g_cTainted{0}, g_cDup{0};
std::atomic<uint64_t> g_cTwins{0}, g_twinBytes{0};
std::atomic<uint64_t> g_cCbUpload{0}, g_cCbCamera{0}, g_cCbLight{0};
std::atomic<uint64_t> g_cTwinFail{0}, g_cRefused{0}, g_cSync{0}, g_cReadback{0};
std::atomic<uint64_t> g_cTwinFast{0}, g_cTwinSlow{0};               /* TEST 1271 */
std::atomic<uint64_t> g_cRtcHit{0}, g_cRtcMiss{0}, g_cRtcBad{0};    /* TEST 1270 */
bool g_rtcOff = false;   /* TEST 1270: the cache disagreed once - off for the run */
ID3D11View* twin_view_ensure(ID3D11View* v, int kind);
std::atomic<uint64_t> g_cUnknownDecl{0}, g_cSwapOverflow{0}, g_cCbFull{0};
std::atomic<uint64_t> g_cCpuMirror{0};
std::atomic<uint64_t> g_cCbMain1760{0}, g_cCbMain128{0}, g_cCbMain224{0}, g_cCbFar{0};
std::atomic<uint64_t> g_cCbPred{0};   /* TEST 1382: per-frame buffers let in by the camera's motion */
std::atomic<uint64_t> g_cOffsetFallback{0}, g_cLightShared{0}, g_cReadSync{0}, g_cVtShared{0};
std::atomic<uint64_t> g_cIndirect{0}, g_cCbMainRel{0};   /* TEST 340 */
std::atomic<uint64_t> g_syncBytes{0};
/* TEST 1502: warning signs since start, for the crash lines (the report counters
   above reset every window). Twin failures, full CB slots and RT-cache
   disagreements are already totals. */
std::atomic<uint64_t> g_totRingFail{0}, g_totCrossThread{0}, g_totReplayLost{0}, g_totUnrec{0},
                      g_totSwapOverflow{0};
/* TIMED ON ONE FRAME IN kTimeEvery, NOT EVERY OP.

   qpc_now() was called on entry to stereo_begin and again at each of its four
   exits - 2 QueryPerformanceCounter per op, 4 per duplicated op - and it was
   not gated by stereo_perf. At the ~2245 draws a frame the 2026-09-17 capture
   holds that is 4.5-9k QPC calls a frame, paid to measure a number that is
   reported once every 5 s.

   Sampling one frame in 23 gives the same ms-per-frame figure, because the
   divisor counts timed frames rather than all of them. 23 is the cadence the
   GPU-by-pass instrument already samples on (kPassEvery in stereo_perf.cpp),
   picked there to be coprime with anything that alternates by eye or frame. */
const uint64_t kTimeEvery = 23;
std::atomic<bool> g_timeOps{false};
std::atomic<uint64_t> g_timedFrames{0};

std::atomic<uint64_t> g_tExamine{0}, g_tDup{0};

/* TEST 1269: begin_op's time by phase, on timed frames only (kTimeEvery). Batch
   flushes that run inside it are taken out of each phase into PH_FLUSH. */
enum { PH_SHADER, PH_CB, PH_SRV, PH_OUT, PH_PASS, PH_NOTVD, PH_SYNC, PH_TWIN1, PH_TWINN,
       PH_TAIL, PH_REFUSE, PH_FLUSH, PH_COUNT };
std::atomic<uint64_t> g_tPh[PH_COUNT];
std::atomic<uint64_t> g_cPhVd{0}, g_cPhNotVd{0};
thread_local int64_t t_flushTicks = 0;   /* group_flush's time on this thread, always */
std::atomic<uint64_t> g_declParsed{0}, g_declFailed{0}, g_declAgree{0}, g_declDiffer{0};
std::atomic<uint64_t> g_declChecked{0};

int64_t qpc_now()
{
    LARGE_INTEGER t;
    QueryPerformanceCounter(&t);
    return t.QuadPart;
}

double qpc_ms(uint64_t ticks)
{
    static const double perMs = [] {
        LARGE_INTEGER f;
        QueryPerformanceFrequency(&f);
        return static_cast<double>(f.QuadPart) / 1000.0;
    }();
    return static_cast<double>(ticks) / perMs;
}

/* NOTHING OF OURS IS THE ENGINE'S FRAME.
 *
   Not a re-issue or a twin sync (t_inDup), not an external write we are making
   for the second eye (t_ignore - the DLSS evaluation), and not anything issued
   inside our Present tick: the AFR staging copies, the mirror, the warp. Before
   TEST 181 those were tracked like engine passes, so copying the diverged eye
   image into a staging texture of ours twinned the staging texture and copied
   the second eye into it too, every frame. */
bool ignored()
{
    if (in_present_chain_on_this_thread())      /* TEST 1510: an overlay's draw */
    {
        static bool said = false;
        if (!said && g_active.load(std::memory_order_relaxed))
        {
            said = true;
            BVR_INFO("TEST 1510: another Present hook (Steam/Discord overlay or similar) is drawing "
                     "after our frame; its draws, clears and copies are passed straight through, "
                     "not taken for the engine's.");
        }
        return true;
    }
    return t_inDup || t_ignore > 0 || in_present_on_this_thread();
}

// ---------------------------------------------------------------------------
// the eye offset, and the camera the engine is rendering from
// ---------------------------------------------------------------------------

/* The two eyes managed last published. Used for the DISTANCE a camera may be
   from the head and for the IPD - never, since TEST 182, as the exact camera an
   upload is tested against: the engine builds a frame from a pose one
   publication old (TEST 167), so while the player moves, the published eye is
   centimetres to metres from the camera actually drawn, and the exact test
   failed for whole windows at a time ("0 of 22440 camera uploads were the main
   view"). Each failed upload left the second eye drawn from the FIRST eye's
   camera for that pass. */
/* World units per metre of the published eyes (stereo_set_world_scale). */
std::atomic<float> g_worldScale{ 1.0f };
std::atomic<bool>  g_ipdResetPending{ false };

struct PubEyes
{
    float cur[3];    /* the eye the engine is drawing */
    float other[3];
    float d[3];      /* other - cur */
    float dir[3];    /* unit */
    float ipd;
    bool  valid;
};

PubEyes published_eyes()
{
    PubEyes p = {};
    VpFrame cur = {}, other = {};
    if (!vp_debug_published(&cur, &other) || !cur.valid || !other.valid)
        return p;

    for (int i = 0; i < 3; ++i)
    {
        p.cur[i] = cur.eyeCamera[12 + i];
        p.other[i] = other.eyeCamera[12 + i];
        p.d[i] = p.other[i] - p.cur[i];
    }
    p.ipd = sqrtf(p.d[0] * p.d[0] + p.d[1] * p.d[1] + p.d[2] * p.d[2]);
    /* A plausible IPD and nothing else - in METRES, so scaled to the world the
       eyes are published in. The campaign map table publishes ~15 units per
       metre, and an unscaled 0.5 rejected every pair (TEST 286: "0 of 16465
       camera uploads were the main view", IPD 0.000). */
    const float s = g_worldScale.load(std::memory_order_relaxed);
    p.valid = p.ipd > 0.005f * s && p.ipd < 0.5f * s;
    if (p.valid)
        for (int i = 0; i < 3; ++i)
            p.dir[i] = p.d[i] / p.ipd;
    return p;
}

float dist3(const float* a, const float* b)
{
    const float x = a[0] - b[0], y = a[1] - b[1], z = a[2] - b[2];
    return sqrtf(x * x + y * y + z * z);
}

float near_head_m()
{
    static float cached = 2.0f;
    static bool have = false;
    if (!have)
    {
        have = true;
        cached = config_float("stereo_near_m", 2.0f);
    }
    return cached;
}

bool light_passes_shared()
{
    static bool cached = true;
    static bool have = false;
    if (!have)
    {
        have = true;
        cached = config_bool("stereo_light_shared", true);
    }
    return cached;
}

bool vt_reads_shared()
{
    static bool cached = true;
    static bool have = false;
    if (!have)
    {
        have = true;
        cached = config_bool("stereo_vt_shared", true);
    }
    return cached;
}

/* The main camera of the frame being drawn, and the one before - what the
   128- and 224-byte buffers, which carry no position of their own, are verified
   against. Render thread only. */
float    g_mainCam[3] = {};
float    g_mainD[3] = {};
uint64_t g_mainFrame = 0;
bool     g_mainValid = false;
float    g_prevMainCam[3] = {};
float    g_prevMainD[3] = {};
bool     g_prevMainValid = false;

/* The main view's g_viewproj_unjittered (+304), engine bytes - what the
   per-mesh previous-frame transforms are corrected with (see
   mesh_prev_copy). Render thread only. */
float    g_mainVpU[16] = {};
bool     g_mainVpUValid = false;

/* TEST 793: the jitter the engine RENDERED, in NDC - g_view_proj (+240) minus
   g_viewproj_unjittered (+304). A projection jitter adds j * w to clip x/y, so
   column 0/1 of the difference is j times column 3. */
std::atomic<float> g_renderJitterX{ 0.0f }, g_renderJitterY{ 0.0f };
std::atomic<bool>  g_renderJitterValid{ false };

/* How the eye offset agreed with the published one, for the log. */
double   g_offsetCosSum = 0.0;
double   g_offsetCosMin = 1.0;
uint64_t g_offsetCosN = 0;

/* THE IPD HOLDS STILL FOR A WHOLE FRAME (TEST 194).
 *
   "Black flicker on the horses' bright hair with DLSS, worse when I move my
   head." Hair is drawn twice: the G-buffer pass writes its depth and a BLACK
   albedo, and a forward pass later paints its real colour with the depth test
   EQUAL and no depth write (capture 17:21:39: S104/S102 at #2134, fn3). EQUAL
   holds for the engine's eye because the engine re-uploads per_framef bit for
   bit within a frame - its G-buffer upload (#79) and its forward-pass upload
   (#1982) hash the same at +240, +304, +688 and +928.
 *
   Eye 1's copy did not. Every upload rebuilt the offset from the published
   eyes' IPD, which is the length of a difference of two float world positions
   ~750 m out: 65.007, 65.028, 64.991, 65.021 mm on four consecutive frames of
   that capture. Managed publishes on the game thread with no order against the
   render thread, so a new value landed between the two uploads. Tens of
   micrometres of sideways shift move every interpolated depth of a hair card,
   EQUAL fails, and the pixels keep the black albedo - eye 1 only, and more the
   more the head moves.
 *
   So the IPD changes at most once a frame, at its first use, and only when the
   MEDIAN of the last 31 frames' published values has moved more than 0.2 mm from
   the held one: the headset's IPD setting gets through in a fraction of a second,
   float rounding never does. The same noise was in every frame-to-frame offset
   change eye 1's motion vectors are corrected with (+752, the per-mesh transforms).
   stereo_hold_ipd = 0 restores the per-upload IPD.
 *
   A median and not an average (TEST 195): managed publishes the other eye apart
   from the eye being drawn (vp_publish_other writes both slots), so a read can
   pair one frame's eye with the next frame's other eye, and riding that is up to
   ~11 cm of travel. The 17:53 run's published IPD reached 113 and 176 mm. An
   average would have taken 2 mm of such a spike and retuned on it; a median of
   31 needs sixteen frames of it. */
constexpr int kIpdRing = 31;
float    g_ipdRing[kIpdRing] = {};
int      g_ipdRingCount = 0;
int      g_ipdRingPos = 0;
float    g_ipdHeld = 0.0f;           /* m; 0 until the first valid publication */
uint64_t g_ipdFrame = ~0ull;
float    g_ipdFrameRaw = 0.0f;       /* the published IPD at the frame's first use */
uint64_t g_ipdMidFrames = 0;         /* for the log: frames the published IPD changed in */
uint64_t g_ipdMidLastFrame = ~0ull;
double   g_ipdMidMaxUm = 0.0;
float    g_ipdRawMin = 0.0f;
float    g_ipdRawMax = 0.0f;
uint64_t g_ipdRetunes = 0;

bool hold_ipd_enabled()
{
    static bool cached = true;
    static bool have = false;
    if (!have) { have = true; cached = config_bool("stereo_hold_ipd", true); }
    return cached;
}

float frame_ipd(float raw)
{
    if (g_ipdResetPending.exchange(false, std::memory_order_acquire))
    {
        g_ipdHeld = 0.0f;
        g_ipdRingCount = 0;
        g_ipdRingPos = 0;
    }

    if (g_ipdFrame != g_frame)
    {
        g_ipdFrame = g_frame;
        g_ipdFrameRaw = raw;

        g_ipdRing[g_ipdRingPos] = raw;
        g_ipdRingPos = (g_ipdRingPos + 1) % kIpdRing;
        if (g_ipdRingCount < kIpdRing)
            ++g_ipdRingCount;

        float sorted[kIpdRing];
        memcpy(sorted, g_ipdRing, sizeof(float) * g_ipdRingCount);
        std::sort(sorted, sorted + g_ipdRingCount);
        const float median = sorted[g_ipdRingCount / 2];

        if (g_ipdHeld <= 0.0f)
            g_ipdHeld = raw;
        else if (g_ipdRingCount >= 3 &&
                 fabs(median - g_ipdHeld) > 0.0002f * g_worldScale.load(std::memory_order_relaxed))
        {
            g_ipdHeld = median;
            ++g_ipdRetunes;
        }
    }
    else if (raw != g_ipdFrameRaw)
    {
        if (g_ipdMidLastFrame != g_frame)
        {
            g_ipdMidLastFrame = g_frame;
            ++g_ipdMidFrames;
        }
        const double um = fabs(static_cast<double>(raw) - g_ipdFrameRaw) * 1e6;
        if (um > g_ipdMidMaxUm)
            g_ipdMidMaxUm = um;
    }
    if (g_ipdRawMin == 0.0f || raw < g_ipdRawMin)
        g_ipdRawMin = raw;
    if (raw > g_ipdRawMax)
        g_ipdRawMax = raw;
    return hold_ipd_enabled() ? g_ipdHeld : raw;
}

void note_main_camera(const float cam[3], const float d[3])
{
    if (g_mainValid && g_mainFrame != g_frame)
    {
        memcpy(g_prevMainCam, g_mainCam, sizeof(g_prevMainCam));
        memcpy(g_prevMainD, g_mainD, sizeof(g_prevMainD));
        g_prevMainValid = true;
    }
    memcpy(g_mainCam, cam, sizeof(g_mainCam));
    memcpy(g_mainD, d, sizeof(g_mainD));
    g_mainFrame = g_frame;
    g_mainValid = true;
}

/* The main view's rotation this frame - g_view's 3x3 - which is what identifies
   a camera-relative upload of the same view (TEST 340b). Render thread only. */
float    g_mainRot[9] = {};
uint64_t g_mainRotFrame = ~0ull;

void note_main_rotation(const uint8_t* view)
{
    const float* v = reinterpret_cast<const float*>(view);
    for (int r = 0; r < 3; ++r)
        for (int c = 0; c < 3; ++c)
            g_mainRot[r * 3 + c] = v[r * 4 + c];
    g_mainRotFrame = g_frame;
}

bool same_rotation(const uint8_t* view, const float rot[9])
{
    const float* v = reinterpret_cast<const float*>(view);
    for (int r = 0; r < 3; ++r)
        for (int c = 0; c < 3; ++c)
            if (!(fabsf(v[r * 4 + c] - rot[r * 3 + c]) < 1e-5f))
                return false;
    return true;
}

// ---------------------------------------------------------------------------
// the camera sites, and how the second eye's copy is built
//
// Row-vector convention: p' = p * M, translation in row 3. The sites are the
// ones the frame map recovered from the engine's own buffers; each is VERIFIED
// against the live camera on every upload.
// ---------------------------------------------------------------------------

enum SiteKind { SITE_FWD, SITE_INV, SITE_POS };

struct Site { uint32_t offset; SiteKind kind; };
struct Layout { uint32_t bytes; Site sites[8]; int count; };

const Layout kLayouts[] = {
    /* per-view: position, position, view, view-projection, previous
       view-projection, ray basis (row 2 is the position), camera-to-world
       (row 3 is the position). The two positions inside those last matrices are
       NOT separate sites - the matrix rule already moves them. */
    { 1760, { {0, SITE_POS}, {16, SITE_POS}, {112, SITE_FWD}, {240, SITE_FWD},
              {304, SITE_FWD}, {688, SITE_INV}, {928, SITE_INV} }, 7 },
    { 128,  { {0, SITE_FWD} }, 1 },                       /* per pass */
    { 224,  { {64, SITE_FWD}, {128, SITE_INV} }, 2 },     /* the compute passes */
};

const Layout* layout_for(uint32_t bytes)
{
    for (const Layout& l : kLayouts)
        if (l.bytes == bytes)
            return &l;
    return nullptr;
}

float mat_at(const float* m, int r, int c) { return m[r * 4 + c]; }

/* p * M, and the sum of |terms| per component - a zero is only a zero measured
   against the size of what cancelled to produce it. */
void mul_point(const float* m, const float p[4], float out[4], float mag[4])
{
    for (int c = 0; c < 4; ++c)
    {
        float v = 0.0f, g = 0.0f;
        for (int r = 0; r < 4; ++r)
        {
            const float t = p[r] * mat_at(m, r, c);
            v += t;
            g += fabsf(t);
        }
        out[c] = v;
        mag[c] = g;
    }
}

bool finite16f(const float* m)
{
    for (int i = 0; i < 16; ++i)
        if (!finite_fast(m[i]))
            return false;
    return true;
}

/* Does this matrix take WORLD positions into a space centred on the camera? */
bool is_forward_camera(const float* m, const float c[3])
{
    if (!finite16f(m))
        return false;

    const float p[4] = { c[0], c[1], c[2], 1.0f };
    float v[4], g[4];
    mul_point(m, p, v, g);

    const float tx = 3e-5f * g[0] + 1e-4f;
    const float ty = 3e-5f * g[1] + 1e-4f;
    const float tz = 3e-5f * g[2] + 1e-4f;
    const float tw = 3e-5f * g[3] + 1e-4f;

    /* The guards ask whether the MATRIX is degenerate (a zero-filled site), not
       how large the camera's terms are: a camera-relative view's camera is the
       origin, and every one of its terms is zero (TEST 340b). */
    const float persp = fabsf(m[3]) + fabsf(m[7]) + fabsf(m[11]);
    float basis = 0.0f;
    for (int r = 0; r < 3; ++r)
        for (int k = 0; k < 3; ++k)
            basis += fabsf(m[r * 4 + k]);

    /* world -> clip: the camera is where w vanishes, and x and y with it */
    if (fabsf(v[3]) < tw && fabsf(v[0]) < tx && fabsf(v[1]) < ty && persp > 1e-3f)
        return true;

    /* world -> view: the camera is the origin */
    if (fabsf(v[0]) < tx && fabsf(v[1]) < ty && fabsf(v[2]) < tz &&
        fabsf(v[3] - 1.0f) < 1e-3f && basis > 1e-3f)
        return true;

    return false;
}

/* Does this matrix take clip positions back to world - does the ray through
   NDC (0,0) pass through the camera? */
bool is_inverse_camera(const float* m, const float c[3])
{
    if (!finite16f(m))
        return false;

    const float pa[4] = { 0.0f, 0.0f, 0.2f, 1.0f };
    const float pb[4] = { 0.0f, 0.0f, 0.8f, 1.0f };
    float a[4], b[4], g[4];
    mul_point(m, pa, a, g);
    mul_point(m, pb, b, g);
    if (fabsf(a[3]) < 1e-12f || fabsf(b[3]) < 1e-12f)
        return false;

    float p0[3], p1[3];
    for (int i = 0; i < 3; ++i)
    {
        p0[i] = a[i] / a[3];
        p1[i] = b[i] / b[3];
    }

    float u[3] = { p1[0] - p0[0], p1[1] - p0[1], p1[2] - p0[2] };
    const float len = sqrtf(u[0] * u[0] + u[1] * u[1] + u[2] * u[2]);
    if (!(len > 1e-3f) || !finite_fast(len))
        return false;
    for (int i = 0; i < 3; ++i)
        u[i] /= len;

    const float w[3] = { c[0] - p0[0], c[1] - p0[1], c[2] - p0[2] };
    const float t = w[0] * u[0] + w[1] * u[1] + w[2] * u[2];
    float perp = 0.0f;
    for (int i = 0; i < 3; ++i)
    {
        const float e = w[i] - t * u[i];
        perp += e * e;
    }
    return sqrtf(perp) < 0.02f && fabsf(t) < 1e5f;
}

bool is_camera_position(const float* v, const float c[3])
{
    return fabsf(v[0] - c[0]) < 0.02f && fabsf(v[1] - c[1]) < 0.02f &&
           fabsf(v[2] - c[2]) < 0.02f;
}

/* M' = T(-d) * M : only row 3 moves. */
void apply_forward(float* m, const float d[3])
{
    for (int c = 0; c < 4; ++c)
        m[3 * 4 + c] -= d[0] * mat_at(m, 0, c) + d[1] * mat_at(m, 1, c) +
                        d[2] * mat_at(m, 2, c);
}

/* M' = M * T(+d) : every row gains its own w times d. */
void apply_inverse(float* m, const float d[3])
{
    for (int r = 0; r < 4; ++r)
    {
        const float w = mat_at(m, r, 3);
        for (int c = 0; c < 3; ++c)
            m[r * 4 + c] += w * d[c];
    }
}

// ---------------------------------------------------------------------------
// constant buffers
// ---------------------------------------------------------------------------

struct CbEntry
{
    ID3D11Resource* original;
    uint32_t        bytes;
    uint64_t        cameraFrame;    /* last frame its contents were the main view */
    uint64_t        lightFrame;     /* last frame they were a light view at the player */
    uint64_t        riderFrame;     /* TEST 1263: postfxf with focus-view copies this frame */
    /* Per extra view [1..N] (TEST 1262; [0] unused). shadow = that view's copy.
       TEST 1250: eye1 = its bytes as last written into `shadow` (which is
       rewritten in place), so a grouped record can keep its own version. Kept
       only while grouping is live; eye1Frame says which frame wrote them. */
    ID3D11Buffer*   shadow[kStereoMaxViews + 1];
    uint8_t*        eye1[kStereoMaxViews + 1];
    uint32_t        eye1Ver[kStereoMaxViews + 1];
    uint64_t        eye1Frame[kStereoMaxViews + 1];
    uint64_t        eye1SnapBatch[kStereoMaxViews + 1];  /* version eye1SnapVer is in this batch's arena */
    uint32_t        eye1SnapVer[kStereoMaxViews + 1];
    uint32_t        eye1SnapOff[kStereoMaxViews + 1];
};

constexpr int kCbTableSlots = 1024;
CbEntry g_cbTable[kCbTableSlots] = {};

CbEntry* cb_find(ID3D11Resource* r, bool create)
{
    uintptr_t h = reinterpret_cast<uintptr_t>(r);
    h ^= h >> 16;
    const int start = static_cast<int>((h >> 4) & (kCbTableSlots - 1));

    for (int i = 0; i < kCbTableSlots; ++i)
    {
        CbEntry& e = g_cbTable[(start + i) & (kCbTableSlots - 1)];
        if (e.original == r)
            return &e;
        if (e.original == nullptr)
        {
            if (!create)
                return nullptr;
            memset(&e, 0, sizeof(e));
            e.original = r;
            return &e;
        }
    }
    if (create)
        g_cCbFull.fetch_add(1, std::memory_order_relaxed);
    return nullptr;
}

thread_local uint8_t* t_scratch = nullptr;
thread_local size_t   t_scratchCap = 0;

bool scratch_for(size_t n)
{
    if (t_scratchCap >= n)
        return true;
    uint8_t* p = static_cast<uint8_t*>(realloc(t_scratch, n));
    if (p == nullptr)
        return false;
    t_scratch = p;
    t_scratchCap = n;
    return true;
}

/* The shadow to bind in place of this buffer, or null when what it holds now is
   not the main view's. */
ID3D11Buffer* cb_shadow_live(ID3D11Buffer* b)
{
    if (b == nullptr)
        return nullptr;
    CbEntry* e = cb_find(static_cast<ID3D11Resource*>(b), false);
    if (e == nullptr || e->shadow[t_view] == nullptr || e->cameraFrame != g_frame)
        return nullptr;
    return e->shadow[t_view];
}

/* TEST 1263: postfxf, copied for the focus views this frame (a RIDER: swapped on
   operations already per-view, never the reason one is). */
bool cb_rider_live(ID3D11Buffer* b)
{
    if (b == nullptr)
        return false;
    CbEntry* e = cb_find(static_cast<ID3D11Resource*>(b), false);
    return e != nullptr && e->riderFrame == g_frame && e->riderFrame != 0;
}

ID3D11Buffer* cb_rider_shadow(ID3D11Buffer* b)
{
    CbEntry* e = b ? cb_find(static_cast<ID3D11Resource*>(b), false) : nullptr;
    return e != nullptr && e->riderFrame == g_frame ? e->shadow[t_view] : nullptr;
}

/* Does this buffer hold, right now, a LIGHT view taken at the player's position -
   the shadow cascades' per-view constants? */
bool cb_light_live(ID3D11Buffer* b)
{
    if (b == nullptr)
        return false;
    CbEntry* e = cb_find(static_cast<ID3D11Resource*>(b), false);
    return e != nullptr && e->lightFrame == g_frame && e->lightFrame != 0;
}

// ---------------------------------------------------------------------------
// shader declarations - which slots a shader can actually read or write
// ---------------------------------------------------------------------------

/* TEST 1267: DECL_SHAFT_SKIP / _CROP mark the sun shaft pixel shaders. */
enum : uint32_t { DECL_KNOWN = 1u, DECL_UAV_HIGH = 2u, DECL_SHAFT_SKIP = 4u, DECL_SHAFT_CROP = 8u,
                  DECL_SAO = 16u, DECL_SAO_L = 32u,     /* TEST 1290, 1295 */
                  DECL_AO_CHAIN = 64u, DECL_AO_UP = 128u,     /* TEST 1320 */
                  DECL_TERRAIN = 256u, DECL_TERRAIN_LAST = 512u };   /* TEST 1352 */

/* TEST 1352: THE CAMPAIGN MAP'S GROUND IS ITS EYE'S IN THE BOX. The engine's
   adaptive terrain is a subdivision tree kept on the GPU (frame map 20261015_205206:
   CS S65-S68 twice = two LOD steps a frame, S69 the draw arguments, VS S70 draws
   it indirectly off R197). Each view keeps its own tree (TEST 340), so a focus
   view refines it for its zoomed camera - ~log2(zoom) levels deeper - at the same
   two steps a frame: zooming fast or from high up, the box's tree lags, its holes
   show the sea plane through them, and the box reads as a window. Focus views
   now skip these passes; at the last one each takes its eye's buffers - the same
   ground as the outer, never behind. quad_terrain_from_eye = 0 turns it off. */
uint32_t terrain_flag(const void* code, size_t len)
{
    static const bool on = config_bool("quad_terrain_from_eye", true);
    if (!on)
        return 0;
    uint64_t h = 1469598103934665603ull;
    const uint8_t* p = static_cast<const uint8_t*>(code);
    for (size_t i = 0; i < len; ++i)
        h = (h ^ p[i]) * 1099511628211ull;
    uint32_t f = 0;
    if (h == 0x6bc07a27276af616ull || h == 0x3f8594709776edddull || h == 0x9f6a375f2cf0271cull ||
        h == 0xf80926b010ca3877ull)
        f = DECL_TERRAIN;
    else if (h == 0x092c08c735d01e72ull)
        f = DECL_TERRAIN_LAST;
    if (f != 0)
        BVR_INFO("Quad views (TEST 1352): map terrain shader %016llx tagged%s - focus views take "
                 "their eye's ground.", static_cast<unsigned long long>(h),
                 f == DECL_TERRAIN_LAST ? " (last pass)" : "");
    return f;
}

struct ShaderDecl
{
    uint32_t flags;
    uint32_t cb;         /* bit per constant-buffer slot, 0..13 */
    uint32_t uav;        /* bit per UAV slot, 0..31 */
    uint32_t smp;        /* bit per sampler slot, 0..15 (TEST 1250: what a grouped record binds) */
    uint64_t t[2];       /* bit per texture/buffer slot, 0..127 */
    uint64_t shared[2];  /* texture slots always read from the original (vt_*, TEST 288) */
    SrvRuns srvRuns;
};

uint32_t rd32(const uint8_t* p)
{
    uint32_t v;
    memcpy(&v, p, 4);
    return v;
}

/* The declarations, straight out of the tokenized program - present whether or
   not the reflection chunk was stripped. SM 5.1 register spaces make the first
   index a range id rather than a slot, so those are not guessed at. */
bool parse_program(const uint32_t* p, uint32_t n, ShaderDecl& out)
{
    if (n < 2)
        return false;
    const uint32_t major = (p[0] >> 4) & 0xF;
    const uint32_t minor = p[0] & 0xF;
    if (major > 5 || (major == 5 && minor >= 1))
        return false;

    uint32_t len = p[1];
    if (len > n)
        len = n;

    uint32_t i = 2;
    while (i < len)
    {
        const uint32_t tok = p[i];
        const uint32_t opc = tok & 0x7FF;
        uint32_t ilen;
        if (opc == 0x35)                       /* customdata: length follows */
        {
            if (i + 1 >= len)
                return false;
            ilen = p[i + 1];
        }
        else
        {
            ilen = (tok >> 24) & 0x7F;
        }
        if (ilen == 0 || i + ilen > len)
            return false;

        const bool isCb  = opc == 0x59;
        const bool isRes = opc == 0x58 || opc == 0xA1 || opc == 0xA2;
        const bool isUav = opc == 0x9C || opc == 0x9D || opc == 0x9E;
        /* dcl_sampler (TEST 1250). Never fails the parse - the masks above decide
           native stereo; an unexpected form only means "every sampler slot". */
        if (opc == 0x5A)
        {
            const uint32_t op = ilen >= 3 && (tok & 0x80000000u) == 0 ? p[i + 1] : 0;
            const uint32_t reg = op ? p[i + 2] : 16;
            if (((op >> 12) & 0xFF) == 6 && ((op >> 20) & 3) == 1 && (op & 0x80000000u) == 0 &&
                reg < 16)
                out.smp |= 1u << reg;
            else
                out.smp = 0xFFFFu;
        }
        if (isCb || isRes || isUav)
        {
            uint32_t j = i + 1;
            uint32_t t = tok;
            while ((t & 0x80000000u) != 0 && j < i + ilen)   /* extended opcodes */
                t = p[j++];
            if (j >= i + ilen)
                return false;

            const uint32_t op = p[j++];
            const uint32_t type = (op >> 12) & 0xFF;
            const uint32_t idxDim = (op >> 20) & 3;
            const uint32_t rep0 = (op >> 22) & 7;
            if ((op & 0x80000000u) != 0)
                ++j;                                          /* extended operand */
            if (idxDim < 1 || rep0 != 0 || j >= i + ilen)
                return false;

            const uint32_t reg = p[j];
            if (isCb)
            {
                if (type != 8 || reg >= 14)
                    return false;
                out.cb |= 1u << reg;
            }
            else if (isRes)
            {
                if (type != 7 || reg >= 128)
                    return false;
                out.t[reg >> 6] |= 1ull << (reg & 63);
            }
            else
            {
                if (type != 30 || reg >= 32)
                    return false;
                if (reg >= kStereoOutSlots)
                    out.flags |= DECL_UAV_HIGH;
                out.uav |= 1u << reg;
            }
        }
        i += ilen;
    }
    return true;
}

bool parse_decl(const void* code, size_t len, ShaderDecl& out)
{
    memset(&out, 0, sizeof(out));
    const uint8_t* b = static_cast<const uint8_t*>(code);
    if (b == nullptr || len < 32 || memcmp(b, "DXBC", 4) != 0)
        return false;

    const uint32_t nChunks = rd32(b + 28);
    if (32ull + 4ull * nChunks > len)
        return false;

    for (uint32_t k = 0; k < nChunks; ++k)
    {
        const uint32_t off = rd32(b + 32 + 4 * k);
        if (off + 8ull > len)
            continue;
        const uint32_t size = rd32(b + off + 4);
        if (off + 8ull + size > len)
            continue;
        if (memcmp(b + off, "SHEX", 4) == 0 || memcmp(b + off, "SHDR", 4) == 0)
        {
            if (!parse_program(reinterpret_cast<const uint32_t*>(b + off + 8), size / 4, out))
                return false;
            out.flags |= DECL_KNOWN;
            return true;
        }
    }
    return false;
}

/* The reflection chunk's view of the same thing - used only to check the parse
   above against, on the first few hundred shaders, and say so in the log. */
using PFN_D3DReflect = HRESULT(WINAPI*)(LPCVOID, SIZE_T, REFIID, void**);

bool reflect_decl(const void* code, size_t len, ShaderDecl& out)
{
    static PFN_D3DReflect fn = [] {
        HMODULE m = LoadLibraryW(L"d3dcompiler_47.dll");
        return m ? reinterpret_cast<PFN_D3DReflect>(GetProcAddress(m, "D3DReflect")) : nullptr;
    }();
    if (fn == nullptr)
        return false;

    ID3D11ShaderReflection* r = nullptr;
    if (FAILED(fn(code, len, kIidReflect, reinterpret_cast<void**>(&r))) || r == nullptr)
        return false;

    memset(&out, 0, sizeof(out));
    D3D11_SHADER_DESC sd = {};
    bool ok = SUCCEEDED(r->GetDesc(&sd));
    for (UINT i = 0; ok && i < sd.BoundResources; ++i)
    {
        D3D11_SHADER_INPUT_BIND_DESC bd = {};
        if (FAILED(r->GetResourceBindingDesc(i, &bd)))
            continue;
        const UINT count = bd.BindCount ? bd.BindCount : 1;
        for (UINT k = 0; k < count; ++k)
        {
            const UINT slot = bd.BindPoint + k;
            switch (bd.Type)
            {
            case D3D_SIT_CBUFFER:
                if (slot < 14) out.cb |= 1u << slot;
                break;
            case D3D_SIT_SAMPLER:
                break;
            case D3D_SIT_TBUFFER:
            case D3D_SIT_TEXTURE:
            case D3D_SIT_STRUCTURED:
            case D3D_SIT_BYTEADDRESS:
                if (slot < 128) out.t[slot >> 6] |= 1ull << (slot & 63);
                break;
            default:
                if (slot < 32) out.uav |= 1u << slot;
                break;
            }
        }
    }
    r->Release();
    return ok;
}

/* THE TERRAIN'S VIRTUAL TEXTURE IS ONE CACHE, NOT A VIEW (TEST 288).
 *
   Campaign map, native stereo: "only terrain is missing [in the right eye],
   bright void, no geometry", DLSS on or off. Frame map 20260927_012018 caught
   eye 1's own terrain draw (#017133): every input the original's, except t47,
   vt_translation_texture - the page table - swapped for its twin. The caches it
   indexes (t44-t46) stayed shared; the CPU refills them from eye 0's feedback and
   rewrites the page table to match, rarely (no write in 8 captured frames). A
   twin of the table - per-eye since TEST 182's false positive, the passes that
   update it bind the camera - goes stale in between and points eye 1 into the
   wrong tiles.
 *
   Nothing in a vt_* texture depends on the eye, so those slots are read from the
   original by both eyes, found by their names in the reflection chunk.
   stereo_vt_shared = 0 restores the swap. */
void mark_shared_slots(const void* code, size_t len, ShaderDecl& out)
{
    static PFN_D3DReflect fn = [] {
        HMODULE m = LoadLibraryW(L"d3dcompiler_47.dll");
        return m ? reinterpret_cast<PFN_D3DReflect>(GetProcAddress(m, "D3DReflect")) : nullptr;
    }();
    if (fn == nullptr)
        return;

    ID3D11ShaderReflection* r = nullptr;
    if (FAILED(fn(code, len, kIidReflect, reinterpret_cast<void**>(&r))) || r == nullptr)
        return;

    D3D11_SHADER_DESC sd = {};
    if (SUCCEEDED(r->GetDesc(&sd)))
    {
        for (UINT i = 0; i < sd.BoundResources; ++i)
        {
            D3D11_SHADER_INPUT_BIND_DESC bd = {};
            if (FAILED(r->GetResourceBindingDesc(i, &bd)) || bd.Type != D3D_SIT_TEXTURE ||
                bd.Name == nullptr || strncmp(bd.Name, "vt_", 3) != 0)
                continue;
            const UINT count = bd.BindCount ? bd.BindCount : 1;
            for (UINT k = 0; k < count; ++k)
            {
                const UINT slot = bd.BindPoint + k;
                if (slot < 128)
                    out.shared[slot >> 6] |= 1ull << (slot & 63);
            }
        }
    }
    r->Release();
}

bool decl_of(ID3D11DeviceChild* sh, ShaderDecl& d)
{
    UINT size = sizeof(d);
    if (FAILED(sh->GetPrivateData(kShaderDecl, &size, &d)) || size != sizeof(d) ||
        (d.flags & DECL_KNOWN) == 0)
        return false;
    return true;
}

/* TEST 1267: the sun shafts (system_postfx_sunshafts*.rs) are screen-space and
   fade as the sun's screen position leaves the screen - in a focus view, zoomed,
   it leaves k times sooner and the box loses its shafts. So focus views skip
   the mask and rays passes and take the parent eye's blurred result, cropped.
   Hashes (FNV-1a of the bytecode) from every frame-map capture since 2026-10-03. */
uint32_t shaft_flag(const void* code, size_t len)
{
    static const bool on = config_bool("quad_shafts_from_eye", true);
    if (!on)
        return 0;
    uint64_t h = 1469598103934665603ull;
    const uint8_t* p = static_cast<const uint8_t*>(code);
    for (size_t i = 0; i < len; ++i)
        h = (h ^ p[i]) * 1099511628211ull;
    uint32_t f = 0;
    const char* what = "sun shaft";
    if (h == 0x7d2a4b4de06b204bull || h == 0x9674ddf68a75e648ull)   /* half-res mask, rays */
        f = DECL_SHAFT_SKIP;
    else if (h == 0x107a5636c31d3fa6ull)                            /* tangent blur: the result */
        f = DECL_SHAFT_CROP;
    /* TEST 1293: bloom is a mip chain of the image, so its glow is a fraction of
       the SCREEN - k times tighter in a focus view. Same treatment: threshold,
       first down and down (system_postfx_bloom_*; only ever used by bloom in three
       captures) skipped, every up step cropped from the parent's - the last one
       is the full-size bloom the combine reads. The up-first pass (1d657bc1...)
       is a generic copy used elsewhere, so it runs; what it writes is unread. */
    else if (h == 0x6e79f599e68f65eaull || h == 0x1b3a2b4a8fdbd6b3ull || h == 0x6a0aafa40227667eull)
    {
        f = DECL_SHAFT_SKIP;
        what = "bloom";
    }
    else if (h == 0x392e9716f7c43811ull)
    {
        f = DECL_SHAFT_CROP;
        what = "bloom";
    }
    if (f != 0)
        BVR_INFO("Quad views (TEST 1267/1293): %s shader %016llx tagged (%s) - focus views take "
                 "their eye's.", what, static_cast<unsigned long long>(h),
                 f == DECL_SHAFT_CROP ? "crop" : "skip");
    return f;
}

/* The bound pixel shader's sun shaft role: 0, 1 skip, 2 crop. */
uint8_t shaft_of_ps(ID3D11DeviceChild* ps)   /* TEST 1341: the shadow path's, no Get */
{
    ShaderDecl d;
    if (ps == nullptr || !decl_of(ps, d))
        return 0;
    return (d.flags & DECL_SHAFT_CROP) ? 2 : ((d.flags & DECL_SHAFT_SKIP) ? 1 : 0);
}

/* TEST 1352: the bound compute shader's map terrain role: 0, 1 a pass, 2 the last. */
uint8_t terrain_of(ID3D11DeviceContext* c)
{
    ID3D11ComputeShader* cs = nullptr;
    c->CSGetShader(&cs, nullptr, nullptr);
    if (cs == nullptr)
        return 0;
    ShaderDecl d;
    uint8_t r = 0;
    if (decl_of(cs, d))
        r = (d.flags & DECL_TERRAIN_LAST) ? 2 : ((d.flags & DECL_TERRAIN) ? 1 : 0);
    cs->Release();
    return r;
}

/* TEST 1352: per focus view, every buffer the terrain passes wrote this frame
   (its twin <- its eye's), copied once at the last pass. Render thread. */
void copy_raw(ID3D11DeviceContext* ctx, ID3D11Resource* dst, ID3D11Resource* src);
struct TerrainCopy { ID3D11Resource* dst; ID3D11Resource* src; };
TerrainCopy g_terrCopy[kStereoMaxViews + 1][8] = {};
int         g_nTerrCopy[kStereoMaxViews + 1] = {};

void terrain_take(ID3D11DeviceContext* c, int view, ID3D11UnorderedAccessView* const* dst,
                  ID3D11UnorderedAccessView* const* src, bool last)
{
    for (int i = 0; i < kStereoOutSlots; ++i)
    {
        if (dst[i] == nullptr || src[i] == nullptr)
            continue;
        ID3D11Resource* d = nullptr;
        ID3D11Resource* s = nullptr;
        dst[i]->GetResource(&d);
        src[i]->GetResource(&s);
        bool have = d == s;
        for (int k = 0; !have && k < g_nTerrCopy[view]; ++k)
            have = g_terrCopy[view][k].dst == d;
        if (!have && g_nTerrCopy[view] < 8)
        {
            g_terrCopy[view][g_nTerrCopy[view]++] = { d, s };   /* the refs move in */
            d = s = nullptr;
        }
        if (d) d->Release();
        if (s) s->Release();
    }
    if (!last)
        return;
    for (int k = 0; k < g_nTerrCopy[view]; ++k)
    {
        TerrainCopy& t = g_terrCopy[view][k];
        copy_raw(c, t.dst, t.src);
        t.dst->Release();
        t.src->Release();
        t = {};
    }
    static bool said = false;
    if (!said && g_nTerrCopy[view] > 0)
    {
        said = true;
        BVR_INFO("Quad views (TEST 1352): view %d took its eye's map terrain (%d buffer(s)) instead "
                 "of refining its own.", view, g_nTerrCopy[view]);
    }
    g_nTerrCopy[view] = 0;
}

/* A frame that ended between the terrain passes: nothing half-copied carries over. */
void terrain_drop()
{
    for (int v = 0; v <= kStereoMaxViews; ++v)
    {
        for (int k = 0; k < g_nTerrCopy[v]; ++k)
        {
            g_terrCopy[v][k].dst->Release();
            g_terrCopy[v][k].src->Release();
            g_terrCopy[v][k] = {};
        }
        g_nTerrCopy[v] = 0;
    }
}

uint8_t shaft_of(ID3D11DeviceContext* c)
{
    ID3D11PixelShader* ps = nullptr;
    c->PSGetShader(&ps, nullptr, nullptr);
    const uint8_t s = shaft_of_ps(ps);
    if (ps) ps->Release();
    return s;
}

/* TEST 1290: the engine's ambient occlusion (system_postfx_sao.rsh, SMALL_RADIUS
   compute variant) sizes its sample disk in PIXELS: ssDiskRadius = -500 * r / z,
   the 500 a shader literal ("resolution dependent", says its own comment),
   folded with r = 4.4 cm into `div r0.x, l(-22.0), r3.z`. A quad outer view has
   a fraction of the pixels, so the same disk covers that much more world, most
   taps land outside r and the AO all but vanishes; a focus view is zoomed and
   keeps it. Each view gets a copy with the literal scaled to its own pixel
   density against a full eye - the look with quad views off.
   The copy needs the DXBC checksum redone (MD5 with DXBC's own padding); it is
   checked against the engine's original before anything is made. */
/* TEST 1295: and the LARGE_RADIUS variant (r = 1.2 m, `l(-600.0)`), which the
   engine runs too - the metre-scale darkening by walls, doors and bodies. */
struct SaoSrc
{
    uint64_t hash;                 /* FNV-1a, frame maps 2026-10-12 / 2026-11-10 */
    uint32_t literal;
    float    value;
    const char* name;
    std::vector<uint8_t> code;
    size_t   at;
    ID3D11Device* dev;
};
SaoSrc g_sao[2] = {
    { 0x5b9a7b27da9266c4ull, 0xC1B00000u, -22.0f, "small", {}, 0, nullptr },
    { 0x5ccabbfa8fdd252cull, 0xC4160000u, -600.0f, "large", {}, 0, nullptr } };
SRWLOCK g_saoLock = SRWLOCK_INIT;
struct SaoVar { int key; ID3D11ComputeShader* cs; };
SaoVar g_saoVar[64] = {};
int    g_saoN = 0;

void md5_block(uint32_t s[4], const uint8_t* blk)
{
    static const uint32_t K[64] = {
        0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
        0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
        0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
        0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed, 0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
        0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
        0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
        0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
        0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391 };
    static const uint8_t R[16] = { 7, 12, 17, 22, 5, 9, 14, 20, 4, 11, 16, 23, 6, 10, 15, 21 };
    uint32_t m[16];
    memcpy(m, blk, 64);
    uint32_t a = s[0], b = s[1], c = s[2], d = s[3];
    for (int i = 0; i < 64; ++i)
    {
        uint32_t f;
        int g;
        if (i < 16)      { f = (b & c) | (~b & d); g = i; }
        else if (i < 32) { f = (d & b) | (~d & c); g = (5 * i + 1) & 15; }
        else if (i < 48) { f = b ^ c ^ d;          g = (3 * i + 5) & 15; }
        else             { f = c ^ (b | ~d);       g = (7 * i) & 15; }
        f += a + K[i] + m[g];
        a = d; d = c; c = b;
        b += _rotl(f, R[(i >> 4) * 4 + (i & 3)]);
    }
    s[0] += a; s[1] += b; s[2] += c; s[3] += d;
}

/* The 16 bytes at +4 of a DXBC container: MD5 of everything from +20, with the
   bit count at the FRONT of the last block and (bits >> 2) | 1 at its end. */
void dxbc_checksum(const uint8_t* code, size_t len, uint32_t out[4])
{
    const uint8_t* p = code + 20;
    const size_t n = len - 20;
    uint32_t s[4] = { 0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476 };
    const size_t full = n & ~size_t(63);
    for (size_t i = 0; i < full; i += 64)
        md5_block(s, p + i);
    const size_t rem = n - full;
    const uint32_t bits = static_cast<uint32_t>(n * 8);
    const uint32_t tail = (bits >> 2) | 1;
    uint8_t blk[64] = {};
    if (rem >= 56)
    {
        memcpy(blk, p + full, rem);
        blk[rem] = 0x80;
        md5_block(s, blk);
        memset(blk, 0, 64);
        memcpy(blk, &bits, 4);
    }
    else
    {
        memcpy(blk, &bits, 4);
        memcpy(blk + 4, p + full, rem);
        blk[4 + rem] = 0x80;
    }
    memcpy(blk + 60, &tail, 4);
    md5_block(s, blk);
    memcpy(out, s, 16);
}

/* At creation: is this an AO shader, and can it be patched. 0 no, 1 small, 2 large. */
int sao_note(ID3D11DeviceChild* shader, const void* code, size_t len)
{
    static const bool on = config_bool("quad_sao_match", true);
    if (!on || len < 64)
        return 0;
    const uint8_t* b = static_cast<const uint8_t*>(code);
    uint64_t h = 1469598103934665603ull;
    for (size_t i = 0; i < len; ++i)
        h = (h ^ b[i]) * 1099511628211ull;
    int src = -1;
    for (int i = 0; i < 2; ++i)
        if (h == g_sao[i].hash)
            src = i;
    if (src < 0)
        return 0;
    SaoSrc& S = g_sao[src];

    uint32_t sum[4];
    dxbc_checksum(b, len, sum);
    if (memcmp(sum, b + 4, 16) != 0)
    {
        BVR_WARN("Quad views (TEST 1290): %s AO shader found, but its checksum does not "
                 "recompute - its per-view AO left off.", S.name);
        return 0;
    }
    size_t at = 0;
    int hits = 0;
    for (size_t i = 32; i + 4 <= len; i += 4)
    {
        uint32_t w;
        memcpy(&w, b + i, 4);
        if (w == S.literal) { at = i; ++hits; }
    }
    if (hits != 1)
    {
        BVR_WARN("Quad views (TEST 1290): %s AO shader has %d copies of its disk literal, "
                 "not 1 - its per-view AO left off.", S.name, hits);
        return 0;
    }
    ID3D11Device* dev = nullptr;
    shader->GetDevice(&dev);
    AcquireSRWLockExclusive(&g_saoLock);
    if (S.dev == nullptr)             /* the first one; held for the process */
    {
        S.code.assign(b, b + len);
        S.at = at;
        S.dev = dev;
        dev = nullptr;
    }
    ReleaseSRWLockExclusive(&g_saoLock);
    if (dev) dev->Release();
    BVR_INFO("Quad views (TEST 1290/1295): %s AO shader %016llx tagged (checksum recomputes); "
             "each view gets its own AO radius.", S.name, static_cast<unsigned long long>(h));
    return src + 1;
}

/* The AO shader with its disk scaled by f, made once per 1/100th. */
ID3D11ComputeShader* sao_variant(int src, float f)
{
    const int pct = static_cast<int>(f * 100.0f + 0.5f);
    const int key = pct * 2 + src;
    SaoSrc& S = g_sao[src];
    ID3D11ComputeShader* cs = nullptr;
    bool found = false;
    AcquireSRWLockExclusive(&g_saoLock);
    for (int i = 0; i < g_saoN && !found; ++i)
        if (g_saoVar[i].key == key) { cs = g_saoVar[i].cs; found = true; }
    if (!found && S.dev != nullptr && g_saoN < 64)   /* ponytail: 32 sizes a session each, then the engine's own AO */
    {
        std::vector<uint8_t> code = S.code;
        const float v = S.value * (pct / 100.0f);
        memcpy(code.data() + S.at, &v, 4);
        dxbc_checksum(code.data(), code.size(), reinterpret_cast<uint32_t*>(code.data() + 4));
        if (FAILED(S.dev->CreateComputeShader(code.data(), code.size(), nullptr, &cs)))
            cs = nullptr;
        g_saoVar[g_saoN++] = { key, cs };
        if (cs != nullptr)
        {
            ShaderDecl d;
            if (!decl_of(cs, d))
                stereo_note_shader(cs, code.data(), code.size());
            BVR_INFO("Quad views (TEST 1290): %s AO radius x%.2f made.", S.name, pct / 100.0f);
        }
        else
            BVR_WARN("Quad views (TEST 1290): %s AO radius x%.2f refused by the device.", S.name, pct / 100.0f);
    }
    ReleaseSRWLockExclusive(&g_saoLock);
    return cs;
}

/* The bound compute shader, held, if it is the AO one. */
ID3D11ComputeShader* sao_bound(ID3D11DeviceContext* c, uint8_t* src)
{
    ID3D11ComputeShader* cs = nullptr;
    c->CSGetShader(&cs, nullptr, nullptr);
    if (cs == nullptr)
        return nullptr;
    ShaderDecl d;
    if (decl_of(cs, d) && (d.flags & (DECL_SAO | DECL_SAO_L)) != 0)
    {
        *src = (d.flags & DECL_SAO_L) != 0 ? 1 : 0;
        return cs;
    }
    cs->Release();
    return nullptr;
}

/* TEST 1350: THE OUTER'S AO = THE BOX'S AO, AT LOWER RES.
   1290 matched the disk's world size, but on the outer's coarse grid (AO runs at
   half the view's render size) the taps snap to the same one or two pixels and
   the 4x4 spin pattern is 1/box bigger in the world: AO sits in other places, at
   another strength (and with it ambient + reflections), and swims as the head
   turns. This CS is the engine's small/large SAO (system_postfx_sao.rsh, written
   from its disassembly - same bindings, constants, falloff, response) evaluated
   at SUB x SUB points on the BOX's pixel grid inside each outer AO pixel: the box
   pixel's disk, truncation and spin, then averaged = the box's AO downsampled.
   The sub-point sits on the texel's plane (G-buffer normal at its own full-res
   texel); taps rebuild at the texel they read, as the engine does. */
const char* kSaoSsHlsl = R"(
cbuffer CB0 : register(b0) { float4 cb0[85]; };
cbuffer CB2 : register(b2) { float4 cb2[16]; };
SamplerState s1 : register(s1);
Texture2D<float4> t1 : register(t1);
Texture2D<float4> t2 : register(t2);
#if LARGE
Texture2D<float4> t3 : register(t3);
#endif
Texture2D<uint4> t33 : register(t33);
RWTexture2D<float4> u0 : register(u0);

float lin_at(float2 p, float lvl) { return cb0[83].z / (t2.SampleLevel(s1, p * cb2[0].zw * 2.0 + cb2[0].zw, lvl).r + cb0[83].y); }
float3 dir_at(float2 p) { return float3(cb2[15].xy * 2.0 * p + cb2[15].zw, -1.0); }
float3 normal_at(int2 q)
{
    float2 f = t1.Load(int3(q, 0)).xy * 3.5554 - 1.7777;
    float d = 2.0 / (dot(f, f) + 1.0);
    return normalize(float3(f * d, d - 1.0));
}

[numthreads(8, 8, 1)]
void cs(uint3 id : SV_DispatchThreadID)
{
    const float2 hp = cb2[0].xy;
    const float2 P = float2(id.xy);
    const float2 Pc = min(P, float2(uint2(1.0 / (hp + hp)) - 1));
    const uint m = t33.Load(int3(int2((Pc * (hp + hp) + hp) * cb0[84].zw), 0)).y & 15;
    const float z0 = lin_at(P, 0);
    const float key = saturate(z0 * 0.003333);
    const float kt = floor(key * 256.0);
    const float2 pd = float2(kt * 0.00390625, key * 256.0 - kt);
    if (m == 10) { u0[id.xy] = float4(1, 0, pd); return; }
    const bool veg = m == 6 || m == 7 || m == 8 || m == 9;
#if !LARGE
    if (veg) { u0[id.xy] = float4(1, 1, pd); return; }
#endif
    const float rv = DISKV / z0;            /* the box's disk, in box pixels */
    if (rv <= 1.0) { u0[id.xy] = float4(1, pd, 1); return; }
#if LARGE
    const float inten = veg ? 0.75 : 1.5;
    const float vis0 = t3.Load(int3(id.xy, 0)).r;
#endif
    const float3 C0 = dir_at(P) * z0;
    float acc = 0.0;
    [loop] for (int j = 0; j < SUB; ++j)
    [loop] for (int i = 0; i < SUB; ++i)
    {
        const float2 Pf = P + (float2(i, j) + 0.5) / SUB - 0.5;
        const float3 n = normal_at(int2(floor(Pf * 2.0 + (SUB > 1 ? 1.0 : 0.0))));   /* SUB 1 = the engine's 2P */
        const float3 d = dir_at(Pf);
        const float dn = dot(n, d);
        float t = abs(dn) > 1e-4 ? dot(n, C0) / dn : z0;
        t = (t > 0.8 * z0 && t < 1.25 * z0) ? t : z0;
        const float3 C = d * t;
        const int2 V = int2(floor(Pf * KD));
        const float spin = 6.283185 * ((((V.x + V.y) & 3) << 2 | (V.x & 3)) * 0.0625 + cb2[10].z);
        const float nzf = (max(n.z * 1.5, 0.0) - 1.0) * 0.35 + 1.0;
        float sum = 0.0;
        [loop] for (int k = 0; k < 6; ++k)
        {
            float sn, cs_;
            sincos(k * 5.233334 + spin, sn, cs_);
            const float r = max(rv * k * 0.166667, 0.75);
            const float2 q = Pf + float2(int2(r * float2(cs_, sn))) / KD;   /* box-pixel truncation */
            const float2 Pt = floor(q + 0.5);
            const float lvl = clamp(floor(log2(max(r / KD, 1e-3))) - 4.0, 0.0, 5.0);
            const float zq = lin_at(Pt, lvl);
            const float3 v = dir_at(Pt) * zq - C;
            const float vv = dot(v, v);
            sum += max((dot(v, n) - BIASV) * rsqrt(vv + 0.001), 0.0) * max(1.0 - vv * INVR2, 0.0) * nzf;
        }
#if LARGE
        acc += pow(max(1.0 - sqrt(sum * 0.166667), 0.0), inten);
#else
        acc += max(1.0 - pow(sum * 0.166667, 0.04), 0.0);
#endif
    }
    float vis = acc / (SUB * SUB);
#if LARGE
    vis *= vis0;
#endif
    u0[id.xy] = float4(vis, pd, 1);
}
)";

struct SaoSsVar { int key; ID3D11ComputeShader* cs; };
SaoSsVar g_saoSs[32] = {};
int      g_saoSsN = 0;
bool     g_saoSsDead = false;   /* a compile failed: the 1290 path from then on */

/* The supersampled AO for an outer view of disk scale f with the box k times
   denser; nullptr = use 1290's. Render thread (stereo_begin / stereo_bind). */
ID3D11ComputeShader* sao_ss_variant(int src, float f, float k)
{
    static const bool on = config_bool("quad_ao_ss", true);
    static const int subMax = std::clamp(static_cast<int>(config_float("quad_ao_ss_max", 3.0f)), 1, 4);
    if (!on || g_saoSsDead || k < 1.05f || g_sao[src].dev == nullptr)
        return nullptr;
    const int pct = static_cast<int>(f * 100.0f + 0.5f);
    const int kq = static_cast<int>(k * 20.0f + 0.5f);   /* 0.05 steps */
    const int key = (pct * 1000 + kq) * 2 + src;
    for (int i = 0; i < g_saoSsN; ++i)
        if (g_saoSs[i].key == key)
            return g_saoSs[i].cs;
    if (g_saoSsN >= 32)
        return nullptr;               /* ponytail: 32 box/res pairs a session, then 1290's */
    const float kk = kq / 20.0f;
    const int sub = std::clamp(static_cast<int>(ceilf(kk - 0.2f)), 1, subMax);
    char diskv[32], kd[32], subs[8], bias[16], invr2[16];
    snprintf(diskv, sizeof diskv, "%.6f", -g_sao[src].value * (pct / 100.0f) * kk);
    snprintf(kd, sizeof kd, "%.4f", kk);
    snprintf(subs, sizeof subs, "%d", sub);
    snprintf(bias, sizeof bias, "%s", src ? "0.1" : "0.0105");
    snprintf(invr2, sizeof invr2, "%s", src ? "0.694444" : "516.528931");
    const D3D_SHADER_MACRO defs[] = { { "LARGE", src ? "1" : "0" }, { "DISKV", diskv }, { "KD", kd },
                                      { "SUB", subs }, { "BIASV", bias }, { "INVR2", invr2 }, { nullptr, nullptr } };
    ID3DBlob* b = nullptr;
    ID3DBlob* err = nullptr;
    ID3D11ComputeShader* cs = nullptr;
    if (SUCCEEDED(D3DCompile(kSaoSsHlsl, strlen(kSaoSsHlsl), "bvr_sao_ss", defs, nullptr, "cs", "cs_5_0",
                             D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &b, &err)) &&
        SUCCEEDED(g_sao[src].dev->CreateComputeShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &cs)))
    {
        ShaderDecl d;
        if (!decl_of(cs, d))
            stereo_note_shader(cs, b->GetBufferPointer(), b->GetBufferSize());
        BVR_INFO("Quad views (TEST 1350): %s AO for the outer made - box grid x%.2f, %dx%d points a "
                 "pixel, disk x%.2f.", g_sao[src].name, kk, sub, sub, pct / 100.0f * kk);
    }
    else
    {
        g_saoSsDead = true;
        BVR_WARN("Quad views (TEST 1350): supersampled AO failed (%s) - TEST 1290's AO instead.",
                 err ? static_cast<const char*>(err->GetBufferPointer()) : "device refused it");
        if (cs) { cs->Release(); cs = nullptr; }
    }
    if (err) err->Release();
    if (b) b->Release();
    if (!g_saoSsDead)
        g_saoSs[g_saoSsN++] = { key, cs };
    return cs;
}

/* View v's AO disk: its pixels per unit tangent against a full eye. Returns the
   shader to bind, or nullptr to keep the engine's. */
ID3D11ComputeShader* sao_for_view(int src, int view)
{
    const ViewDef& vd = g_vdef[view];
    const float f = xr_quad_outer_scale() * (vd.zoom ? vd.kx : 1.0f);
    if (!vd.zoom && g_vdef[2].zoom)   /* TEST 1350: an outer view, the box k = focus zoom */
        if (ID3D11ComputeShader* ss = sao_ss_variant(src, f, g_vdef[2].kx))
            return ss;
    if (f > 0.995f && f < 1.005f)
        return nullptr;
    return sao_variant(src, f);
}

/* TEST 1320: ONE AO PER EYE. Even with the disk matched (1290), the engine's AO
   is a pixel-grid effect: taps truncated to whole pixels, a 4x4-pixel spin
   pattern, a near-binary response, pixel-wide blurs. At the box's density it
   lands in other places and at another strength than in the outer, and moves
   whenever the box is resized. So the focus views do not make AO at all: at the
   chain's last pass (the full-res upsample, CS 8610f30d575396a0) a focus view's
   AO is its eye's outer AO, resampled depth-aware (quad_ao_resample) - the
   same AO on both sides of the box edge, at any box size. The chain before it
   (small, large, blur x/y, temporal) is skipped there: two AO chains fewer. */
uint32_t ao_chain_flag(const void* code, size_t len)
{
    /* Default OFF since 2026-11-15: the owner saw the outer's AO swim with head
       movement inside the box too, and the box's AO softer than the edge's. The
       AO chain is ~0.1 ms a view - sharing saved nothing measurable. */
    static const bool on = config_bool("quad_ao_share", false);
    if (!on || (len != 3244 && len != 3176 && len != 3156 && len != 1628))
        return 0;
    const uint8_t* b = static_cast<const uint8_t*>(code);
    uint64_t h = 1469598103934665603ull;
    for (size_t i = 0; i < len; ++i)
        h = (h ^ b[i]) * 1099511628211ull;
    if (h == 0x8610f30d575396a0ull)
    {
        BVR_INFO("Quad views (TEST 1320): AO upsample shader tagged - focus views take "
                 "their eye's AO.");
        return DECL_AO_UP;
    }
    if (h == 0xe2ef774bcfe8dcaeull || h == 0xcb69445193ef74c6ull || h == 0x7507ba1c14a4a8f8ull)
        return DECL_AO_CHAIN;    /* blur x, blur y, temporal (frame map 2026-11-10) */
    return 0;
}

/* The bound compute shader's AO role: 0 none, 1 a pass before the upsample, 2 the upsample. */
uint8_t ao_share_role(ID3D11DeviceContext* c)
{
    static std::atomic<bool> s_up{ false };   /* the chain is skipped only once the upsample is known */
    ID3D11ComputeShader* cs = nullptr;
    c->CSGetShader(&cs, nullptr, nullptr);
    if (cs == nullptr)
        return 0;
    ShaderDecl d;
    uint8_t role = 0;
    if (decl_of(cs, d))
    {
        if ((d.flags & DECL_AO_UP) != 0)
        {
            ID3D11Device* dev = nullptr;
            c->GetDevice(&dev);
            if (dev != nullptr && quad_ao_ready(dev))
            {
                role = 2;
                s_up.store(true, std::memory_order_relaxed);
            }
            if (dev) dev->Release();
        }
        else if ((d.flags & (DECL_AO_CHAIN | DECL_SAO | DECL_SAO_L)) != 0 &&
                 s_up.load(std::memory_order_relaxed))
            role = 1;
    }
    cs->Release();
    return role;
}

/* Focus view `view`'s AO upsample: its eye's finished AO, resampled. Called with
   the view's UAVs and swaps bound. */
void ao_from_parent(ID3D11DeviceContext* c, const StereoOp& op, int view)
{
    const ViewDef& vd = g_vdef[view];
    ID3D11UnorderedAccessView* dst = op.more[view - 2].tuav[0];
    ID3D11UnorderedAccessView* par = vd.parent == 0 ? op.uav[0] : op.tuav[0];
    if (dst == nullptr || par == nullptr)
        return;
    ID3D11ShaderResourceView* pz = nullptr;   /* the depth (t1): the parent's and the view's */
    ID3D11ShaderResourceView* bz = nullptr;
    for (int i = 0; i < op.nSwap; ++i)
    {
        const StereoSwap& s = op.swap[i];
        if (s.isSrv && s.stage == 5 && s.slot == 1)
        {
            pz = static_cast<ID3D11ShaderResourceView*>(vd.parent == 0 ? s.orig : s.twin);
            bz = static_cast<ID3D11ShaderResourceView*>(op.more[view - 2].twin[i]);
        }
    }
    ID3D11ShaderResourceView* shared = nullptr;
    if (pz == nullptr || bz == nullptr)
    {
        c->CSGetShaderResources(1, 1, &shared);   /* not per view: one depth serves both */
        pz = bz = shared;
    }
    ID3D11Resource* pr = nullptr;
    par->GetResource(&pr);
    const float ex = zoom_o(vd.kx, vd.ox, g_zoomJx), ey = zoom_o(vd.ky, vd.oy, g_zoomJy);
    if (pr != nullptr && pz != nullptr)
        quad_ao_resample(c, dst, pr, pz, bz, vd.kx, vd.ky, ex, ey, view);
    if (pr) pr->Release();
    if (shared) shared->Release();
}

/* TEST 1312: CONTACT SHADOWS OFF IN THE OUTER VIEWS. The sun shadow mask pass
   (system_postfx_shadow_combine, PS 6e2685723ca80ab4) adds screen-space contact
   shadows within 5 m of the camera, on everything but grass, flora and terrain:
   a 2.5 cm march toward the sun, its start pushed ONE PIXEL out. In the quad
   outer a pixel is 1/quad_scale wider, so on curved surfaces (armour, horses,
   the player's own body) the march hits the surface itself - dark outside the
   box, sunlit inside. The outer views get a copy with the 5 m gate
   (`lt r0.w, l(5.0), r0.w`, the only 5.0 literal) at 0: contact shadows off. */
struct ContactSrc
{
    std::vector<uint8_t> code;        /* patched, checksum redone */
    ID3D11Device*      dev = nullptr; /* held */
    ID3D11PixelShader* orig = nullptr;   /* the engine's, held; set last = ready */
    ID3D11PixelShader* off = nullptr;
    bool               tried = false;
};
ContactSrc g_contact;

void contact_note(ID3D11DeviceChild* shader, const void* code, size_t len)
{
    /* Default OFF since 2026-11-14: the owner's outer then had no shadows between
       the fingers - at hand range the 2.5 cm march spans many outer pixels and works. */
    static const bool on = config_bool("quad_outer_contact_off", false);
    if (!on || len != 42652 || g_contact.orig != nullptr)   /* its size in the frame maps: skips hashing the rest */
        return;
    const uint8_t* b = static_cast<const uint8_t*>(code);
    uint64_t h = 1469598103934665603ull;
    for (size_t i = 0; i < len; ++i)
        h = (h ^ b[i]) * 1099511628211ull;
    if (h != 0x6e2685723ca80ab4ull)
        return;
    uint32_t sum[4];
    dxbc_checksum(b, len, sum);
    size_t at = 0;
    int hits = 0;
    for (size_t i = 32; i + 4 <= len; i += 4)
    {
        uint32_t w;
        memcpy(&w, b + i, 4);
        if (w == 0x40A00000u) { at = i; ++hits; }   /* 5.0f */
    }
    if (memcmp(sum, b + 4, 16) != 0 || hits != 1)
    {
        BVR_WARN("Quad views (TEST 1312): shadow mask shader found, but %s - contact shadows "
                 "stay on in the outer.", hits != 1 ? "its 5 m gate is not a single literal"
                                                    : "its checksum does not recompute");
        return;
    }
    ID3D11PixelShader* ps = nullptr;
    if (FAILED(shader->QueryInterface(__uuidof(ID3D11PixelShader), reinterpret_cast<void**>(&ps))))
        return;
    g_contact.code.assign(b, b + len);
    const float zero = 0.0f;
    memcpy(g_contact.code.data() + at, &zero, 4);
    dxbc_checksum(g_contact.code.data(), len, reinterpret_cast<uint32_t*>(g_contact.code.data() + 4));
    shader->GetDevice(&g_contact.dev);
    g_contact.orig = ps;
    BVR_INFO("Quad views (TEST 1312): shadow mask shader %016llx tagged; the outer views get "
             "it without contact shadows.", static_cast<unsigned long long>(h));
}

/* The outer copy, made on first use (render thread); null = keep the engine's. */
ID3D11PixelShader* contact_off()
{
    if (g_contact.off == nullptr && !g_contact.tried && g_contact.dev != nullptr)
    {
        g_contact.tried = true;
        if (FAILED(g_contact.dev->CreatePixelShader(g_contact.code.data(), g_contact.code.size(),
                                                    nullptr, &g_contact.off)))
            g_contact.off = nullptr;
        if (g_contact.off != nullptr)
        {
            ShaderDecl d;
            if (!decl_of(g_contact.off, d))
                stereo_note_shader(g_contact.off, g_contact.code.data(), g_contact.code.size());
            BVR_INFO("Quad views (TEST 1312): outer shadow mask without contact shadows made.");
        }
        else
            BVR_WARN("Quad views (TEST 1312): the device refused the outer shadow mask copy.");
    }
    return g_contact.off;
}

/* What view `view` binds for the engine's pixel shader ps. */
ID3D11DeviceChild* contact_for_view(ID3D11DeviceChild* ps, int view)
{
    if (ps == nullptr || ps != g_contact.orig || g_vdef[view].zoom || !quad_live())
        return ps;
    ID3D11PixelShader* off = contact_off();
    return off != nullptr ? off : ps;
}

// ---------------------------------------------------------------------------
// surface state and twins - PER SUBRESOURCE (TEST 181)
//
// TEST 165 kept one state per RESOURCE. The shadow atlas is a four-slice
// Texture2DArray that the engine clears one slice at a time, and "a clear of the
// whole surface returns it to SYNC" never fired for it: no single clear covers
// all four slices. One diverged write at any moment since the mission began left
// the atlas DIVERGED for good, and every cascade draw depth-tested against it
// counted as view-dependent and ran twice. The 20:28 log re-issued 93-97% of the
// frame; the same rule replayed on that run's own capture, from clean states,
// re-issues 57.7%. The ~800 ops a frame between the two are the cascades.
//
// So the state is one bit per mip level and array slice, in D3D11CalcSubresource
// order, and every view is resolved to the subresources it covers. A resource
// with more than 64 subresources keeps one bit for the lot - TEST 165's
// behaviour, and nothing that large appears in the measured frame.
// ---------------------------------------------------------------------------

uint32_t format_bits(DXGI_FORMAT f)
{
    switch (f)
    {
    case DXGI_FORMAT_R32G32B32A32_TYPELESS: case DXGI_FORMAT_R32G32B32A32_FLOAT:
    case DXGI_FORMAT_R32G32B32A32_UINT:     case DXGI_FORMAT_R32G32B32A32_SINT:
        return 128;
    case DXGI_FORMAT_R32G32B32_TYPELESS: case DXGI_FORMAT_R32G32B32_FLOAT:
    case DXGI_FORMAT_R32G32B32_UINT:     case DXGI_FORMAT_R32G32B32_SINT:
        return 96;
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: case DXGI_FORMAT_R16G16B16A16_FLOAT:
    case DXGI_FORMAT_R16G16B16A16_UNORM:    case DXGI_FORMAT_R16G16B16A16_UINT:
    case DXGI_FORMAT_R16G16B16A16_SNORM:    case DXGI_FORMAT_R16G16B16A16_SINT:
    case DXGI_FORMAT_R32G32_TYPELESS: case DXGI_FORMAT_R32G32_FLOAT:
    case DXGI_FORMAT_R32G32_UINT:     case DXGI_FORMAT_R32G32_SINT:
    case DXGI_FORMAT_R32G8X24_TYPELESS:        case DXGI_FORMAT_D32_FLOAT_S8X24_UINT:
    case DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS: case DXGI_FORMAT_X32_TYPELESS_G8X24_UINT:
        return 64;
    case DXGI_FORMAT_R8G8_TYPELESS: case DXGI_FORMAT_R8G8_UNORM: case DXGI_FORMAT_R8G8_UINT:
    case DXGI_FORMAT_R8G8_SNORM:    case DXGI_FORMAT_R8G8_SINT:
    case DXGI_FORMAT_R16_TYPELESS:  case DXGI_FORMAT_R16_FLOAT: case DXGI_FORMAT_D16_UNORM:
    case DXGI_FORMAT_R16_UNORM:     case DXGI_FORMAT_R16_UINT:  case DXGI_FORMAT_R16_SNORM:
    case DXGI_FORMAT_R16_SINT:      case DXGI_FORMAT_B5G6R5_UNORM:
    case DXGI_FORMAT_B5G5R5A1_UNORM: case DXGI_FORMAT_B4G4R4A4_UNORM:
        return 16;
    case DXGI_FORMAT_R8_TYPELESS: case DXGI_FORMAT_R8_UNORM: case DXGI_FORMAT_R8_UINT:
    case DXGI_FORMAT_R8_SNORM:    case DXGI_FORMAT_R8_SINT:  case DXGI_FORMAT_A8_UNORM:
        return 8;
    default:
        return 32;
    }
}

/* What a twin really costs. TEST 164/165 counted every texel as 4 bytes, which
   undercounts the 64-bit depth and half-float targets that most twins are. */
uint64_t texture2d_bytes(const D3D11_TEXTURE2D_DESC& d)
{
    const uint64_t bits = format_bits(d.Format);
    const UINT mips = d.MipLevels ? d.MipLevels : 1;
    uint64_t total = 0;
    for (UINT m = 0; m < mips; ++m)
    {
        const uint64_t w = (d.Width >> m) ? (d.Width >> m) : 1;
        const uint64_t h = (d.Height >> m) ? (d.Height >> m) : 1;
        total += (w * h * bits + 7) / 8;
    }
    return total * (d.ArraySize ? d.ArraySize : 1) *
           (d.SampleDesc.Count ? d.SampleDesc.Count : 1);
}

struct ResInfo
{
    uint32_t mips;
    uint32_t slices;
    bool     collapsed;   /* more than 64 subresources: one bit stands for all */
};

bool res_info(ID3D11Resource* r, ResInfo& ri)
{
    ri.mips = 1;
    ri.slices = 1;
    ri.collapsed = false;
    if (r == nullptr)
        return false;

    D3D11_RESOURCE_DIMENSION dim = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    r->GetType(&dim);
    switch (dim)
    {
    case D3D11_RESOURCE_DIMENSION_TEXTURE2D:
    {
        ID3D11Texture2D* t = nullptr;
        if (FAILED(r->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&t))) ||
            t == nullptr)
            return false;
        D3D11_TEXTURE2D_DESC d = {};
        t->GetDesc(&d);
        t->Release();
        ri.mips = d.MipLevels ? d.MipLevels : 1;
        ri.slices = d.ArraySize ? d.ArraySize : 1;
        break;
    }
    case D3D11_RESOURCE_DIMENSION_TEXTURE1D:
    {
        ID3D11Texture1D* t = nullptr;
        if (FAILED(r->QueryInterface(__uuidof(ID3D11Texture1D), reinterpret_cast<void**>(&t))) ||
            t == nullptr)
            return false;
        D3D11_TEXTURE1D_DESC d = {};
        t->GetDesc(&d);
        t->Release();
        ri.mips = d.MipLevels ? d.MipLevels : 1;
        ri.slices = d.ArraySize ? d.ArraySize : 1;
        break;
    }
    case D3D11_RESOURCE_DIMENSION_TEXTURE3D:
    {
        ID3D11Texture3D* t = nullptr;
        if (FAILED(r->QueryInterface(__uuidof(ID3D11Texture3D), reinterpret_cast<void**>(&t))) ||
            t == nullptr)
            return false;
        D3D11_TEXTURE3D_DESC d = {};
        t->GetDesc(&d);
        t->Release();
        ri.mips = d.MipLevels ? d.MipLevels : 1;
        break;
    }
    case D3D11_RESOURCE_DIMENSION_BUFFER:
        break;
    default:
        return false;
    }
    ri.collapsed = static_cast<uint64_t>(ri.mips) * ri.slices > 64u;
    return true;
}

uint64_t all_bits(const ResInfo& ri)
{
    if (ri.collapsed)
        return 1ull;
    const uint32_t n = ri.mips * ri.slices;
    return n >= 64u ? ~0ull : ((1ull << n) - 1ull);
}

/* Mips [mip0, mip0+nmip) of slices [slice0, slice0+nslice), clamped to what the
   resource has. A count of 0 or past the end (a view's -1) means "to the end". */
uint64_t range_bits(const ResInfo& ri, uint32_t mip0, uint32_t nmip, uint32_t slice0,
                    uint32_t nslice)
{
    if (ri.collapsed)
        return 1ull;
    if (mip0 >= ri.mips)
        mip0 = 0;
    if (nmip == 0 || nmip > ri.mips - mip0)
        nmip = ri.mips - mip0;
    if (slice0 >= ri.slices)
        slice0 = 0;
    if (nslice == 0 || nslice > ri.slices - slice0)
        nslice = ri.slices - slice0;

    uint64_t m = 0;
    for (uint32_t s = slice0; s < slice0 + nslice; ++s)
        for (uint32_t k = mip0; k < mip0 + nmip; ++k)
            m |= 1ull << (k + s * ri.mips);
    return m;
}

uint64_t sub_bit(const ResInfo& ri, UINT sub)
{
    if (ri.collapsed)
        return 1ull;
    return sub < 64u ? (1ull << sub) : 0ull;
}

int bit_index(uint64_t m)
{
    unsigned long i;
    _BitScanForward64(&i, m);
    return static_cast<int>(i);
}

/* Which subresources a view covers, worked out once and kept on the view - it
   can never change, and the view keeps its resource alive, so the pointer here
   stays valid for exactly as long as the view does. */
struct ViewInfo
{
    ID3D11Resource* res;    /* not AddRef'd: the view holds it */
    uint64_t        mask;   /* the subresources this view covers */
    uint64_t        all;    /* every tracked bit of the resource */
    /* TEST 1271: this view's twin view per stereo view, once made - not AddRef'd:
       the view holds each through its twinView interface data, and a twin view is
       made once and never replaced, so the copy here cannot go stale. Lets
       begin_op find every view's twin from the one lookup it already did. */
    ID3D11View*     twin[kStereoMaxViews + 1];
    /* TEST 1272: the resource's state block (surf_of) - not owned: the view keeps
       the resource alive and the resource keeps the block. */
    struct SurfState* st;
};
struct SurfState* surf_of(ID3D11Resource* r, bool create);

/* TEST 1270: bumped by every render-target bind, each frame and each new twin
   view - the outputs cache in begin_op is valid only within one generation. */
std::atomic<uint32_t> g_rtGen{ 1 };

/* TEST 1274a: the render thread's ViewInfos, kept for one frame. The TEST 1273
   profile had GetPrivateData under view_info at 3.7% of the render thread on its
   own, plus the runtime lock it takes - one call per texture view per operation,
   ~4,200 operations a frame. Each cached view is held (AddRef) so its address
   cannot be reused by a new view within the frame; all are released at the frame
   boundary. remember_twin (the only writer that changes an existing ViewInfo)
   updates the entry. stereo_vi_cache = 0 disables it. */
struct ViCacheEntry
{
    ID3D11View* v;
    ViewInfo    vi;
};
constexpr int kViCache = 2048;
ViCacheEntry g_viCache[kViCache] = {};

bool vi_cache_on()
{
    static const bool on = config_bool("stereo_vi_cache", true);
    return on && GetCurrentThreadId() == present_thread_id();
}

ViCacheEntry& vi_slot(ID3D11View* v)
{
    return g_viCache[(reinterpret_cast<uintptr_t>(v) >> 4) * 0x9E3779B1u % kViCache];
}

void vi_cache_put(ID3D11View* v, const ViewInfo& vi)
{
    ViCacheEntry& e = vi_slot(v);
    if (e.v != v)
    {
        v->AddRef();
        if (e.v != nullptr)
            e.v->Release();
        e.v = v;
    }
    e.vi = vi;
}

void vi_cache_drop()
{
    for (ViCacheEntry& e : g_viCache)
        if (e.v != nullptr)
        {
            e.v->Release();
            e.v = nullptr;
        }
}

/* kind: 0 RTV, 1 DSV, 2 UAV, 3 SRV - the same numbering as twin_view_generic. */
bool view_info(ID3D11View* v, int kind, ViewInfo& vi)
{
    vi.res = nullptr;
    vi.mask = 0;
    vi.all = 0;
    memset(vi.twin, 0, sizeof(vi.twin));
    vi.st = nullptr;
    if (v == nullptr)
        return false;

    const bool cache = vi_cache_on();
    if (cache)
    {
        const ViCacheEntry& e = vi_slot(v);
        if (e.v == v)
        {
            vi = e.vi;
            return true;
        }
    }

    UINT size = sizeof(vi);
    if (SUCCEEDED(v->GetPrivateData(kViewInfo, &size, &vi)) && size == sizeof(vi) &&
        vi.res != nullptr)
    {
        if (cache)
            vi_cache_put(v, vi);
        return true;
    }

    ID3D11Resource* r = nullptr;
    v->GetResource(&r);
    if (r == nullptr)
        return false;
    r->Release();                 /* the view keeps it alive */

    ResInfo ri;
    const bool known = res_info(r, ri);
    const uint64_t all = known ? all_bits(ri) : 1ull;
    uint64_t mask = all;

    if (known && !ri.collapsed)
    {
        switch (kind)
        {
        case 0:
        {
            D3D11_RENDER_TARGET_VIEW_DESC d = {};
            static_cast<ID3D11RenderTargetView*>(v)->GetDesc(&d);
            switch (d.ViewDimension)
            {
            case D3D11_RTV_DIMENSION_TEXTURE1D:
                mask = range_bits(ri, d.Texture1D.MipSlice, 1, 0, 1);
                break;
            case D3D11_RTV_DIMENSION_TEXTURE1DARRAY:
                mask = range_bits(ri, d.Texture1DArray.MipSlice, 1,
                                  d.Texture1DArray.FirstArraySlice, d.Texture1DArray.ArraySize);
                break;
            case D3D11_RTV_DIMENSION_TEXTURE2D:
                mask = range_bits(ri, d.Texture2D.MipSlice, 1, 0, 1);
                break;
            case D3D11_RTV_DIMENSION_TEXTURE2DARRAY:
                mask = range_bits(ri, d.Texture2DArray.MipSlice, 1,
                                  d.Texture2DArray.FirstArraySlice, d.Texture2DArray.ArraySize);
                break;
            case D3D11_RTV_DIMENSION_TEXTURE2DMS:
                mask = range_bits(ri, 0, 1, 0, 1);
                break;
            case D3D11_RTV_DIMENSION_TEXTURE2DMSARRAY:
                mask = range_bits(ri, 0, 1, d.Texture2DMSArray.FirstArraySlice,
                                  d.Texture2DMSArray.ArraySize);
                break;
            case D3D11_RTV_DIMENSION_TEXTURE3D:
                mask = range_bits(ri, d.Texture3D.MipSlice, 1, 0, 1);
                break;
            default:
                break;
            }
            break;
        }
        case 1:
        {
            D3D11_DEPTH_STENCIL_VIEW_DESC d = {};
            static_cast<ID3D11DepthStencilView*>(v)->GetDesc(&d);
            switch (d.ViewDimension)
            {
            case D3D11_DSV_DIMENSION_TEXTURE1D:
                mask = range_bits(ri, d.Texture1D.MipSlice, 1, 0, 1);
                break;
            case D3D11_DSV_DIMENSION_TEXTURE1DARRAY:
                mask = range_bits(ri, d.Texture1DArray.MipSlice, 1,
                                  d.Texture1DArray.FirstArraySlice, d.Texture1DArray.ArraySize);
                break;
            case D3D11_DSV_DIMENSION_TEXTURE2D:
                mask = range_bits(ri, d.Texture2D.MipSlice, 1, 0, 1);
                break;
            case D3D11_DSV_DIMENSION_TEXTURE2DARRAY:
                mask = range_bits(ri, d.Texture2DArray.MipSlice, 1,
                                  d.Texture2DArray.FirstArraySlice, d.Texture2DArray.ArraySize);
                break;
            case D3D11_DSV_DIMENSION_TEXTURE2DMS:
                mask = range_bits(ri, 0, 1, 0, 1);
                break;
            case D3D11_DSV_DIMENSION_TEXTURE2DMSARRAY:
                mask = range_bits(ri, 0, 1, d.Texture2DMSArray.FirstArraySlice,
                                  d.Texture2DMSArray.ArraySize);
                break;
            default:
                break;
            }
            break;
        }
        case 2:
        {
            D3D11_UNORDERED_ACCESS_VIEW_DESC d = {};
            static_cast<ID3D11UnorderedAccessView*>(v)->GetDesc(&d);
            switch (d.ViewDimension)
            {
            case D3D11_UAV_DIMENSION_TEXTURE1D:
                mask = range_bits(ri, d.Texture1D.MipSlice, 1, 0, 1);
                break;
            case D3D11_UAV_DIMENSION_TEXTURE1DARRAY:
                mask = range_bits(ri, d.Texture1DArray.MipSlice, 1,
                                  d.Texture1DArray.FirstArraySlice, d.Texture1DArray.ArraySize);
                break;
            case D3D11_UAV_DIMENSION_TEXTURE2D:
                mask = range_bits(ri, d.Texture2D.MipSlice, 1, 0, 1);
                break;
            case D3D11_UAV_DIMENSION_TEXTURE2DARRAY:
                mask = range_bits(ri, d.Texture2DArray.MipSlice, 1,
                                  d.Texture2DArray.FirstArraySlice, d.Texture2DArray.ArraySize);
                break;
            case D3D11_UAV_DIMENSION_TEXTURE3D:
                mask = range_bits(ri, d.Texture3D.MipSlice, 1, 0, 1);
                break;
            default:
                break;
            }
            break;
        }
        default:
        {
            D3D11_SHADER_RESOURCE_VIEW_DESC d = {};
            static_cast<ID3D11ShaderResourceView*>(v)->GetDesc(&d);
            switch (d.ViewDimension)
            {
            case D3D11_SRV_DIMENSION_TEXTURE1D:
                mask = range_bits(ri, d.Texture1D.MostDetailedMip, d.Texture1D.MipLevels, 0, 1);
                break;
            case D3D11_SRV_DIMENSION_TEXTURE1DARRAY:
                mask = range_bits(ri, d.Texture1DArray.MostDetailedMip,
                                  d.Texture1DArray.MipLevels, d.Texture1DArray.FirstArraySlice,
                                  d.Texture1DArray.ArraySize);
                break;
            case D3D11_SRV_DIMENSION_TEXTURE2D:
                mask = range_bits(ri, d.Texture2D.MostDetailedMip, d.Texture2D.MipLevels, 0, 1);
                break;
            case D3D11_SRV_DIMENSION_TEXTURE2DARRAY:
                mask = range_bits(ri, d.Texture2DArray.MostDetailedMip,
                                  d.Texture2DArray.MipLevels, d.Texture2DArray.FirstArraySlice,
                                  d.Texture2DArray.ArraySize);
                break;
            case D3D11_SRV_DIMENSION_TEXTURE2DMS:
                mask = range_bits(ri, 0, 1, 0, 1);
                break;
            case D3D11_SRV_DIMENSION_TEXTURE2DMSARRAY:
                mask = range_bits(ri, 0, 1, d.Texture2DMSArray.FirstArraySlice,
                                  d.Texture2DMSArray.ArraySize);
                break;
            case D3D11_SRV_DIMENSION_TEXTURE3D:
                mask = range_bits(ri, d.Texture3D.MostDetailedMip, d.Texture3D.MipLevels, 0, 1);
                break;
            case D3D11_SRV_DIMENSION_TEXTURECUBE:
                mask = range_bits(ri, d.TextureCube.MostDetailedMip, d.TextureCube.MipLevels, 0, 6);
                break;
            case D3D11_SRV_DIMENSION_TEXTURECUBEARRAY:
                mask = range_bits(ri, d.TextureCubeArray.MostDetailedMip,
                                  d.TextureCubeArray.MipLevels,
                                  d.TextureCubeArray.First2DArrayFace,
                                  d.TextureCubeArray.NumCubes * 6u);
                break;
            default:
                break;
            }
            break;
        }
        }
    }

    vi.res = r;
    vi.mask = mask != 0 ? mask : all;
    vi.all = all;
    vi.st = surf_of(r, true);     /* TEST 1272 */
    v->SetPrivateData(kViewInfo, sizeof(vi), &vi);
    return true;
}

/* One bit per tracked subresource in each of three sets; a bit in none of them
   has no twin contents to speak of (NONE):
     div    the twin holds the OTHER eye's version - reading it is per-eye
     sync   the twin holds exactly what the original holds
     stale  the twin is out of date; the original's contents are shared */
struct SurfState
{
    uint32_t epoch;
    uint32_t pad;        /* TEST 1279: in a holder block, the write sequence (odd = writing) */
    uint64_t div;
    uint64_t sync;
    uint64_t stale;
};

/* The state under the current epoch, or all-NONE (and false).

   Deliberately NOT cached, though it is the hottest uncached lookup in the
   file: a GetPrivateData per render target, UAV, depth target and shader
   resource of every draw. A frame-scoped table keyed on the resource pointer
   was written and then taken back out. Two reasons:

     - state_put would have to write through it, and state_put is reachable
       from the CopyResource / OMSetRenderTargets detours, which are not
       guaranteed to be the Present thread (see the SetMultithreadProtected
       note in d3d_hooks.cpp). A stale hit does not lose time, it makes the
       wrong duplication decision, which is visible.
     - It buys CPU on a thread that the render-thread profiler shows parked in
       a kernel wait for 67-79% of every frame. Native stereo is GPU-bound; the
       whole of stereo_begin costs 2.15 ms of a 21-31 ms frame.

   Worth revisiting only if native stereo ever becomes CPU-bound - if the
   submitted resolution comes down far enough, this is the first place to look. */
/* TEST 1272: THE STATE NOW LIVES IN ONE BLOCK PER RESOURCE, NOT IN PRIVATE DATA.
 *
   The note above was right while native stereo was GPU-bound. A 122-agent town
   at quad views is render-thread bound (97-99%), and TEST 1269 put ~2 ms of
   begin_op in GetPrivateData state reads (textures 1.1, outputs 0.9). This is not
   the table that was taken out: nothing is copied, so nothing can go stale. Each
   resource owns one SurfHolder (a tiny IUnknown attached with
   SetPrivateDataInterface, so it dies with the resource), every read and write
   goes to that block, and a view's ViewInfo carries its pointer - the hot paths
   reach the state with no lookup at all. Reads and writes take g_surfLock
   (shared / exclusive) for the off-thread detours. */
struct SurfHolder final : IUnknown
{
    std::atomic<ULONG> ref{ 1 };
    SurfState          s{};

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID id, void** out) override
    {
        if (out == nullptr)
            return E_POINTER;
        if (id == __uuidof(IUnknown))
        {
            AddRef();
            *out = static_cast<IUnknown*>(this);
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++ref; }
    ULONG STDMETHODCALLTYPE Release() override
    {
        const ULONG n = --ref;
        if (n == 0)
            delete this;
        return n;
    }
};

const GUID kSurfHolder = { 0x5c5fe197, 0xbe80, 0x4da7, { 0x81, 0xaf, 0x70, 0x6c, 0x9c, 0xd4, 0xbf, 0x85 } };
SRWLOCK g_surfLock = SRWLOCK_INIT;

SurfState* holder_lookup(ID3D11Resource* r)
{
    IUnknown* u = nullptr;
    UINT size = sizeof(u);
    if (FAILED(r->GetPrivateData(kSurfHolder, &size, &u)) || u == nullptr)
        return nullptr;
    u->Release();                 /* the resource keeps it */
    return &static_cast<SurfHolder*>(u)->s;
}

SurfState* surf_of(ID3D11Resource* r, bool create)
{
    if (r == nullptr)
        return nullptr;
    SurfState* p = holder_lookup(r);
    if (p != nullptr || !create)
        return p;
    AcquireSRWLockExclusive(&g_surfLock);
    p = holder_lookup(r);         /* another thread may have made it */
    if (p == nullptr)
    {
        SurfHolder* h = new SurfHolder;
        if (SUCCEEDED(r->SetPrivateDataInterface(kSurfHolder, h)))
            p = &h->s;
        h->Release();             /* the resource's reference, or gone if the set failed */
    }
    ReleaseSRWLockExclusive(&g_surfLock);
    return p;
}

/* TEST 1279: READS TAKE NO LOCK.
   The TEST 1277 profile had RtlAcquire/ReleaseSRWLockShared at ~3.3% of the
   render thread - this read, several per operation. Writers still exclude each
   other with g_surfLock, and move the block's sequence (pad) to odd before and
   back to even after the write; a reader copies the fields and retries if the
   sequence was odd or moved. x64 keeps loads in order and stores in order, so
   compiler barriers are all it needs. stereo_state_seqlock = 0 restores the
   shared lock. */
bool state_seqlock_on()
{
    static const bool on = config_bool("stereo_state_seqlock", true);
    return on;
}

bool state_get_p(const SurfState* p, SurfState& s)
{
    if (p != nullptr)
    {
        if (state_seqlock_on())
        {
            const volatile SurfState* v = p;
            for (;;)
            {
                const uint32_t q0 = v->pad;
                _ReadWriteBarrier();
                s.epoch = v->epoch;
                s.div = v->div;
                s.sync = v->sync;
                s.stale = v->stale;
                _ReadWriteBarrier();
                if ((q0 & 1u) == 0 && v->pad == q0)
                    break;
                YieldProcessor();
            }
            s.pad = 0;
        }
        else
        {
            AcquireSRWLockShared(&g_surfLock);
            s = *p;
            ReleaseSRWLockShared(&g_surfLock);
        }
        if (s.epoch == g_epoch.load(std::memory_order_relaxed))
            return true;
    }
    memset(&s, 0, sizeof(s));
    return false;
}

void state_put_p(SurfState* p, SurfState& s)
{
    s.epoch = g_epoch.load(std::memory_order_relaxed);
    s.pad = 0;
    if (p == nullptr)
        return;
    AcquireSRWLockExclusive(&g_surfLock);
    volatile SurfState* v = p;
    const uint32_t q = v->pad;
    v->pad = q + 1;               /* odd: a reader retries */
    _ReadWriteBarrier();
    v->epoch = s.epoch;
    v->div = s.div;
    v->sync = s.sync;
    v->stale = s.stale;
    _ReadWriteBarrier();
    v->pad = q + 2;
    ReleaseSRWLockExclusive(&g_surfLock);
    g_surfGen.fetch_add(1, std::memory_order_relaxed);   /* TEST 1330 */
}

bool state_get(ID3D11Resource* r, SurfState& s) { return state_get_p(surf_of(r, false), s); }
void state_put(ID3D11Resource* r, SurfState& s) { state_put_p(surf_of(r, true), s); }

uint64_t div_of(ID3D11Resource* r)
{
    SurfState s;
    return state_get(r, s) ? s.div : 0ull;
}

/* TEST 1272: the same from a ViewInfo, with no lookup when it carries the block. */
SurfState* st_of(const ViewInfo& vi) { return vi.st != nullptr ? vi.st : surf_of(vi.res, false); }

uint64_t div_vi(const ViewInfo& vi)
{
    SurfState s;
    return state_get_p(st_of(vi), s) ? s.div : 0ull;
}

ID3D11Resource* twin_lookup(ID3D11Resource* r)
{
    if (r == nullptr)
        return nullptr;
    ID3D11Resource* twin = nullptr;
    UINT size = sizeof(twin);
    if (SUCCEEDED(r->GetPrivateData(g_vg.twinRes[t_view], &size, &twin)) && twin != nullptr)
        return twin;      /* AddRef'd by GetPrivateData - the caller releases */
    return nullptr;
}

void copy_raw(ID3D11DeviceContext* ctx, ID3D11Resource* dst, ID3D11Resource* src)
{
    const bool was = t_inDup;
    t_inDup = true;
    ctx->CopyResource(dst, src);
    t_inDup = was;
}

void copy_sub_raw(ID3D11DeviceContext* ctx, ID3D11Resource* dst, UINT dstSub, UINT x, UINT y,
                  UINT z, ID3D11Resource* src, UINT srcSub, const D3D11_BOX* box)
{
    const bool was = t_inDup;
    t_inDup = true;
    ctx->CopySubresourceRegion(dst, dstSub, x, y, z, src, srcSub, box);
    t_inDup = was;
}

/* The given subresources of the twin brought up to the original's contents. */
/* WHAT THE TWINS COST TO KEEP IN STEP (TEST 182). Every copy from an original
   into its twin lands here. TEST 181 re-synced 150-200 surfaces a second, and a
   full-size copy does not get cheaper when DLSS renders fewer pixels - so these
   are counted by surface, with the bytes, and printed beside the pass census. */
struct SyncRow
{
    ID3D11Resource* key;      /* compared, never dereferenced after insertion */
    uint32_t        w, h, fmt;
    uint64_t        copies;
    uint64_t        bytes;
};

constexpr int kSyncRows = 32;
SyncRow  g_syncRows[kSyncRows] = {};
int      g_syncRowCount = 0;

void sync_note(ID3D11Resource* r, const ResInfo& ri, uint64_t bits)
{
    uint32_t w = 0, h = 0, fmt = 0;
    uint64_t bytes = 0;

    D3D11_RESOURCE_DIMENSION dim = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    r->GetType(&dim);
    if (dim == D3D11_RESOURCE_DIMENSION_TEXTURE2D)
    {
        ID3D11Texture2D* t = nullptr;
        if (SUCCEEDED(r->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&t))) &&
            t != nullptr)
        {
            D3D11_TEXTURE2D_DESC d = {};
            t->GetDesc(&d);
            t->Release();
            w = d.Width;
            h = d.Height;
            fmt = static_cast<uint32_t>(d.Format);
            const uint64_t bpp = format_bits(d.Format);
            if (ri.collapsed || bits == all_bits(ri))
                bytes = texture2d_bytes(d);
            else
            {
                uint64_t m = bits;
                while (m != 0)
                {
                    const uint32_t i = static_cast<uint32_t>(bit_index(m));
                    m &= m - 1;
                    const uint32_t mip = i % ri.mips;
                    const uint64_t mw = (d.Width >> mip) ? (d.Width >> mip) : 1;
                    const uint64_t mh = (d.Height >> mip) ? (d.Height >> mip) : 1;
                    bytes += (mw * mh * bpp + 7) / 8;
                }
            }
        }
    }
    else if (dim == D3D11_RESOURCE_DIMENSION_BUFFER)
    {
        ID3D11Buffer* b = nullptr;
        if (SUCCEEDED(r->QueryInterface(__uuidof(ID3D11Buffer), reinterpret_cast<void**>(&b))) &&
            b != nullptr)
        {
            D3D11_BUFFER_DESC d = {};
            b->GetDesc(&d);
            b->Release();
            w = d.ByteWidth;
            bytes = d.ByteWidth;
        }
    }

    g_syncBytes.fetch_add(bytes, std::memory_order_relaxed);

    const uint32_t renderThread = present_thread_id();
    if (renderThread != 0 && GetCurrentThreadId() != renderThread)
        return;
    for (int i = 0; i < g_syncRowCount; ++i)
    {
        if (g_syncRows[i].key == r)
        {
            ++g_syncRows[i].copies;
            g_syncRows[i].bytes += bytes;
            return;
        }
    }
    if (g_syncRowCount >= kSyncRows)
        return;
    SyncRow& row = g_syncRows[g_syncRowCount++];
    row.key = r;
    row.w = w;
    row.h = h;
    row.fmt = fmt;
    row.copies = 1;
    row.bytes = bytes;
}

void twin_fill(ID3D11DeviceContext* ctx, ID3D11Resource* twin, ID3D11Resource* r,
               const ResInfo& ri, uint64_t bits)
{
    if (bits == 0)
        return;
    sync_note(r, ri, bits);
    if (ri.collapsed || bits == all_bits(ri))
    {
        copy_raw(ctx, twin, r);
        return;
    }
    uint64_t m = bits;
    while (m != 0)
    {
        const UINT i = static_cast<UINT>(bit_index(m));
        m &= m - 1;
        copy_sub_raw(ctx, twin, i, 0, 0, 0, r, i, nullptr);
    }
}

/* The second eye's copy of a resource, created on first need and NOT filled -
   the caller says which subresources must hold the original's contents. AddRef'd.
   Null when it cannot exist; `readback` is then set when that is because the
   resource is the CPU's end of a readback (staging or dynamic) - expected, and
   the engine then reads eye 0's value, which is what its CPU logic wants - rather
   than a failure. */
/* g_meshf1_buffer (t78) element size - see TEST 183 below. */
constexpr uint32_t kMeshf1Stride = 304;

ID3D11Resource* twin_create(ID3D11Resource* r, bool& readback)
{
    readback = false;
    if (r == nullptr)
        return nullptr;

    ID3D11Resource* twin = twin_lookup(r);
    if (twin != nullptr)
        return twin;

    ID3D11Device* dev = engine_device();
    if (dev == nullptr)
        return nullptr;

    D3D11_RESOURCE_DIMENSION dim = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    r->GetType(&dim);

    constexpr UINT kStripMisc = D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX |
                                D3D11_RESOURCE_MISC_GDI_COMPATIBLE | D3D11_RESOURCE_MISC_SHARED_NTHANDLE;

    ID3D11Resource* made = nullptr;
    uint64_t bytes = 0;

    if (dim == D3D11_RESOURCE_DIMENSION_TEXTURE2D)
    {
        ID3D11Texture2D* t = nullptr;
        if (FAILED(r->QueryInterface(__uuidof(ID3D11Texture2D),
                                     reinterpret_cast<void**>(&t))) || t == nullptr)
            return nullptr;
        D3D11_TEXTURE2D_DESC d = {};
        t->GetDesc(&d);
        t->Release();
        if (d.Usage != D3D11_USAGE_DEFAULT)
        {
            readback = d.Usage == D3D11_USAGE_STAGING || d.Usage == D3D11_USAGE_DYNAMIC;
            if (!readback)
                g_cTwinFail.fetch_add(1, std::memory_order_relaxed);
            return nullptr;
        }
        d.MiscFlags &= ~kStripMisc;

        ID3D11Texture2D* copy = nullptr;
        if (FAILED(dev->CreateTexture2D(&d, nullptr, &copy)) || copy == nullptr)
        {
            g_cTwinFail.fetch_add(1, std::memory_order_relaxed);
            return nullptr;
        }
        made = copy;
        bytes = texture2d_bytes(d);
    }
    else if (dim == D3D11_RESOURCE_DIMENSION_BUFFER)
    {
        ID3D11Buffer* b = nullptr;
        if (FAILED(r->QueryInterface(__uuidof(ID3D11Buffer),
                                     reinterpret_cast<void**>(&b))) || b == nullptr)
            return nullptr;
        D3D11_BUFFER_DESC d = {};
        b->GetDesc(&d);
        b->Release();
        if (d.Usage != D3D11_USAGE_DEFAULT)
        {
            readback = d.Usage == D3D11_USAGE_STAGING || d.Usage == D3D11_USAGE_DYNAMIC;
            if (!readback)
                g_cTwinFail.fetch_add(1, std::memory_order_relaxed);
            return nullptr;
        }
        d.MiscFlags &= ~kStripMisc;
        /* TEST 1670: the per-mesh buffer's twin must take mesh_prev_copy's compute
           pass. Quad views add views 2-3 after t78 is already per-eye, so their twins
           were made HERE without UAV access - mesh_prev_copy then skipped them and the
           box drew stale per-mesh tints and world_inverse (naval: wrong colours,
           inverted sky, clutter in the wrong place). */
        if ((d.MiscFlags & D3D11_RESOURCE_MISC_BUFFER_STRUCTURED) != 0 &&
            d.StructureByteStride == kMeshf1Stride)
            d.BindFlags |= D3D11_BIND_UNORDERED_ACCESS;

        ID3D11Buffer* copy = nullptr;
        if (FAILED(dev->CreateBuffer(&d, nullptr, &copy)) || copy == nullptr)
        {
            g_cTwinFail.fetch_add(1, std::memory_order_relaxed);
            return nullptr;
        }
        made = copy;
        bytes = d.ByteWidth;
    }
    else
    {
        g_cTwinFail.fetch_add(1, std::memory_order_relaxed);
        return nullptr;
    }

    r->SetPrivateDataInterface(g_vg.twinRes[t_view], made);
    g_cTwins.fetch_add(1, std::memory_order_relaxed);
    g_twinBytes.fetch_add(bytes, std::memory_order_relaxed);
    return made;      /* the reference CreateX gave us belongs to the caller */
}

/* EVERY SUBRESOURCE A VIEW-DEPENDENT OPERATION WRITES MUST HOLD THE RIGHT PIXELS
   BEFORE IT RUNS. One that is untracked or STALE gets the original's contents
   now, while the original still holds what the frame put there before this
   operation - the clear, an earlier pass, the base a blend adds to. DIVERGED and
   SYNC ones are already right. False when the twin cannot exist. */
bool prepare_write(ID3D11DeviceContext* c, ID3D11Resource* r, uint64_t mask)
{
    SurfState s;
    state_get(r, s);
    const uint64_t need = mask & ~(s.div | s.sync);
    if (need == 0)
        return true;

    ResInfo ri;
    if (!res_info(r, ri))
        return false;

    /* TEST 1262: every view's twin, in lockstep - one state serves all. */
    const bool made = each_view([&]() -> bool {
        bool readback = false;
        ID3D11Resource* twin = twin_create(r, readback);
        if (twin == nullptr)
            return false;
        twin_fill(c, twin, r, ri, need);
        twin->Release();
        return true;
    });
    if (!made)
        return false;

    s.sync |= need;
    s.stale &= ~need;
    state_put(r, s);
    g_cSync.fetch_add(1, std::memory_order_relaxed);
    return true;
}

/* p: the resource's state block (TEST 1272), made if missing. */
void mark_div_p(SurfState* p, uint64_t mask)
{
    SurfState s;
    const bool had = state_get_p(p, s);

    /* TEST 422: a target already diverged in these subresources - every
       G-buffer draw after the first of a frame - would be written back
       unchanged. Skip that Set; a missing or old-epoch state is still put. */
    if (had && (s.div & mask) == mask && ((s.sync | s.stale) & mask) == 0)
        return;

    s.div |= mask;
    s.sync &= ~mask;
    s.stale &= ~mask;
    state_put_p(p, s);
}

void mark_div(ID3D11Resource* r, uint64_t mask) { mark_div_p(surf_of(r, true), mask); }

/* A write the second eye does not repeat: the twin's copy of those subresources
   is out of date from here on. */
void mark_shared_write_p(SurfState* p, uint64_t mask)
{
    SurfState s;
    if (!state_get_p(p, s))
        return;
    const uint64_t moved = (s.div | s.sync) & mask;
    if (moved == 0)
        return;
    s.stale |= moved;
    s.div &= ~moved;
    s.sync &= ~moved;
    state_put_p(p, s);
}

void mark_shared_write(ID3D11Resource* r, uint64_t mask) { mark_shared_write_p(surf_of(r, false), mask); }

/* A view of the twin, matching the view given, attached to that view so it dies
   with it. The twin resource must already exist. */
/* TEST 1271: records view `t_view`'s twin of v in v's ViewInfo. */
void remember_twin(ID3D11View* v, int kind, ID3D11View* twin)
{
    ViewInfo vi;
    if (twin == nullptr || !view_info(v, kind, vi) || vi.twin[t_view] == twin)
        return;
    vi.twin[t_view] = twin;
    v->SetPrivateData(kViewInfo, sizeof(vi), &vi);
    g_rtGen.fetch_add(1, std::memory_order_relaxed);   /* a cached copy lacks it */
    if (GetCurrentThreadId() == present_thread_id())    /* TEST 1274a: nor may this one */
    {
        ViCacheEntry& e = vi_slot(v);
        if (e.v == v)
            e.vi = vi;
    }
}

ID3D11View* twin_view_generic(ID3D11View* v, int kind)
{
    if (v == nullptr)
        return nullptr;

    ID3D11View* twin = nullptr;
    UINT size = sizeof(twin);
    if (SUCCEEDED(v->GetPrivateData(g_vg.twinView[t_view], &size, &twin)) && twin != nullptr)
    {
        remember_twin(v, kind, twin);
        return twin;
    }

    ID3D11Resource* res = nullptr;
    v->GetResource(&res);
    if (res == nullptr)
        return nullptr;

    ID3D11Resource* twinRes = twin_lookup(res);
    res->Release();
    if (twinRes == nullptr)
        return nullptr;

    ID3D11Device* dev = engine_device();
    ID3D11View* made = nullptr;

    if (dev != nullptr)
    {
        switch (kind)
        {
        case 0:
        {
            D3D11_RENDER_TARGET_VIEW_DESC d = {};
            static_cast<ID3D11RenderTargetView*>(v)->GetDesc(&d);
            ID3D11RenderTargetView* out = nullptr;
            dev->CreateRenderTargetView(twinRes, &d, &out);
            made = out;
            break;
        }
        case 1:
        {
            D3D11_DEPTH_STENCIL_VIEW_DESC d = {};
            static_cast<ID3D11DepthStencilView*>(v)->GetDesc(&d);
            ID3D11DepthStencilView* out = nullptr;
            dev->CreateDepthStencilView(twinRes, &d, &out);
            made = out;
            break;
        }
        case 2:
        {
            D3D11_UNORDERED_ACCESS_VIEW_DESC d = {};
            static_cast<ID3D11UnorderedAccessView*>(v)->GetDesc(&d);
            ID3D11UnorderedAccessView* out = nullptr;
            dev->CreateUnorderedAccessView(twinRes, &d, &out);
            made = out;
            break;
        }
        default:
        {
            D3D11_SHADER_RESOURCE_VIEW_DESC d = {};
            static_cast<ID3D11ShaderResourceView*>(v)->GetDesc(&d);
            ID3D11ShaderResourceView* out = nullptr;
            dev->CreateShaderResourceView(twinRes, &d, &out);
            made = out;
            break;
        }
        }
    }

    twinRes->Release();

    if (made == nullptr)
    {
        g_cTwinFail.fetch_add(1, std::memory_order_relaxed);
        return nullptr;
    }

    v->SetPrivateDataInterface(g_vg.twinView[t_view], made);
    remember_twin(v, kind, made);
    return made;
}

/* TEST 1271: view t_view's twin of v from an already-fetched ViewInfo when it is
   there, else the lookup (and, past view 1, the make). AddRef'd, like those. */
ID3D11View* twin_from(const ViewInfo& vi, ID3D11View* v, int kind)
{
    ID3D11View* t = vi.res != nullptr ? vi.twin[t_view] : nullptr;
    if (t != nullptr)
    {
        g_cTwinFast.fetch_add(1, std::memory_order_relaxed);
        t->AddRef();
        return t;
    }
    g_cTwinSlow.fetch_add(1, std::memory_order_relaxed);
    return t_view == 1 ? twin_view_generic(v, kind) : twin_view_ensure(v, kind);
}

ID3D11RenderTargetView* twin_rtv(ID3D11RenderTargetView* v)
{
    return static_cast<ID3D11RenderTargetView*>(twin_view_generic(v, 0));
}

ID3D11DepthStencilView* twin_dsv(ID3D11DepthStencilView* v)
{
    return static_cast<ID3D11DepthStencilView*>(twin_view_generic(v, 1));
}

ID3D11UnorderedAccessView* twin_uav(ID3D11UnorderedAccessView* v)
{
    return static_cast<ID3D11UnorderedAccessView*>(twin_view_generic(v, 2));
}

ID3D11ShaderResourceView* twin_srv(ID3D11ShaderResourceView* v)
{
    return static_cast<ID3D11ShaderResourceView*>(twin_view_generic(v, 3));
}

/* TEST 1262: a view > 1 whose twin was made outside the view loops (DLSS output,
   which only view 1 evaluates for now) gets one here - view 1's contents, else
   the original's - so the op is not refused for every view. AddRef'd. */
ID3D11View* twin_view_ensure(ID3D11View* v, int kind)
{
    ID3D11View* t = twin_view_generic(v, kind);
    if (t != nullptr || t_view == 1 || v == nullptr)
        return t;
    ID3D11Resource* r = nullptr;
    v->GetResource(&r);
    if (r == nullptr)
        return nullptr;
    bool readback = false;
    ID3D11Resource* tw = twin_create(r, readback);
    if (tw != nullptr)
    {
        ID3D11Resource* from = nullptr;
        {
            ViewScope one(1);
            from = twin_lookup(r);
        }
        copy_raw(engine_context(), tw, from != nullptr ? from : r);
        if (from) from->Release();
        tw->Release();
    }
    r->Release();
    return tw != nullptr ? twin_view_generic(v, kind) : nullptr;
}

// ---------------------------------------------------------------------------
// WHY IT RAN TWICE - a census by pass, so a sticky taint shows up in the log.
//
// TEST 181's performance fault was only found by replaying a capture offline:
// the live counters said "96% view-dependent" and nothing said which passes or
// why. This keeps, per first output target, how many operations were re-issued
// and the reason the first of them was - printed every 10 s.
// ---------------------------------------------------------------------------

enum : uint32_t { WHY_CB = 1, WHY_SRV = 2, WHY_RTV = 3, WHY_DSV = 4, WHY_UAV = 5 };

uint32_t why_code(uint32_t kind, int stage, int slot)
{
    return kind | (static_cast<uint32_t>(stage) << 4) | (static_cast<uint32_t>(slot) << 8);
}

struct CensusRow
{
    ID3D11Resource* key;    /* compared, never dereferenced after insertion */
    uint32_t        w, h, fmt, why;
    uint64_t        ops;
};

constexpr int kCensusRows = 48;
CensusRow g_census[kCensusRows] = {};
int       g_censusRows = 0;
uint64_t  g_censusOverflow = 0;

void census_note(ID3D11Resource* key, uint32_t why)
{
    if (!perf_diagnostics()) return;
    const uint32_t renderThread = present_thread_id();
    if (renderThread != 0 && GetCurrentThreadId() != renderThread)
        return;

    for (int i = 0; i < g_censusRows; ++i)
    {
        if (g_census[i].key == key)
        {
            ++g_census[i].ops;
            return;
        }
    }
    if (g_censusRows >= kCensusRows)
    {
        ++g_censusOverflow;
        return;
    }

    CensusRow& row = g_census[g_censusRows++];
    memset(&row, 0, sizeof(row));
    row.key = key;
    row.why = why;
    row.ops = 1;
    if (key == nullptr)
        return;

    D3D11_RESOURCE_DIMENSION dim = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    key->GetType(&dim);
    if (dim == D3D11_RESOURCE_DIMENSION_TEXTURE2D)
    {
        ID3D11Texture2D* t = nullptr;
        if (SUCCEEDED(key->QueryInterface(__uuidof(ID3D11Texture2D),
                                          reinterpret_cast<void**>(&t))) && t != nullptr)
        {
            D3D11_TEXTURE2D_DESC d = {};
            t->GetDesc(&d);
            t->Release();
            row.w = d.Width;
            row.h = d.Height;
            row.fmt = static_cast<uint32_t>(d.Format);
        }
    }
    else if (dim == D3D11_RESOURCE_DIMENSION_BUFFER)
    {
        ID3D11Buffer* b = nullptr;
        if (SUCCEEDED(key->QueryInterface(__uuidof(ID3D11Buffer),
                                          reinterpret_cast<void**>(&b))) && b != nullptr)
        {
            D3D11_BUFFER_DESC d = {};
            b->GetDesc(&d);
            b->Release();
            row.w = d.ByteWidth;
        }
    }
}

void census_report()
{
    if (g_censusRows == 0)
        return;

    int order[kCensusRows];
    for (int i = 0; i < g_censusRows; ++i)
        order[i] = i;
    for (int i = 1; i < g_censusRows; ++i)
    {
        const int k = order[i];
        int j = i - 1;
        while (j >= 0 && g_census[order[j]].ops < g_census[k].ops)
        {
            order[j + 1] = order[j];
            --j;
        }
        order[j + 1] = k;
    }

    static const char* const kStage[6] = { "VS", "HS", "DS", "GS", "PS", "CS" };
    char text[2048];
    int used = 0;
    const int show = g_censusRows < 8 ? g_censusRows : 8;
    for (int n = 0; n < show && used < static_cast<int>(sizeof(text)) - 1; ++n)
    {
        const CensusRow& r = g_census[order[n]];
        const uint32_t kind = r.why & 0xFu;
        const uint32_t st = (r.why >> 4) & 0xFu;
        const uint32_t slot = r.why >> 8;
        const char* sn = st < 6u ? kStage[st] : "?";

        char reason[64];
        switch (kind)
        {
        case WHY_CB:  _snprintf_s(reason, _TRUNCATE, "camera constants %s b%u", sn, slot); break;
        case WHY_SRV: _snprintf_s(reason, _TRUNCATE, "per-eye texture %s t%u", sn, slot); break;
        case WHY_RTV: _snprintf_s(reason, _TRUNCATE, "draws into a per-eye target"); break;
        case WHY_DSV: _snprintf_s(reason, _TRUNCATE, "tests a per-eye depth"); break;
        case WHY_UAV: _snprintf_s(reason, _TRUNCATE, "reads a per-eye UAV u%u", slot); break;
        default:      _snprintf_s(reason, _TRUNCATE, "?"); break;
        }

        char shape[48];
        if (r.key == nullptr)
            _snprintf_s(shape, _TRUNCATE, "(no output)");
        else if (r.h == 0)
            _snprintf_s(shape, _TRUNCATE, "buffer %u B", r.w);
        else
            _snprintf_s(shape, _TRUNCATE, "%ux%u fmt %u", r.w, r.h, r.fmt);

        const int wrote = _snprintf_s(text + used, sizeof(text) - used, _TRUNCATE,
                                      "%s%s: %llu (first: %s)", n ? " | " : "", shape,
                                      static_cast<unsigned long long>(r.ops), reason);
        if (wrote < 0)
            break;
        used += wrote;
    }

    BVR_INFO("Stereo passes re-issued in ~10 s, by first target: %s%s", text,
             g_censusOverflow ? " (more targets than the table holds)" : "");

    g_censusRows = 0;
    g_censusOverflow = 0;

    /* ...and what keeping the twins in step copied, largest first. */
    if (g_syncRowCount > 0)
    {
        int ord[kSyncRows];
        for (int i = 0; i < g_syncRowCount; ++i)
            ord[i] = i;
        for (int i = 1; i < g_syncRowCount; ++i)
        {
            const int k = ord[i];
            int j = i - 1;
            while (j >= 0 && g_syncRows[ord[j]].bytes < g_syncRows[k].bytes)
            {
                ord[j + 1] = ord[j];
                --j;
            }
            ord[j + 1] = k;
        }

        char sync[1200];
        int usedSync = 0;
        uint64_t total = 0;
        for (int i = 0; i < g_syncRowCount; ++i)
            total += g_syncRows[i].bytes;
        const int showSync = g_syncRowCount < 6 ? g_syncRowCount : 6;
        for (int n = 0; n < showSync && usedSync < static_cast<int>(sizeof(sync)) - 1; ++n)
        {
            const SyncRow& r = g_syncRows[ord[n]];
            const int wrote = _snprintf_s(sync + usedSync, sizeof(sync) - usedSync, _TRUNCATE,
                                          "%s%ux%u fmt %u: %llu copies, %llu MB", n ? " | " : "",
                                          r.w, r.h, r.fmt,
                                          static_cast<unsigned long long>(r.copies),
                                          static_cast<unsigned long long>(r.bytes >> 20));
            if (wrote < 0)
                break;
            usedSync += wrote;
        }
        BVR_INFO("Stereo twin re-syncs in ~10 s: %llu MB copied from originals into twins; "
                 "largest: %s", static_cast<unsigned long long>(total >> 20), sync);
        g_syncRowCount = 0;
    }
}

// --- stage plumbing ---------------------------------------------------------

ID3D11DeviceChild* get_stage_shader(ID3D11DeviceContext* c, int st)
{
    switch (st)
    {
    case 0: { ID3D11VertexShader* s = nullptr; c->VSGetShader(&s, nullptr, nullptr); return s; }
    case 1: { ID3D11HullShader* s = nullptr; c->HSGetShader(&s, nullptr, nullptr); return s; }
    case 2: { ID3D11DomainShader* s = nullptr; c->DSGetShader(&s, nullptr, nullptr); return s; }
    case 3: { ID3D11GeometryShader* s = nullptr; c->GSGetShader(&s, nullptr, nullptr); return s; }
    case 4: { ID3D11PixelShader* s = nullptr; c->PSGetShader(&s, nullptr, nullptr); return s; }
    default: { ID3D11ComputeShader* s = nullptr; c->CSGetShader(&s, nullptr, nullptr); return s; }
    }
}

void get_stage_cbs(ID3D11DeviceContext* c, int st, UINT lo, UINT n, ID3D11Buffer** out)
{
    switch (st)
    {
    case 0: c->VSGetConstantBuffers(lo, n, out); break;
    case 1: c->HSGetConstantBuffers(lo, n, out); break;
    case 2: c->DSGetConstantBuffers(lo, n, out); break;
    case 3: c->GSGetConstantBuffers(lo, n, out); break;
    case 4: c->PSGetConstantBuffers(lo, n, out); break;
    default: c->CSGetConstantBuffers(lo, n, out); break;
    }
}

void set_stage_cbs(ID3D11DeviceContext* c, int st, UINT lo, UINT n, ID3D11Buffer** b)
{
    switch (st)
    {
    case 0: c->VSSetConstantBuffers(lo, n, b); break;
    case 1: c->HSSetConstantBuffers(lo, n, b); break;
    case 2: c->DSSetConstantBuffers(lo, n, b); break;
    case 3: c->GSSetConstantBuffers(lo, n, b); break;
    case 4: c->PSSetConstantBuffers(lo, n, b); break;
    default: c->CSSetConstantBuffers(lo, n, b); break;
    }
}

void set_stage_srvs(ID3D11DeviceContext* c, int st, UINT lo, UINT n,
                    ID3D11ShaderResourceView** v)
{
    switch (st)
    {
    case 0: c->VSSetShaderResources(lo, n, v); break;
    case 1: c->HSSetShaderResources(lo, n, v); break;
    case 2: c->DSSetShaderResources(lo, n, v); break;
    case 3: c->GSSetShaderResources(lo, n, v); break;
    case 4: c->PSSetShaderResources(lo, n, v); break;
    default: c->CSSetShaderResources(lo, n, v); break;
    }
}

/* APPLY THE SWAPS IN CONTIGUOUS RUNS.
 *
 * stereo_bind and stereo_end each walked op.swap one entry at a time, so a
 * duplicated op cost 2 x (1 + nSwap) single-slot Set calls, each with the
 * driver's full dirty-state validation behind it.
 *
 * The swaps are already in run order: stereo_begin fills them stage by stage,
 * constants before textures, slots ascending within each. So one linear pass
 * finds every run of same stage, same kind, consecutive slots, and sets it in
 * a single call. twin = true binds the second eye, false puts the engine's own
 * bindings back. */
void apply_swaps(ID3D11DeviceContext* c, const StereoOp& op, bool twin, int view = 1)
{
    void* const* more = view > 1 ? op.more[view - 2].twin : nullptr;   /* TEST 1262 */
    int i = 0;
    while (i < op.nSwap)
    {
        const StereoSwap& first = op.swap[i];
        int n = 1;
        while (i + n < op.nSwap)
        {
            const StereoSwap& s = op.swap[i + n];
            if (s.stage != first.stage || s.isSrv != first.isSrv ||
                s.slot != first.slot + n)
                break;
            ++n;
        }

        void* ptrs[kStereoSwapMax];
        for (int k = 0; k < n; ++k)
            ptrs[k] = !twin ? op.swap[i + k].orig : more ? more[i + k] : op.swap[i + k].twin;

        if (first.isSrv)
            set_stage_srvs(c, first.stage, first.slot, static_cast<UINT>(n),
                           reinterpret_cast<ID3D11ShaderResourceView**>(ptrs));
        else
            set_stage_cbs(c, first.stage, first.slot, static_cast<UINT>(n),
                          reinterpret_cast<ID3D11Buffer**>(ptrs));

        i += n;
    }
}

void get_stage_srvs(ID3D11DeviceContext* c, int st, UINT lo, UINT n,
                    ID3D11ShaderResourceView** out)
{
    switch (st)
    {
    case 0: c->VSGetShaderResources(lo, n, out); break;
    case 1: c->HSGetShaderResources(lo, n, out); break;
    case 2: c->DSGetShaderResources(lo, n, out); break;
    case 3: c->GSGetShaderResources(lo, n, out); break;
    case 4: c->PSGetShaderResources(lo, n, out); break;
    default: c->CSGetShaderResources(lo, n, out); break;
    }
}

int lowest_bit(uint64_t m) { unsigned long i; _BitScanForward64(&i, m); return static_cast<int>(i); }
int highest_bit(uint64_t m) { unsigned long i; _BitScanReverse64(&i, m); return static_cast<int>(i); }

bool slot_declared(const ShaderDecl& d, int slot)
{
    return (d.t[slot >> 6] >> (slot & 63)) & 1ull;
}

void release_all(StereoOp& op)
{
    for (int m = 0; m < op.nMore; ++m)
    {
        StereoOp::MoreView& x = op.more[m];
        for (auto& v : x.trtv) if (v) { v->Release(); v = nullptr; }
        for (auto& v : x.tuav) if (v) { v->Release(); v = nullptr; }
        if (x.tdsv) { x.tdsv->Release(); x.tdsv = nullptr; }
        for (int i = 0; i < op.nSwap; ++i)
        {
            if (op.swap[i].isSrv && x.twin[i])
                static_cast<IUnknown*>(x.twin[i])->Release();
            x.twin[i] = nullptr;
        }
    }
    op.nMore = 0;
    for (auto& v : op.rtv) if (v) v->Release();
    if (op.dsv) op.dsv->Release();
    for (auto& v : op.uav) if (v) v->Release();
    for (auto& v : op.trtv) if (v) v->Release();
    if (op.tdsv) op.tdsv->Release();
    for (auto& v : op.tuav) if (v) v->Release();
    for (int i = 0; i < op.nSwap; ++i)
    {
        StereoSwap& s = op.swap[i];
        if (s.orig)
            static_cast<IUnknown*>(s.orig)->Release();
        if (s.isSrv && s.twin)
            static_cast<IUnknown*>(s.twin)->Release();
    }
    op.nSwap = 0;
    memset(op.rtv, 0, sizeof(op.rtv));
    op.dsv = nullptr;
    memset(op.uav, 0, sizeof(op.uav));
    memset(op.trtv, 0, sizeof(op.trtv));
    op.tdsv = nullptr;
    memset(op.tuav, 0, sizeof(op.tuav));
}

struct DsUse { bool read; bool write; };

DsUse depth_use(ID3D11DeviceContext* c)
{
    DsUse u = { false, false };
    ID3D11DepthStencilState* s = nullptr;
    UINT ref = 0;
    c->OMGetDepthStencilState(&s, &ref);
    if (s == nullptr)
    {
        /* The default state: depth test on, writes on, stencil off. */
        u.read = u.write = true;
        return u;
    }
    D3D11_DEPTH_STENCIL_DESC d = {};
    s->GetDesc(&d);
    s->Release();
    u.read = d.DepthEnable || d.StencilEnable;
    u.write = (d.DepthEnable && d.DepthWriteMask == D3D11_DEPTH_WRITE_MASK_ALL) ||
              (d.StencilEnable && d.StencilWriteMask != 0);
    return u;
}

/* TEST 1263: a focus view's copy of a camera upload - every projection lane of
   it zoomed (TEST 1260 census). dst already holds the view's offset copy; src
   is the engine's bytes (its g_proj carries this frame's jitter). */
void zoom_upload(uint8_t* dst, uint32_t bytes, const uint8_t* src, const ViewDef& z,
                 const ViewDef& zp)   /* TEST 1280: zp = the previous frame's (motion) */
{
    float* f = reinterpret_cast<float*>(dst);
    if (bytes == 1760)
    {
        const float* P = reinterpret_cast<const float*>(src + 176);
        const float ex = zoom_o(z.kx, z.ox, -P[8]), ey = zoom_o(z.ky, z.oy, -P[9]);
        zoom_fwd(f + 176 / 4, z.kx, z.ky, ex, ey);       /* g_proj (SSR) */
        zoom_fwd(f + 240 / 4, z.kx, z.ky, ex, ey);       /* g_view_proj */
        zoom_fwd(f + 304 / 4, z.kx, z.ky, z.ox, z.oy);   /* g_viewproj_unjittered */
        zoom_inv(f + 688 / 4, z.kx, z.ky, ex, ey);       /* g_view_proj_inverse */
        float* S = f + 752 / 4;                          /* curr -> prev screen: Z^-1 S Zprev */
        zoom_fwd(S, zp.kx, zp.ky, zp.ox, zp.oy);         /* out = last frame's focus image */
        zoom_inv(S, z.kx, z.ky, z.ox, z.oy);
    }
    else if (bytes == 224)
    {
        /* tiled light / decal / probe culling: inverse projection, jittered */
        zoom_inv(f, z.kx, z.ky, zoom_o(z.kx, z.ox, g_zoomJx), zoom_o(z.ky, z.oy, g_zoomJy));
    }
    else if (bytes == 128)
    {
        /* per-pass view-projection: jittered or not is read off this frame's main
           view (captures could not settle it) */
        float dJ = 1e30f, dU = 1e30f;
        if (g_mainVpJValid && g_mainVpUValid)
        {
            const float* m = reinterpret_cast<const float*>(src);
            dJ = dU = 0.0f;
            for (int i = 0; i < 12; ++i)
            {
                dJ = std::max(dJ, fabsf(m[i] - g_mainVpJ[i]));
                dU = std::max(dU, fabsf(m[i] - g_mainVpU[i]));
            }
        }
        const bool jit = dJ < dU;
        zoom_fwd(f, z.kx, z.ky, jit ? zoom_o(z.kx, z.ox, g_zoomJx) : z.ox,
                 jit ? zoom_o(z.ky, z.oy, g_zoomJy) : z.oy);
    }
    else if (bytes == 560)
    {
        /* postfxf: SAO projection_info (+240), SSSSS fovy (+136), sun on screen (+40) */
        f[60] /= z.kx;
        f[61] /= z.ky;
        f[62] = f[62] * (1.0f + z.ox) / z.kx;
        f[63] = f[63] * (1.0f - z.oy) / z.ky;
        f[34] = 2.0f * atanf(tanf(f[34] * 0.5f) / z.ky);
        const float nx = 2.0f * f[10] - 1.0f, ny = 1.0f - 2.0f * f[11];
        f[10] = 0.5f + 0.5f * (z.kx * nx + z.ox);
        f[11] = 0.5f - 0.5f * (z.ky * ny + z.oy);
    }
}

/* TEST 1263: postfxf for the focus views - their own copy, the rest keep the
   engine's. Not a camera: it never makes an operation per-view (cb_rider_live). */
void rider_upload(ID3D11Resource* resource, const uint8_t* src)
{
    constexpr uint32_t kBytes = 560;
    ID3D11Device* dev = engine_device();
    ID3D11DeviceContext* ctx = engine_context();
    if (dev == nullptr || ctx == nullptr || !scratch_for(kBytes))
        return;
    CbEntry* e = cb_find(resource, true);
    if (e == nullptr)
        return;
    for (int v = 2; v <= g_viewCount; ++v)
    {
        if (!g_vdef[v].zoom)
            continue;
        memcpy(t_scratch, src, kBytes);
        zoom_upload(t_scratch, kBytes, src, g_vdef[v], g_vdefPrev[v]);
        if (e->shadow[v] == nullptr)
        {
            D3D11_BUFFER_DESC bd = {};
            bd.ByteWidth = kBytes;
            bd.Usage = D3D11_USAGE_DEFAULT;
            bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
            ID3D11Buffer* buf = nullptr;
            if (FAILED(dev->CreateBuffer(&bd, nullptr, &buf)) || buf == nullptr)
                return;
            resource->SetPrivateDataInterface(g_vg.cbShadow[v], buf);
            e->shadow[v] = buf;
            e->bytes = kBytes;
        }
        const bool was = t_inDup;
        t_inDup = true;
        ctx->UpdateSubresource(e->shadow[v], 0, nullptr, t_scratch, 0, 0);
        t_inDup = was;
        if (group_live())
        {
            if (e->eye1[v] == nullptr)
                e->eye1[v] = static_cast<uint8_t*>(malloc(kBytes));
            if (e->eye1[v] != nullptr)
            {
                memcpy(e->eye1[v], t_scratch, kBytes);
                ++e->eye1Ver[v];
                e->eye1Frame[v] = g_frame;
            }
        }
    }
    e->riderFrame = g_frame;
}

/* TEST 1263: a focus view's 1x1 outputs (the exposure) are its eye's: copied
   from the parent view's, so box and periphery tone-map alike. */
void copy_view_target(ID3D11DeviceContext* c, ID3D11View* dst, ID3D11View* src)
{
    if (dst == nullptr || src == nullptr)
        return;
    ID3D11Resource* d = nullptr;
    ID3D11Resource* r = nullptr;
    dst->GetResource(&d);
    src->GetResource(&r);
    if (d != nullptr && r != nullptr && d != r)
        copy_raw(c, d, r);
    if (d) d->Release();
    if (r) r->Release();
}

bool all_tiny(ID3D11View* const* v, int n)
{
    int seen = 0;
    for (int i = 0; i < n; ++i)
    {
        if (v[i] == nullptr)
            continue;
        ID3D11Resource* r = nullptr;
        v[i]->GetResource(&r);
        ID3D11Texture2D* t = nullptr;
        bool one = false;
        if (r != nullptr && SUCCEEDED(r->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&t))) && t)
        {
            D3D11_TEXTURE2D_DESC d = {};
            t->GetDesc(&d);
            one = d.Width == 1 && d.Height == 1;
            t->Release();
        }
        if (r) r->Release();
        if (!one)
            return false;
        ++seen;
    }
    return seen != 0;
}

} // namespace

// ---------------------------------------------------------------------------
// public surface
// ---------------------------------------------------------------------------

void stereo_set_world_scale(float scale)
{
    if (!(scale > 0.01f) || !(scale < 10000.0f))
        scale = 1.0f;

    const float was = g_worldScale.exchange(scale, std::memory_order_relaxed);
    if (fabs(was - scale) > 1e-3f * scale)
    {
        /* The held IPD belongs to the old world; frame_ipd starts it again on
           the render thread, which owns the ring. */
        g_ipdResetPending.store(true, std::memory_order_release);
        BVR_INFO("Stereo world scale %.3f units per metre (IPD bounds %.3f - %.3f).",
                 scale, 0.005f * scale, 0.5f * scale);
    }
}

int stereo_quad_mode() { return quad_mode(); }

void stereo_set_quad_mode(int mode)
{
    mode = mode < 0 ? 0 : (mode > 2 ? 2 : mode);
    if (g_quadMode.exchange(mode, std::memory_order_relaxed) == mode)
        return;
    const int views = views_cfg();
    if (g_active.load(std::memory_order_relaxed))
    {
        /* Views 2-3 sat out (or come back): nothing they hold is trusted - the
           same refill as switching stereo on. The count moves at the boundary. */
        g_viewPending.store(views, std::memory_order_relaxed);
        g_epoch.fetch_add(1, std::memory_order_relaxed);
        g_surfGen.fetch_add(1, std::memory_order_relaxed);   /* TEST 1330 */
        g_groupEpoch.fetch_add(1, std::memory_order_relaxed);
    }
    BVR_INFO("Quad views (TEST 1284): now %s, %d extra view(s) - live, no restart.",
             mode >= 2 ? "ON" : mode == 1 ? "ON (four full renders)" : "OFF", views);
}

void stereo_set_active(bool active)
{
    if (active && !g_active.load(std::memory_order_relaxed))
        g_activeTick = GetTickCount64();     /* TEST 1340: for the GPU LOST line */
    const bool was = g_active.exchange(active, std::memory_order_relaxed);
    if (was != active)
    {
        /* Nothing kept the twins in step while the mode was off, so no state from
           before is trusted: every twin is refilled from its original on first
           use. See g_epoch. */
        if (active)
        {
            g_viewPending.store(views_cfg(), std::memory_order_relaxed);   /* TEST 1262 */
            g_epoch.fetch_add(1, std::memory_order_relaxed);
            g_surfGen.fetch_add(1, std::memory_order_relaxed);   /* TEST 1330 */
            g_groupEpoch.fetch_add(1, std::memory_order_relaxed);   /* TEST 1250: same reason */
        }

        BVR_INFO(active ? "Stereo duplication ON: every view-dependent operation now "
                          "runs twice, the second eye into twins of whatever it writes."
                        : "Stereo duplication off.");
    }
}

StereoIgnore::StereoIgnore() { group_flush_twin(); ++t_ignore; }
StereoIgnore::~StereoIgnore() { --t_ignore; }

bool stereo_in_dup() { return t_inDup; }

bool stereo_active() { return g_active.load(std::memory_order_relaxed); }

int stereo_views() { return g_viewCount; }

bool stereo_quad_on() { return quad_live(); }

void stereo_set_quad_box(float box)
{
    if (box > 0.0f)
        g_quadBoxWant.store(clamp_box(box), std::memory_order_relaxed);
}

float stereo_quad_guard()
{
    static const float g = std::clamp(config_float("quad_guard", 0.0f), 0.0f, 0.25f);
    return g;
}

bool stereo_view_zoom(int view, float* kx, float* ky, float* ox, float* oy, bool shown)
{
    if (view < 1 || view > g_viewCount || !g_vdef[view].zoom)
        return false;
    const ViewDef& d = shown ? g_vdefPrev[view] : g_vdef[view];
    *kx = d.kx;
    *ky = d.ky;
    *ox = d.ox;
    *oy = d.oy;
    return true;
}

void stereo_set_quad_place(int follow, float inward, float down)
{
    g_quadInward.store(std::clamp(inward, -0.5f, 0.5f), std::memory_order_relaxed);
    g_quadDown.store(std::clamp(down, -0.5f, 0.5f), std::memory_order_relaxed);
    g_quadEye.store(follow ? 1 : 0, std::memory_order_relaxed);   /* after: the cfg's are not read over these */
}

StereoViewScope::StereoViewScope(int view) : was(t_view)
{
    t_view = view < 1 ? 1 : (view > kStereoMaxViews ? kStereoMaxViews : view);
}
StereoViewScope::~StereoViewScope() { t_view = was; }

void stereo_note_shader(ID3D11DeviceChild* shader, const void* code, size_t len)
{
    if (shader == nullptr || code == nullptr || len == 0)
        return;

    ShaderDecl d;
    if (parse_decl(code, len, d))
    {
        g_declParsed.fetch_add(1, std::memory_order_relaxed);
        mark_shared_slots(code, len, d);
    }
    else
    {
        g_declFailed.fetch_add(1, std::memory_order_relaxed);
        memset(&d, 0, sizeof(d));   /* unknown: every bound slot counts */
    }
    d.srvRuns = build_srv_runs(d.t);
    if ((d.flags & DECL_KNOWN) != 0)
        d.flags |= shaft_flag(code, len);
    if ((d.flags & DECL_KNOWN) != 0)
        switch (sao_note(shader, code, len))
        {
        case 1: d.flags |= DECL_SAO; break;
        case 2: d.flags |= DECL_SAO_L; break;
        default: break;
        }
    if ((d.flags & DECL_KNOWN) != 0)
        contact_note(shader, code, len);   /* TEST 1312 */
    if ((d.flags & DECL_KNOWN) != 0)
        d.flags |= ao_chain_flag(code, len);   /* TEST 1320 */
    if ((d.flags & DECL_KNOWN) != 0)
        d.flags |= terrain_flag(code, len);    /* TEST 1352 */
    shader->SetPrivateData(kShaderDecl, sizeof(d), &d);

    /* Cross-check the parse against the reflection chunk on the first few
       hundred shaders. Disagreement would mean a slot the second eye reads from
       the wrong eye, silently - so it is counted, and the first one described. */
    if ((d.flags & DECL_KNOWN) != 0 &&
        g_declChecked.fetch_add(1, std::memory_order_relaxed) < 400)
    {
        ShaderDecl r;
        if (reflect_decl(code, len, r))
        {
            const bool same = r.cb == d.cb && r.uav == d.uav && r.t[0] == d.t[0] &&
                              r.t[1] == d.t[1];
            if (same)
                g_declAgree.fetch_add(1, std::memory_order_relaxed);
            else if (g_declDiffer.fetch_add(1, std::memory_order_relaxed) == 0)
                BVR_WARN("Stereo: shader declaration parse DISAGREES with reflection - "
                         "cb %04X/%04X uav %X/%X t %016llX%016llX / %016llX%016llX "
                         "(parsed/reflected). A slot missing here is read from the "
                         "wrong eye.",
                         d.cb, r.cb, d.uav, r.uav,
                         static_cast<unsigned long long>(d.t[1]),
                         static_cast<unsigned long long>(d.t[0]),
                         static_cast<unsigned long long>(r.t[1]),
                         static_cast<unsigned long long>(r.t[0]));
        }
    }
}

/* A per_framef camera near the head (TEST 182), or near where the main camera is
   heading (TEST 1382). The gate is metres, scaled to the world's units. */
static bool camera_near_head(const float cam[3], const PubEyes& pub, bool count)
{
    const float nearM = near_head_m() * (std::max)(1.0f, g_worldScale.load(std::memory_order_relaxed));
    if (dist3(cam, pub.cur) <= nearM || dist3(cam, pub.other) <= nearM)
        return true;
    if (!g_mainValid || g_mainFrame + 1 < g_frame)
        return false;
    float pred[3];
    for (int i = 0; i < 3; ++i)
        pred[i] = g_mainCam[i] + (g_prevMainValid ? g_mainCam[i] - g_prevMainCam[i] : 0.0f);
    const bool nearHead = dist3(cam, pred) <= nearM || dist3(cam, g_mainCam) <= nearM;
    if (nearHead && count)
        g_cCbPred.fetch_add(1, std::memory_order_relaxed);
    return nearHead;
}

int stereo_cb_scene(const uint8_t* src, float* unitsPerMetre)
{
    if (!g_active.load(std::memory_order_relaxed) || src == nullptr || ignored())
        return 0;
    const PubEyes pub = published_eyes();
    if (!pub.valid)
        return 0;
    if (unitsPerMetre != nullptr)
        *unitsPerMetre = (std::max)(1.0f, g_worldScale.load(std::memory_order_relaxed));
    float cam[3];
    memcpy(cam, src, sizeof(cam));
    if (camera_near_head(cam, pub, false))
        return 1;
    /* TEST 340b's camera-relative main view, as recognised below. */
    if (cam[0] == 0.0f && cam[1] == 0.0f && cam[2] == 0.0f &&
        g_mainRotFrame == g_frame && same_rotation(src + 112, g_mainRot))
        return 2;
    return 0;
}

void stereo_on_cb_upload(ID3D11Resource* resource, const void* data, uint32_t bytes)
{
    /* ignored() matters here too: the second eye's own constant-buffer copies are
       written with UpdateSubresource, which comes straight back through this hook
       and was being re-verified - and counted - as if the engine had uploaded it. */
    if (!g_active.load(std::memory_order_relaxed) || resource == nullptr || data == nullptr ||
        ignored())
        return;

    if (bytes == 560 && quad_live())
    {
        rider_upload(resource, static_cast<const uint8_t*>(data));   /* TEST 1263 */
        return;
    }

    const Layout* layout = layout_for(bytes);
    if (layout == nullptr)
        return;               /* not a layout that has ever carried a camera */

    g_cCbUpload.fetch_add(1, std::memory_order_relaxed);

    /* Whatever this upload turns out to be, the marks the buffer carried from its
       previous contents no longer describe it. (Before TEST 182 an invalid
       publication returned without clearing them.) */
    if (CbEntry* prior = cb_find(resource, false))
    {
        prior->cameraFrame = 0;
        prior->lightFrame = 0;
    }

    const PubEyes pub = published_eyes();
    if (!pub.valid)
        return;

    const uint8_t* src = static_cast<const uint8_t*>(data);

    /* THE MAIN VIEW, RECOGNISED FROM THE UPLOAD ITSELF (TEST 182).
     *
       TEST 164/165 tested every camera site against the PUBLISHED eye. But the
       engine builds a frame from a pose a publication old, so the moment the
       player moves the published eye is no longer the camera being drawn, and
       the exact site test fails: "0 of 22440 camera uploads were the main view"
       for whole windows of the 22:19 run, "244 of 26210" at 22:23. Every failed
       upload drew that pass's second eye from the FIRST eye's camera - stereo
       that came and went frame to frame.
     *
       per_framef carries its own camera: g_camera_position at +0. The main view
       is the upload whose own view-projection maps that position to w = 0 - a
       test with no timing in it - and whose position is within a couple of
       metres of the published head, which keeps out the far perspective cameras
       the capture also contains (probes ~1 km away). The shadow cascades carry
       the player's position with a LIGHT's orthographic matrices: near, but no
       site verifies - a light view, marked so its passes stay shared.
     *
       The 128- and 224-byte buffers carry no position; they are verified
       against this frame's main camera, then the last frame's, then the
       published eye. Replayed on the 20:28 capture: 32 main, 64 light, 32 far
       per_framef uploads over 4 frames, and on the 22:19 capture the old test
       recognised no main view at all on 3 frames of 4 where this finds 50%. */
    float cam[3] = {};
    float d[3] = {};
    bool main = false;

    if (bytes == 1760)
    {
        memcpy(cam, src, sizeof(cam));
        /* TEST 1382: the gate is METRES, so it scales with the world's units per
           metre - the campaign map table runs at ~15, where 2 units was 13 cm. And
           the published eye is a publication old: zooming the map from high up
           moves the camera tens of units a frame, every main upload fell outside,
           and the focus views drew with the eye's UNZOOMED camera - the box as a
           window onto the outer's scale, only mid-zoom, only far up. So also: near
           where the main camera is heading (last frame's + its last step), or
           near this frame's main camera (a repeat upload). The forward-camera
           test below still decides what is the main view. */
        const bool nearHead = camera_near_head(cam, pub, true);
        bool relative = false;
        if (!nearHead)
        {
            /* CAMERA-RELATIVE per_framef (TEST 340b). A War Sails battle sits
               ~6.8 km from the world origin, and the engine draws its G-buffer
               in camera-relative space: g_camera_position = (0,0,0, FLT_MAX),
               g_view and g_view_proj with no translation (frame map
               20261003_194221). The 2 m gate threw every such upload out, so eye
               1 drew ships and crew from eye 0's camera - everything flat except
               the water, whose forward pass uses absolute coordinates. Taken as
               the main view only when its rotation is exactly this frame's main
               view's - in the capture an absolute main upload always came first
               and matched to the bit. The camera is then the origin and eye 1 is
               +d from it, so every site rule below applies unchanged. */
            relative = cam[0] == 0.0f && cam[1] == 0.0f && cam[2] == 0.0f &&
                       g_mainRotFrame == g_frame && same_rotation(src + 112, g_mainRot);
            if (!relative)
            {
                g_cCbFar.fetch_add(1, std::memory_order_relaxed);
                return;
            }
            g_cCbMainRel.fetch_add(1, std::memory_order_relaxed);
        }

        for (int i = 0; i < layout->count && !main; ++i)
        {
            const Site& s = layout->sites[i];
            if (s.kind != SITE_FWD || s.offset + 64u > bytes)
                continue;
            main = is_forward_camera(reinterpret_cast<const float*>(src + s.offset), cam);
        }

        if (!main)
        {
            if (CbEntry* e = cb_find(resource, true))
                e->lightFrame = g_frame;
            g_cCbLight.fetch_add(1, std::memory_order_relaxed);
            return;
        }

        /* TEST 1263: this frame's jitter and jittered view-projection, for the
           focus views' 128- and 224-byte copies. */
        {
            const float* P = reinterpret_cast<const float*>(src + 176);
            g_zoomJx = -P[8];
            g_zoomJy = -P[9];
            memcpy(g_mainVpJ, src + 240, sizeof(g_mainVpJ));
            g_mainVpJValid = true;
        }

        /* THE EYE OFFSET FROM THE FRAME'S OWN RIGHT AXIS. g_inverse_view (+928)
           row 0 is the camera's right vector in world space - measured equal to
           the published eye delta's direction (cos 1.000, 65 mm) on the 20:28
           capture. It is the LATCHED camera's, so the second eye sits beside the
           orientation the frame was actually drawn with rather than beside a
           pose a publication old. The published delta only chooses the side. */
        const float* r = reinterpret_cast<const float*>(src + 928);
        const float len = sqrtf(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]);
        const float ipd = frame_ipd(pub.ipd);
        if (finite_fast(len) && len > 0.9f && len < 1.1f)
        {
            const float cosPub = (r[0] * pub.dir[0] + r[1] * pub.dir[1] + r[2] * pub.dir[2]) / len;
            const float sign = cosPub >= 0.0f ? 1.0f : -1.0f;
            for (int i = 0; i < 3; ++i)
                d[i] = r[i] / len * ipd * sign;
            /* The other eye sits along +right: the engine is drawing the left. */
            g_drawnSide.store(sign > 0.0f ? 1 : -1, std::memory_order_relaxed);
            g_offsetCosSum += fabs(cosPub);
            if (fabs(cosPub) < g_offsetCosMin)
                g_offsetCosMin = fabs(cosPub);
            ++g_offsetCosN;
        }
        else
        {
            for (int i = 0; i < 3; ++i)
                d[i] = pub.dir[i] * ipd;
            g_cOffsetFallback.fetch_add(1, std::memory_order_relaxed);
        }
        /* TEST 1370: what the other eye's warp needs - the x scale of g_proj, the
           depth linearisation (cb0[83].yz, as SAO uses it), the other eye's x in
           this camera's space (d lies along the right axis: +-ipd). */
        {
            const float* f = reinterpret_cast<const float*>(src);
            g_warpP00 = f[176 / 4];
            g_warpLinY = f[83 * 4 + 1];
            g_warpLinZ = f[83 * 4 + 2];
            g_warpTx = ipd * static_cast<float>(g_drawnSide.load(std::memory_order_relaxed));
            g_warpCamFrame = g_frame;
        }
        /* g_mainCam stays the ABSOLUTE camera: the 128/224-byte buffers are
           verified against it. */
        if (!relative)
        {
            note_main_camera(cam, d);
            note_main_rotation(src + 112);
            if (is_forward_camera(reinterpret_cast<const float*>(src + 304), cam))
            {
                memcpy(g_mainVpU, src + 304, sizeof(g_mainVpU));
                g_mainVpUValid = true;

                const float* J = reinterpret_cast<const float*>(src + 240);
                const float* U = reinterpret_cast<const float*>(src + 304);
                int k = 0;
                for (int row = 1; row < 4; ++row)
                    if (fabsf(U[row * 4 + 3]) > fabsf(U[k * 4 + 3])) k = row;
                if (fabsf(U[k * 4 + 3]) > 1e-6f)
                {
                    g_renderJitterX.store((J[k * 4 + 0] - U[k * 4 + 0]) / U[k * 4 + 3], std::memory_order_relaxed);
                    g_renderJitterY.store((J[k * 4 + 1] - U[k * 4 + 1]) / U[k * 4 + 3], std::memory_order_relaxed);
                    g_renderJitterValid.store(true, std::memory_order_relaxed);
                }
            }
        }
        g_cCbMain1760.fetch_add(1, std::memory_order_relaxed);
    }
    else
    {
        const float* camCand[3] = {};
        const float* dCand[3] = {};
        const float ipd = frame_ipd(pub.ipd);
        const float pubD[3] = { pub.dir[0] * ipd, pub.dir[1] * ipd, pub.dir[2] * ipd };
        int n = 0;
        if (g_mainValid)
        {
            camCand[n] = g_mainCam;
            dCand[n++] = g_mainD;
        }
        if (g_prevMainValid)
        {
            camCand[n] = g_prevMainCam;
            dCand[n++] = g_prevMainD;
        }
        camCand[n] = pub.cur;
        dCand[n++] = pubD;

        for (int k = 0; k < n && !main; ++k)
        {
            for (int i = 0; i < layout->count && !main; ++i)
            {
                const Site& s = layout->sites[i];
                if (s.kind != SITE_FWD || s.offset + 64u > bytes)
                    continue;
                if (is_forward_camera(reinterpret_cast<const float*>(src + s.offset), camCand[k]))
                {
                    main = true;
                    memcpy(cam, camCand[k], sizeof(cam));
                    memcpy(d, dCand[k], sizeof(d));
                }
            }
        }
        if (!main)
            return;
        (bytes == 128 ? g_cCbMain128 : g_cCbMain224).fetch_add(1, std::memory_order_relaxed);
    }

    ID3D11Device* dev = engine_device();
    ID3D11DeviceContext* ctx = engine_context();
    if (dev == nullptr || ctx == nullptr || !scratch_for(bytes))
        return;

    /* TEST 1262: one copy per extra view, each at its own multiple of d. */
    CbEntry* e = cb_find(resource, true);
    if (e != nullptr && e->bytes != 0 && e->bytes != bytes)
    {
        for (int v = 1; v <= kStereoMaxViews; ++v)
        {
            if (e->shadow[v] != nullptr)
                e->shadow[v]->Release();
            e->shadow[v] = nullptr;
            free(e->eye1[v]);
            e->eye1[v] = nullptr;
        }
    }
    const bool all = each_view([&]() -> bool {
    const int v = t_view;
    const float km = view_offset(v);
    const float dv[3] = { d[0] * km, d[1] * km, d[2] * km };

    memcpy(t_scratch, data, bytes);

    int verified = 0;
    for (int i = 0; i < layout->count; ++i)
    {
        const Site& s = layout->sites[i];
        if (s.offset + (s.kind == SITE_POS ? 12u : 64u) > bytes)
            continue;

        const float* orig = reinterpret_cast<const float*>(src + s.offset);
        float* m = reinterpret_cast<float*>(t_scratch + s.offset);

        if (s.kind == SITE_FWD)
        {
            if (is_forward_camera(orig, cam))
            {
                apply_forward(m, dv);
                ++verified;
            }
        }
        else if (s.kind == SITE_INV)
        {
            if (is_inverse_camera(orig, cam))
            {
                apply_inverse(m, dv);
                ++verified;
            }
        }
        else if (is_camera_position(orig, cam))
        {
            m[0] += dv[0];
            m[1] += dv[1];
            m[2] += dv[2];
            ++verified;
        }
    }

    /* g_curr_to_prev_frame_ss_matrix (+752), TEST 193. S082 builds the motion
       vectors of pixels without their own velocity as (current NDC, depth) * S.
       For eye 1, S1 = inv(VP) T(d - d_prev) VP_prev, which is S0 only while the
       eye offset holds still - it rotates with the head, so turning left eye 1's
       vectors off by the offset's change (1-3 px at 2 m turning fast): DLSS threw
       its history away on thin bright detail - "horse hair flickers bright and
       black in the right eye, worse moving fast".
       S1 = C S0 with C = inv(VP) T(delta) VP = I + a (x) b, a = column 3 of the
       inverse (+688), b = delta * VP rows (+304). */
    if (bytes == 1760 && g_prevMainValid)
    {
        const double dl[3] = { static_cast<double>(dv[0]) - static_cast<double>(g_prevMainD[0]) * km,
                               static_cast<double>(dv[1]) - static_cast<double>(g_prevMainD[1]) * km,
                               static_cast<double>(dv[2]) - static_cast<double>(g_prevMainD[2]) * km };
        if (dl[0] != 0.0 || dl[1] != 0.0 || dl[2] != 0.0)
        {
            const float* inv = reinterpret_cast<const float*>(src + 688);
            const float* vp = reinterpret_cast<const float*>(src + 304);
            float* S = reinterpret_cast<float*>(t_scratch + 752);
            double bS[4] = {};
            for (int c = 0; c < 4; ++c)
                for (int k = 0; k < 4; ++k)
                {
                    const double b = dl[0] * vp[0 * 4 + k] + dl[1] * vp[1 * 4 + k] +
                                     dl[2] * vp[2 * 4 + k];
                    bS[c] += b * S[k * 4 + c];
                }
            for (int r = 0; r < 4; ++r)
                for (int c = 0; c < 4; ++c)
                    S[r * 4 + c] = static_cast<float>(S[r * 4 + c] + inv[r * 4 + 3] * bS[c]);
        }
    }

    if (g_vdef[v].zoom)
        zoom_upload(t_scratch, bytes, src, g_vdef[v], g_vdefPrev[v]);   /* TEST 1263: a focus view */

    if (e == nullptr)
        return false;

    if (e->shadow[v] == nullptr)
    {
        D3D11_BUFFER_DESC bd = {};
        bd.ByteWidth = bytes;
        bd.Usage = D3D11_USAGE_DEFAULT;
        bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;

        ID3D11Buffer* buf = nullptr;
        if (FAILED(dev->CreateBuffer(&bd, nullptr, &buf)) || buf == nullptr)
            return false;

        /* Owned by the buffer it shadows, so it dies with it; the table's
           reference is our own. */
        resource->SetPrivateDataInterface(g_vg.cbShadow[v], buf);
        e->shadow[v] = buf;
        e->bytes = bytes;
        BVR_INFO("Stereo: view %d's copy created for a %u-byte constant buffer "
                 "(%d camera site(s) verified in it).", v, bytes, verified);
    }

    const bool was = t_inDup;
    t_inDup = true;
    ctx->UpdateSubresource(e->shadow[v], 0, nullptr, t_scratch, 0, 0);
    t_inDup = was;

    if (group_live())
    {
        if (e->eye1[v] == nullptr)
            e->eye1[v] = static_cast<uint8_t*>(malloc(e->bytes));
        if (e->eye1[v] != nullptr)
        {
            memcpy(e->eye1[v], t_scratch, e->bytes);
            ++e->eye1Ver[v];
            e->eye1Frame[v] = g_frame;
        }
    }
    return true;
    });
    if (!all || e == nullptr)
        return;

    e->cameraFrame = g_frame;
    g_cCbCamera.fetch_add(1, std::memory_order_relaxed);
}

void stereo_on_update(ID3D11DeviceContext* c, ID3D11Resource* r, UINT sub,
                      const D3D11_BOX* box, const void* data, UINT rowPitch, UINT depthPitch)
{
    if (!g_active.load(std::memory_order_relaxed) || ignored() || c == nullptr ||
        r == nullptr || data == nullptr)
        return;

    SurfState s;
    if (!state_get(r, s))
        return;       /* no twin contents to keep in step */

    ResInfo ri;
    if (!res_info(r, ri) || ((s.div | s.sync) & sub_bit(ri, sub)) == 0)
        return;       /* untracked, or stale and re-synced in full anyway */

    each_view([&]() -> bool {
        ID3D11Resource* twin = twin_lookup(r);
        if (twin == nullptr)
            return false;
        t_inDup = true;
        c->UpdateSubresource(twin, sub, box, data, rowPitch, depthPitch);
        t_inDup = false;
        twin->Release();
        return true;
    });
    g_cCpuMirror.fetch_add(1, std::memory_order_relaxed);
}

/* ===========================================================================
   THE PER-MESH PREVIOUS-FRAME TRANSFORMS (TEST 183).

   TEST 182: "more aliasing on characters and horses in the right eye". The
   G-buffer writes a velocity for every dynamic mesh, and the reflection in the
   capture (S015 and ~30 others) shows how:

       current   = world position * g_viewproj_unjittered   (per_framef +304)
       previous  = object position * mesh_prev_frame_transform
       velocity  = current - previous (screen space)

   mesh_prev_frame_transform is a whole local -> previous-CLIP matrix, the
   previous camera baked in, stored per mesh in g_meshf1_buffer (t78: a 304-byte
   stride structured buffer, filled by Map(WRITE_DISCARD) on a dynamic buffer
   and CopySubresourceRegion'd into the default one the shaders read, once a
   frame). +304 gets the eye offset for eye 1; this buffer never did. So every
   dynamic mesh in eye 1 moved by the eye separation as far as its velocity
   said, DLSS/TAA rejected its history, and characters and horses aliased in
   that eye only - the AFR character-shimmer class of fault, in native stereo.

   The correction is exact and needs no inverse. The shader uses row vectors
   and a position with w = 1, and a world matrix is affine, so
       local * W * T(-d) * VP  =  local * (W * VP)  +  (-d, 0) * VP
   - only ROW 3 of each element's matrix changes, by the same row apply_forward
   takes off the main view. VP should be the previous frame's; the newest main
   view seen before the upload is used, and the difference is the eye offset
   times one frame's head rotation - under a millimetre of disparity.

   Offsets inside the element: mesh_prev_frame_transform at +128, row 3 at +176.
   =========================================================================== */
namespace {

/* ON THE GPU, NOT THE CPU (TEST 188). TEST 183 built the corrected copy on the
   CPU, from the bytes the engine had just written into its DYNAMIC buffer. The
   render-thread profiler then found that one memcpy at ~48% of the thread's
   time at 64 fps: reading 2.5 MB back out of write-mapped GPU memory is slow,
   whatever it looks like in the source. Nothing is read now. When the engine
   copies its dynamic buffer into the one the shaders read, the same copy goes
   into that buffer's twin - GPU to GPU - and a compute pass adds the row. */
const char kMeshCs[] = R"HLSL(
struct Elem
{
    float  head[32];   /* 128 bytes up to mesh_prev_frame_transform */
    float4 m[4];       /* +128; row 3 at +176 */
    float  tail[28];   /* +192 .. +304 */
};
RWStructuredBuffer<Elem> Buf : register(u0);
cbuffer P : register(b0) { float4 shift; float4 zoom; uint first; uint count; uint pad0; uint pad1; };

[numthreads(256, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= count) return;
    uint i = first + id.x;
    Buf[i].m[3] += shift;
    /* TEST 1263: a focus view's previous clip is zoomed too (M Z, unjittered),
       so its velocities come out in its own pixels */
    if (any(zoom != float4(1, 1, 0, 0)))
    {
        [unroll] for (uint r = 0; r < 4; ++r)
        {
            float4 row = Buf[i].m[r];
            row.x = zoom.x * row.x + zoom.z * row.w;
            row.y = zoom.y * row.y + zoom.w * row.w;
            Buf[i].m[r] = row;
        }
    }
}
)HLSL";

struct MeshParams
{
    float    shift[4];
    float    zoom[4];        /* TEST 1263: kx, ky, ox, oy; 1 1 0 0 = none */
    uint32_t first, count, pad0, pad1;
};

/* {3A8F2C71-5D4E-4B6A-8C9D-0E1F2A3B4C5D} - the twin's UAV, owned by the twin. */
const GUID kMeshUav = { 0x3a8f2c71, 0x5d4e, 0x4b6a, { 0x8c, 0x9d, 0x0e, 0x1f, 0x2a, 0x3b, 0x4c, 0x5d } };

ID3D11ComputeShader* g_meshCs = nullptr;
ID3D11Buffer*        g_meshCb = nullptr;
bool                 g_meshFailed = false;

std::atomic<uint64_t> g_cMeshApplied{0}, g_cMeshElems{0}, g_cMeshNoView{0}, g_cMeshRefused{0};

bool mesh_prev_enabled()
{
    static bool cached = true;
    static bool have = false;
    if (!have) { have = true; cached = config_bool("stereo_prev_transform", true); }
    return cached;
}

bool meshf1_desc(ID3D11Resource* r, D3D11_BUFFER_DESC& d)
{
    if (r == nullptr)
        return false;
    D3D11_RESOURCE_DIMENSION dim = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    r->GetType(&dim);
    if (dim != D3D11_RESOURCE_DIMENSION_BUFFER)
        return false;
    static_cast<ID3D11Buffer*>(r)->GetDesc(&d);
    return d.StructureByteStride == kMeshf1Stride &&
           (d.MiscFlags & D3D11_RESOURCE_MISC_BUFFER_STRUCTURED) != 0 &&
           d.ByteWidth >= kMeshf1Stride && d.ByteWidth % kMeshf1Stride == 0;
}

bool mesh_prepare(ID3D11Device* dev)
{
    if (g_meshFailed)
        return false;
    if (g_meshCs != nullptr)
        return true;

    ID3DBlob* code = nullptr;
    ID3DBlob* err = nullptr;
    HRESULT hr = D3DCompile(kMeshCs, strlen(kMeshCs), "bvr_mesh_prev", nullptr, nullptr, "main",
                            "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &err);
    if (FAILED(hr) || code == nullptr)
    {
        BVR_ERR("Stereo motion vectors: shader compile failed (0x%08X) %s", hr,
                err ? static_cast<const char*>(err->GetBufferPointer()) : "");
        if (err) err->Release();
        if (code) code->Release();
        g_meshFailed = true;
        return false;
    }
    if (err) err->Release();
    hr = dev->CreateComputeShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &g_meshCs);
    code->Release();

    D3D11_BUFFER_DESC bd = {};
    bd.ByteWidth = sizeof(MeshParams);
    bd.Usage = D3D11_USAGE_DYNAMIC;
    bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    if (FAILED(hr) || FAILED(dev->CreateBuffer(&bd, nullptr, &g_meshCb)))
    {
        BVR_ERR("Stereo motion vectors: could not create the compute shader or its constants.");
        g_meshFailed = true;
        return false;
    }
    return true;
}

/* The twin of dst WITH an unordered-access view, created here on first need so
   the compute pass can write it. AddRef'd twin; the UAV is owned by the twin.
   A twin that cannot take a UAV comes back with *uavOut null: it still gets the
   plain copy, never left stale. */
ID3D11Resource* mesh_twin(ID3D11Device* dev, ID3D11Resource* dst, const D3D11_BUFFER_DESC& dd,
                          ID3D11UnorderedAccessView** uavOut)
{
    *uavOut = nullptr;
    ID3D11Resource* twin = twin_lookup(dst);
    if (twin == nullptr)
    {
        D3D11_BUFFER_DESC d = dd;
        d.Usage = D3D11_USAGE_DEFAULT;
        d.CPUAccessFlags = 0;
        d.BindFlags |= D3D11_BIND_UNORDERED_ACCESS;
        d.MiscFlags &= ~(D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX |
                         D3D11_RESOURCE_MISC_GDI_COMPATIBLE | D3D11_RESOURCE_MISC_SHARED_NTHANDLE);
        ID3D11Buffer* made = nullptr;
        if (FAILED(dev->CreateBuffer(&d, nullptr, &made)) || made == nullptr)
        {
            g_cTwinFail.fetch_add(1, std::memory_order_relaxed);
            return nullptr;
        }
        dst->SetPrivateDataInterface(g_vg.twinRes[t_view], made);
        g_cTwins.fetch_add(1, std::memory_order_relaxed);
        g_twinBytes.fetch_add(d.ByteWidth, std::memory_order_relaxed);
        twin = made;    /* keep the creation reference as the caller's */
    }

    ID3D11UnorderedAccessView* uav = nullptr;
    UINT size = sizeof(uav);
    if (SUCCEEDED(twin->GetPrivateData(kMeshUav, &size, &uav)) && uav != nullptr)
    {
        *uavOut = uav;  /* AddRef'd by GetPrivateData */
        return twin;
    }

    D3D11_BUFFER_DESC td = {};
    static_cast<ID3D11Buffer*>(twin)->GetDesc(&td);
    if ((td.BindFlags & D3D11_BIND_UNORDERED_ACCESS) == 0)
    {
        /* A twin made by the generic path before this one could run. */
        static bool warned = false;
        if (!warned)
        {
            warned = true;
            BVR_WARN("Stereo motion vectors: view %d's per-mesh transform buffer has a "
                     "twin without unordered access - it gets the plain copy, without the "
                     "motion-vector correction.", t_view);
        }
        return twin;
    }

    D3D11_UNORDERED_ACCESS_VIEW_DESC ud = {};
    ud.Format = DXGI_FORMAT_UNKNOWN;
    ud.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
    ud.Buffer.FirstElement = 0;
    ud.Buffer.NumElements = td.ByteWidth / kMeshf1Stride;
    if (FAILED(dev->CreateUnorderedAccessView(twin, &ud, &uav)) || uav == nullptr)
        return twin;
    twin->SetPrivateDataInterface(kMeshUav, uav);
    *uavOut = uav;      /* our creation reference */
    return twin;
}

/* The engine is copying its CPU-written per-mesh transforms (`src`, dynamic)
   into the buffer the shaders read (`dst`). The same copy goes into dst's twin,
   eye 1's row is added there, and dst becomes per-eye. True when handled - the
   caller must do nothing else with this copy. */
bool mesh_prev_copy(ID3D11DeviceContext* c, ID3D11Resource* dst, UINT dstSub, UINT x,
                    ID3D11Resource* src, const D3D11_BOX* box)
{
    if (!mesh_prev_enabled() || src == nullptr || dst == nullptr || dstSub != 0)
        return false;

    D3D11_BUFFER_DESC sd = {}, dd = {};
    if (!meshf1_desc(src, sd) || sd.Usage != D3D11_USAGE_DYNAMIC || !meshf1_desc(dst, dd))
        return false;

    const uint32_t left = box ? box->left : 0u;
    const uint32_t right = box ? box->right : sd.ByteWidth;
    if (right > sd.ByteWidth || left >= right || (right - left) % kMeshf1Stride != 0 ||
        x % kMeshf1Stride != 0 || static_cast<uint64_t>(x) + (right - left) > dd.ByteWidth)
    {
        g_cMeshRefused.fetch_add(1, std::memory_order_relaxed);
        return false;
    }

    if (!g_mainValid || !g_mainVpUValid)
    {
        g_cMeshNoView.fetch_add(1, std::memory_order_relaxed);
        return false;
    }

    ID3D11Device* dev = engine_device();
    if (dev == nullptr || !mesh_prepare(dev))
        return false;

    SurfState ds;
    state_get(dst, ds);
    const bool whole = x == 0 && (right - left) == dd.ByteWidth;

    /* TEST 1262: one corrected twin per view, each with its own offset. */
    MeshParams prm = {};
    bool handled = false, okAll = true;
    each_view([&]() -> bool {
    ID3D11UnorderedAccessView* uav = nullptr;
    ID3D11Resource* twin = mesh_twin(dev, dst, dd, &uav);
    if (twin == nullptr)
        return false;
    handled = true;

    /* b = (-d, 0) * VP, in double: VP carries a ~1 km battle origin. */
    const double km = view_offset(t_view);
    for (int k = 0; k < 4; ++k)
        prm.shift[k] = static_cast<float>(
            -(static_cast<double>(g_mainD[0]) * km * g_mainVpU[0 * 4 + k] +
              static_cast<double>(g_mainD[1]) * km * g_mainVpU[1 * 4 + k] +
              static_cast<double>(g_mainD[2]) * km * g_mainVpU[2 * 4 + k]));
    prm.first = x / kMeshf1Stride;
    prm.count = (right - left) / kMeshf1Stride;
    const ViewDef& vz = g_vdefPrev[t_view];   /* TEST 1280: a previous clip = last frame's box */
    prm.zoom[0] = vz.zoom ? vz.kx : 1.0f;
    prm.zoom[1] = vz.zoom ? vz.ky : 1.0f;
    prm.zoom[2] = vz.zoom ? vz.ox : 0.0f;
    prm.zoom[3] = vz.zoom ? vz.oy : 0.0f;

    const bool was = t_inDup;
    t_inDup = true;
    if (!whole && ((ds.div | ds.sync) & 1ull) == 0)
        c->CopyResource(twin, dst);      /* the rest of the buffer keeps what it has */

    /* Straight from the engine's source, GPU to GPU - nothing is read back. */
    c->CopySubresourceRegion(twin, 0, x, 0, 0, src, 0, box);

    bool ok = false;
    D3D11_MAPPED_SUBRESOURCE mapped = {};
    if (uav != nullptr && SUCCEEDED(c->Map(g_meshCb, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped)))
    {
        memcpy(mapped.pData, &prm, sizeof(prm));
        c->Unmap(g_meshCb, 0);

        ID3D11ComputeShader*       prevCs = nullptr;
        ID3D11Buffer*              prevCb = nullptr;
        ID3D11UnorderedAccessView* prevUav = nullptr;
        c->CSGetShader(&prevCs, nullptr, nullptr);
        c->CSGetConstantBuffers(0, 1, &prevCb);
        c->CSGetUnorderedAccessViews(0, 1, &prevUav);

        UINT zero = 0;
        c->CSSetShader(g_meshCs, nullptr, 0);
        c->CSSetConstantBuffers(0, 1, &g_meshCb);
        c->CSSetUnorderedAccessViews(0, 1, &uav, &zero);
        c->Dispatch((prm.count + 255) / 256, 1, 1);

        ID3D11UnorderedAccessView* nullUav = nullptr;
        c->CSSetUnorderedAccessViews(0, 1, &nullUav, &zero);
        c->CSSetShader(prevCs, nullptr, 0);
        c->CSSetConstantBuffers(0, 1, &prevCb);
        UINT counts = static_cast<UINT>(-1);
        c->CSSetUnorderedAccessViews(0, 1, &prevUav, &counts);
        if (prevCs)  prevCs->Release();
        if (prevCb)  prevCb->Release();
        if (prevUav) prevUav->Release();
        ok = true;
    }

    t_inDup = was;
    if (uav) uav->Release();
    twin->Release();
    okAll = okAll && ok;
    return ok;
    });
    if (!handled)
        return false;
    const bool ok = okAll;

    if (!ok)
    {
        /* The twin holds the uncorrected copy - eye 0's velocities, as before
           TEST 183 - rather than whatever it held last frame. */
        g_cMeshRefused.fetch_add(1, std::memory_order_relaxed);
    }
    else
    {
        g_cMeshApplied.fetch_add(1, std::memory_order_relaxed);
        g_cMeshElems.fetch_add(prm.count, std::memory_order_relaxed);
    }

    memset(&ds, 0, sizeof(ds));
    ds.div = 1ull;
    state_put(dst, ds);
    return true;
}

} // namespace

/* ===========================================================================
   THE READBACK THAT SERIALISES THE FRAME (TEST 185).

   With DLSS on, "GPU at 70%, fewer fps than without DLSS". The perf line had
   the render thread blocked 8-12 ms a frame in Map(READ), and the frame maps of
   the DLSS runs name the call: right after NGX evaluates, the game copies the
   1x1 R16_FLOAT exposure texture into a 1x1 STAGING texture, and maps that for
   reading at the very START of the next frame. The map waits for the GPU to
   finish the whole previous frame, so the CPU can never build frame N+1 while
   the GPU draws frame N: every frame runs CPU-then-GPU in series and the GPU
   idles for the CPU's half. Without DLSS the readback does not exist.

   So tiny staging readbacks are delayed: the copy lands in one of three staging
   textures of ours, attached to the game's, and the map is handed the newest of
   them the GPU has ALREADY finished (D3D11_MAP_FLAG_DO_NOT_WAIT), falling back
   to waiting only on the oldest. The exposure the game reads is a frame or two
   old, which nothing can see. stereo_readback_delay = 0 turns it off.
   =========================================================================== */
namespace {

/* {7E71A3B8-2C4D-4E5F-9A6B-1C2D3E4F5A60} .. 62 */
const GUID kRbSlot[3] = {
    { 0x7e71a3b8, 0x2c4d, 0x4e5f, { 0x9a, 0x6b, 0x1c, 0x2d, 0x3e, 0x4f, 0x5a, 0x60 } },
    { 0x7e71a3b8, 0x2c4d, 0x4e5f, { 0x9a, 0x6b, 0x1c, 0x2d, 0x3e, 0x4f, 0x5a, 0x61 } },
    { 0x7e71a3b8, 0x2c4d, 0x4e5f, { 0x9a, 0x6b, 0x1c, 0x2d, 0x3e, 0x4f, 0x5a, 0x62 } },
};
/* {7E71A3B8-2C4D-4E5F-9A6B-1C2D3E4F5A6F} */
const GUID kRbState = { 0x7e71a3b8, 0x2c4d, 0x4e5f, { 0x9a, 0x6b, 0x1c, 0x2d, 0x3e, 0x4f, 0x5a, 0x6f } };

struct RbState
{
    uint32_t next;
    uint32_t pad;
    uint64_t seq[3];     /* 0 = never written; higher = newer copy */
    uint64_t counter;
};

std::atomic<uint64_t> g_cRbCopies{0}, g_cRbFresh{0}, g_cRbWaited{0};

bool readback_enabled()
{
    static bool cached = true;
    static bool have = false;
    if (!have) { have = true; cached = config_bool("stereo_readback_delay", true); }
    return cached;
}

bool readback_candidate(ID3D11Resource* r, D3D11_TEXTURE2D_DESC* out)
{
    if (!g_active.load(std::memory_order_relaxed) || r == nullptr || !readback_enabled())
        return false;
    D3D11_RESOURCE_DIMENSION dim = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    r->GetType(&dim);
    if (dim != D3D11_RESOURCE_DIMENSION_TEXTURE2D)
        return false;
    D3D11_TEXTURE2D_DESC d = {};
    static_cast<ID3D11Texture2D*>(r)->GetDesc(&d);
    if (d.Usage != D3D11_USAGE_STAGING || (d.CPUAccessFlags & D3D11_CPU_ACCESS_READ) == 0 ||
        d.CPUAccessFlags & D3D11_CPU_ACCESS_WRITE || d.MipLevels != 1 || d.ArraySize != 1 ||
        static_cast<uint64_t>(d.Width) * d.Height > 64u * 64u)
        return false;
    if (out) *out = d;
    return true;
}

ID3D11Texture2D* rb_slot(ID3D11Resource* r, int i)
{
    ID3D11Texture2D* t = nullptr;
    UINT size = sizeof(t);
    if (SUCCEEDED(r->GetPrivateData(kRbSlot[i], &size, &t)) && t != nullptr)
        return t;   /* AddRef'd */
    return nullptr;
}

} // namespace

ID3D11Resource* stereo_readback_copy_dst(ID3D11Resource* dst)
{
    D3D11_TEXTURE2D_DESC d = {};
    if (ignored() || !readback_candidate(dst, &d))
        return dst;

    ID3D11Device* dev = engine_device();
    if (dev == nullptr)
        return dst;

    RbState st = {};
    UINT size = sizeof(st);
    if (FAILED(dst->GetPrivateData(kRbState, &size, &st)) || size != sizeof(st))
    {
        memset(&st, 0, sizeof(st));
        for (int i = 0; i < 3; ++i)
        {
            ID3D11Texture2D* t = nullptr;
            if (FAILED(dev->CreateTexture2D(&d, nullptr, &t)) || t == nullptr)
                return dst;
            dst->SetPrivateDataInterface(kRbSlot[i], t);
            t->Release();       /* the private data holds it */
        }
    }

    const uint32_t i = st.next % 3;
    ID3D11Texture2D* slot = rb_slot(dst, static_cast<int>(i));
    if (slot == nullptr)
        return dst;
    slot->Release();            /* dst holds it for as long as the call needs it */

    st.seq[i] = ++st.counter;
    st.next = (i + 1) % 3;
    dst->SetPrivateData(kRbState, sizeof(st), &st);
    g_cRbCopies.fetch_add(1, std::memory_order_relaxed);
    return slot;
}

ID3D11Resource* stereo_readback_map(ID3D11DeviceContext* c, ID3D11Resource* r, UINT sub,
                                    D3D11_MAP type, UINT flags, D3D11_MAPPED_SUBRESOURCE* m,
                                    StereoMapFn origMap, HRESULT* hr)
{
    if (c == nullptr || origMap == nullptr || hr == nullptr || sub != 0 ||
        (type != D3D11_MAP_READ) || !readback_candidate(r, nullptr))
        return nullptr;

    RbState st = {};
    UINT size = sizeof(st);
    if (FAILED(r->GetPrivateData(kRbState, &size, &st)) || size != sizeof(st))
        return nullptr;

    /* newest first */
    int order[3] = { 0, 1, 2 };
    for (int a = 0; a < 3; ++a)
        for (int b = a + 1; b < 3; ++b)
            if (st.seq[order[b]] > st.seq[order[a]])
            {
                const int t = order[a]; order[a] = order[b]; order[b] = t;
            }

    int oldest = -1;
    for (int k = 0; k < 3; ++k)
    {
        const int i = order[k];
        if (st.seq[i] == 0)
            continue;
        oldest = i;
        ID3D11Texture2D* slot = rb_slot(r, i);
        if (slot == nullptr)
            continue;
        const HRESULT h = origMap(c, slot, 0, type, flags | D3D11_MAP_FLAG_DO_NOT_WAIT, m);
        slot->Release();
        if (SUCCEEDED(h))
        {
            *hr = h;
            g_cRbFresh.fetch_add(1, std::memory_order_relaxed);
            return slot;
        }
    }

    if (oldest < 0)
        return nullptr;
    ID3D11Texture2D* slot = rb_slot(r, oldest);
    if (slot == nullptr)
        return nullptr;
    slot->Release();
    *hr = origMap(c, slot, 0, type, flags, m);
    g_cRbWaited.fetch_add(1, std::memory_order_relaxed);
    return SUCCEEDED(*hr) ? slot : nullptr;
}

// --- TEST 425: the strip the lens never shows -------------------------------
//
// symmetric_fov renders both eyes through one frustum that CONTAINS each eye's
// asymmetric one - on the PSVR2 +-64.7 deg, where an eye only sees 47.4 deg
// toward the nose. That strip is drawn, shaded and lit and never displayed.
// Each view-dependent draw is scissored to the eye it is drawn for: the
// engine's eye loses its nasal edge and the re-issue loses the mirror one.
//
// A scissor, not a depth mask: nothing is written, so no twin re-sync can
// carry one eye's strip into the other, and the strip's depth stays at the
// clear (far), which is what the depth layer hands SteamVR. The guard keeps
// SteamVR's reprojection and the image latch inside what was drawn.
// Exposure: the histogram (system_postfx_eye_adaptation) trims its darkest 70%,
// where an undrawn strip lands.

namespace {

bool mask_enabled()
{
    static const bool on = config_bool("stereo_fov_mask", false);
    return on;
}

/* NDC x past which the drawn eye's nasal side is never seen, or >= 1 when there
   is nothing to cut. Once per frame. */
float mask_cut()
{
    static uint64_t frame = ~0ull;
    static float cut = 2.0f;
    if (frame == g_frame)
        return cut;
    frame = g_frame;
    cut = 2.0f;

    static const float guard = config_float("stereo_fov_mask_guard_deg", 10.0f) * 0.0174533f;

    const float nasal = g_maskNasalTan.load(std::memory_order_relaxed);
    float l = 0.0f, r = 0.0f, u = 0.0f, d = 0.0f;
    if (!(nasal > 0.0f) || !vp_measured_tangents(&l, &r, &u, &d))
        return cut;
    const float half = fabsf(r);
    /* Only the symmetric frustum native stereo is built on. */
    if (!(half > 0.0f) || fabsf(fabsf(l) - half) > 0.01f * half)
        return cut;
    const float edge = atanf(nasal) + guard;
    if (edge < 1.55f)
        cut = tanf(edge) / half;
    return cut;
}

/* The scissor-enabled copy of `rs` (null = the default state), AddRef'd, or
   null when the engine scissors this state itself. Kept on the state, so it
   goes when the state does. */
ID3D11RasterizerState* scissor_clone(ID3D11DeviceContext* c, ID3D11RasterizerState* rs)
{
    static ID3D11RasterizerState* defClone = nullptr;   /* the default state's, kept */

    if (rs != nullptr)
    {
        UINT size = sizeof(void*);
        IUnknown* held = nullptr;
        if (SUCCEEDED(rs->GetPrivateData(kScissorClone, &size, &held)) && held != nullptr)
            return static_cast<ID3D11RasterizerState*>(held);   /* AddRef'd by the get */
        BYTE own = 0;
        size = 1;
        if (SUCCEEDED(rs->GetPrivateData(kScissorOwn, &size, &own)) && own != 0)
            return nullptr;
    }
    else if (defClone != nullptr)
    {
        defClone->AddRef();
        return defClone;
    }

    D3D11_RASTERIZER_DESC desc = {};
    if (rs != nullptr)
    {
        rs->GetDesc(&desc);

        /* A D3D11.1 state with a forced sample count would lose it in a copy
           made from the base description - left alone, like a scissored one. */
        bool forced = false;
        ID3D11RasterizerState1* rs1 = nullptr;
        if (SUCCEEDED(rs->QueryInterface(__uuidof(ID3D11RasterizerState1),
                                         reinterpret_cast<void**>(&rs1))) && rs1 != nullptr)
        {
            D3D11_RASTERIZER_DESC1 d1 = {};
            rs1->GetDesc1(&d1);
            forced = d1.ForcedSampleCount != 0;
            rs1->Release();
        }

        if (desc.ScissorEnable || forced)
        {
            const BYTE own = 1;
            rs->SetPrivateData(kScissorOwn, 1, &own);
            return nullptr;
        }
    }
    else
    {
        desc.FillMode = D3D11_FILL_SOLID;
        desc.CullMode = D3D11_CULL_BACK;
        desc.DepthClipEnable = TRUE;
    }
    desc.ScissorEnable = TRUE;

    ID3D11Device* dev = nullptr;
    c->GetDevice(&dev);
    ID3D11RasterizerState* clone = nullptr;
    const bool ok = dev != nullptr && SUCCEEDED(dev->CreateRasterizerState(&desc, &clone));
    if (dev) dev->Release();
    if (!ok || clone == nullptr)
        return nullptr;

    if (rs != nullptr)
        rs->SetPrivateDataInterface(kScissorClone, clone);   /* rs holds one ref */
    else
    {
        defClone = clone;
        clone->AddRef();
    }
    return clone;
}

/* A viewport shaped like the eye is the camera's projection; shadow maps,
   cube faces, lookup tables and atlases are not. TEST 425 and 427. */
bool eye_viewport(ID3D11DeviceContext* c, D3D11_VIEWPORT& vp)
{
    vp = {};
    UINT n = 1;
    c->RSGetViewports(&n, &vp);
    const float aspect = g_maskEyeAspect.load(std::memory_order_relaxed);
    if (n == 0 || vp.Width < 256.0f || vp.Height < 64.0f || !(aspect > 0.0f) ||
        fabsf(vp.Width / vp.Height - aspect) > 0.02f * aspect)
        return false;
    auto is = [&](uint32_t w, uint32_t h) {
        return w != 0 && fabsf(vp.Width - w) <= 2.0f && fabsf(vp.Height - h) <= 2.0f;
    };
    return is(g_maskRenderW.load(std::memory_order_relaxed), g_maskRenderH.load(std::memory_order_relaxed)) ||
           is(g_maskOutW.load(std::memory_order_relaxed), g_maskOutH.load(std::memory_order_relaxed));
}

/* Scissors the engine's eye before the original draw runs; stereo_bind moves
   the rect to the other eye and stereo_end puts the engine's state back. */
void mask_apply(ID3D11DeviceContext* c, StereoOp& op)
{
    const int side = g_drawnSide.load(std::memory_order_relaxed);
    const float cut = mask_cut();
    if (side == 0 || !(cut < 0.98f))
        return;

    D3D11_VIEWPORT vp;
    if (!eye_viewport(c, vp))
    {
        g_cMaskShape.fetch_add(1, std::memory_order_relaxed);
        return;
    }

    ID3D11RasterizerState* rs = nullptr;
    c->RSGetState(&rs);
    ID3D11RasterizerState* clone = scissor_clone(c, rs);
    if (clone == nullptr)
    {
        if (rs) rs->Release();
        g_cMaskEngineScissor.fetch_add(1, std::memory_order_relaxed);
        return;
    }

    op.maskSaved = 0;
    c->RSGetScissorRects(&op.maskSaved, nullptr);
    if (op.maskSaved > D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE)
        op.maskSaved = D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;
    if (op.maskSaved != 0)
        c->RSGetScissorRects(&op.maskSaved, op.maskSavedRects);

    const LONG x0 = static_cast<LONG>(vp.TopLeftX);
    const LONG y0 = static_cast<LONG>(vp.TopLeftY);
    const LONG w = static_cast<LONG>(vp.Width);
    const LONG h = static_cast<LONG>(vp.Height);
    const LONG keep = static_cast<LONG>(ceilf(vp.Width * (1.0f + cut) * 0.5f));
    const D3D11_RECT leftEye  = { x0, y0, x0 + keep, y0 + h };       /* loses its right edge */
    const D3D11_RECT rightEye = { x0 + w - keep, y0, x0 + w, y0 + h }; /* loses its left */
    op.maskRect[0] = side > 0 ? leftEye : rightEye;
    op.maskRect[1] = side > 0 ? rightEye : leftEye;

    op.maskRs = rs;                     /* held until stereo_end */
    c->RSSetState(clone);
    clone->Release();                   /* the context and rs keep it alive */
    c->RSSetScissorRects(1, &op.maskRect[0]);
    op.masked = true;
    g_cMasked.fetch_add(1, std::memory_order_relaxed);
}

void mask_restore(ID3D11DeviceContext* c, StereoOp& op)
{
    if (!op.masked)
        return;
    c->RSSetState(op.maskRs);
    c->RSSetScissorRects(op.maskSaved, op.maskSaved != 0 ? op.maskSavedRects : nullptr);
    if (op.maskRs) op.maskRs->Release();
    op.maskRs = nullptr;
    op.masked = false;
}

} // namespace

void stereo_set_eye_fov(float nasalTan, float eyeAspect, uint32_t renderW, uint32_t renderH, uint32_t outW, uint32_t outH)
{
    g_maskRenderW.store(renderW, std::memory_order_relaxed);
    g_maskRenderH.store(renderH, std::memory_order_relaxed);
    g_maskOutW.store(outW, std::memory_order_relaxed);
    g_maskOutH.store(outH, std::memory_order_relaxed);
    g_maskNasalTan.store(nasalTan, std::memory_order_relaxed);
    g_maskEyeAspect.store(eyeAspect, std::memory_order_relaxed);
}


/* =============================================================================
 * GROUPED SECOND-EYE DRAWS (TEST 1250, plan part 1)
 *
 * Every duplicated draw today swaps the targets to the twins and back around
 * itself: ~2,200 swaps a frame in a 200 v 200 battle. Nearly all of them sit in
 * runs that share one target set, where the only things between draws are state
 * changes and constant-buffer uploads. So the second eye's draws of a run are
 * RECORDED (every binding the draw reads, constants as snapshots of the bytes the
 * GPU saw) and replayed in one block when anything else is about to happen -
 * "flush". The rule and its hazard audit are tools/stereo_replay.py --group.
 *
 * stereo_group_draws: 0 off (today, byte for byte), 1 DRY RUN - records and
 * snapshots are made and thrown away at the flush, the image path is today's;
 * it measures what recording costs and how the frame batches.
 *
 * COST (TEST 1251). The first dry run recorded 1,100 draws a frame for 1.3-2.3 ms
 * of render thread, ~2 fps: every record re-read all its bindings and made its
 * own snapshot buffer (a driver Map/Unmap each). Now
 *   - begin_op hands over what it already fetched to decide - shaders, declared
 *     constant buffers and textures (g_stash) - instead of releasing it;
 *   - snapshots are memcpy'd into a CPU arena and uploaded once per flush into one
 *     ring buffer, bound by offset (*SetConstantBuffers1 - needs the driver's
 *     ConstantBufferOffsetting and MapNoOverwriteOnDynamicConstantBuffer);
 *   - the per-buffer block lookup (GetPrivateData takes a lock) is cached for the
 *     frame, for records and for the ~1,600 constant-buffer writes a frame.
 *
 * Constants. While grouping is live the map shadow is on for every GPU and hands
 * the engine a persistent block of ours per buffer (CbBlock), so the latest bytes
 * are always there to snapshot without reading the driver's memory. A buffer we
 * have no bytes for is bound as is and PINNED: the next write to it flushes first.
 * The second eye's camera copies are rewritten in place, so they are snapshotted
 * from the bytes stereo_on_cb_upload keeps.
 * ========================================================================== */
namespace {

/* {7E3A51C2-4D18-4F6B-A2C9-8B1D6E0F3A74} */
const GUID kGroupBlock = { 0x7e3a51c2, 0x4d18, 0x4f6b, { 0xa2, 0xc9, 0x8b, 0x1d, 0x6e, 0x0f, 0x3a, 0x74 } };

enum GroupWhy : int { GW_TARGETS, GW_NOT_VD, GW_REFUSED, GW_DISPATCH, GW_RESYNC, GW_CAPACITY,
                      GW_UNRECORDABLE, GW_CLEAR, GW_COPY, GW_MIPS, GW_MAP, GW_UPDATE, GW_PINNED,
                      GW_NGX, GW_TWIN, GW_PRESENT, GW_COUNT };
const char* const kGroupWhy[GW_COUNT] = {
    "targets", "not view-dependent", "refused", "dispatch", "twin re-sync", "capacity",
    "unrecordable", "clear", "copy", "mips", "map write", "update", "pinned cb", "DLSS",
    "twin read", "present" };

int group_mode()
{
    static const int m = static_cast<int>(config_float("stereo_group_draws", 0.0f));
    return m;
}

std::atomic<bool> g_groupOn{ true };      /* the toggle file / A-B timer */

/* The engine's constant buffer as grouping knows it. Held by the buffer
   (SetPrivateDataInterface), so it dies with it. Render thread only, except the
   refcount. */
struct CbBlock final : IUnknown
{
    volatile LONG refs = 1;
    uint32_t      epoch = 0;        /* g_groupEpoch when ver / hasBytes were last kept */
    uint32_t      ver = 0;          /* bumped by every write */
    bool          hasBytes = false; /* data[] holds version ver */
    uint32_t      bytes = 0;
    uint8_t*      data = nullptr;
    uint64_t      snapBatch = 0;    /* version snapVer is in this batch's arena at snapOff */
    uint32_t      snapVer = 0;
    uint32_t      snapOff = 0;
    uint64_t      pinBatch = 0;     /* a record of this batch binds the buffer itself */

    ~CbBlock() { free(data); }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override
    {
        if (out == nullptr)
            return E_POINTER;
        if (iid == __uuidof(IUnknown))
        {
            *out = static_cast<IUnknown*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(InterlockedIncrement(&refs)); }
    ULONG STDMETHODCALLTYPE Release() override
    {
        const LONG r = InterlockedDecrement(&refs);
        if (r == 0)
            delete this;
        return static_cast<ULONG>(r);
    }
};

CbBlock* cb_block_attached(ID3D11Resource* r)
{
    IUnknown* u = nullptr;
    UINT size = sizeof(u);
    if (SUCCEEDED(r->GetPrivateData(kGroupBlock, &size, &u)) && u != nullptr)
    {
        u->Release();             /* AddRef'd by GetPrivateData; the buffer keeps it */
        return static_cast<CbBlock*>(u);
    }
    CbBlock* b = new (std::nothrow) CbBlock();
    if (b == nullptr)
        return nullptr;
    const HRESULT hr = r->SetPrivateDataInterface(kGroupBlock, b);
    b->Release();
    return SUCCEEDED(hr) ? b : nullptr;
}

/* buffer -> block. The entry HOLDS the buffer, so its address cannot be handed
   to another buffer while cached - which is why it can live across frames.
   TEST 1254: 512 slots emptied every frame missed constantly in a 1,250-draw
   frame (constant writes ~1 ms); now 4096 two-way slots, emptied only when
   grouping stops. */
struct CbCacheEntry { ID3D11Resource* r; CbBlock* b; };
constexpr size_t kCbCache = 4096;
CbCacheEntry g_cbCache[kCbCache] = {};
std::atomic<uint64_t> g_gCbMiss{0};

size_t cb_cache_slot(const void* r)
{
    uintptr_t h = reinterpret_cast<uintptr_t>(r);
    h ^= h >> 17;
    return (h >> 4) & (kCbCache - 2);           /* even: the pair is slot, slot + 1 */
}

CbBlock* cb_cached(ID3D11Resource* r)
{
    const size_t i = cb_cache_slot(r);
    if (g_cbCache[i].r == r) return g_cbCache[i].b;
    if (g_cbCache[i + 1].r == r) return g_cbCache[i + 1].b;
    return nullptr;
}

/* The block of a resource known to be a constant buffer; created on first use. */
CbBlock* cb_block(ID3D11Resource* r)
{
    if (CbBlock* hit = cb_cached(r))
        return hit;
    g_gCbMiss.fetch_add(1, std::memory_order_relaxed);
    CbBlock* b = cb_block_attached(r);
    if (b == nullptr)
        return nullptr;
    /* The pair's newer entry moves to the second slot; the older one leaves. */
    const size_t i = cb_cache_slot(r);
    if (g_cbCache[i + 1].r != nullptr)
        g_cbCache[i + 1].r->Release();
    g_cbCache[i + 1] = g_cbCache[i];
    r->AddRef();
    g_cbCache[i] = { r, b };
    return b;
}

void cb_cache_clear()
{
    for (auto& e : g_cbCache)
    {
        if (e.r != nullptr)
            e.r->Release();
        e = {};
    }
}

struct GroupBind
{
    IUnknown* p;                    /* held; null for a ring constant buffer */
    uint32_t  off;                  /* ring: byte offset in the batch's arena */
    uint32_t  bytes;                /* ring: the snapshot's size */
    uint8_t   stage;
    uint8_t   kind;                 /* 0 constant buffer, 1 texture, 2 sampler, 3 ring constants */
    uint8_t   slot;
    uint8_t   view;                 /* TEST 1262: 0 every view, else only that view's replay */
};

/* What begin_op fetched for the draw it is deciding on, handed over instead of
   released while grouping is live: shaders, sampler masks, the declared
   constant buffers (kind 0) and textures (kind 1). Render thread only. */
constexpr uint32_t kStashMax = 384;
struct GroupStash
{
    bool               on = false;
    bool               overflow = false;
    ID3D11DeviceChild* sh[5] = {};
    uint32_t           smp[5] = {};
    /* What each stage's shader is KNOWN to declare (0 when its declaration is
       unknown): a declared slot left empty is replayed as empty, not as whatever
       the previous record bound there. */
    uint32_t           cbDecl[5] = {};
    uint64_t           tDecl[5][2] = {};
    uint32_t           smpDecl[5] = {};
    uint32_t           n = 0;
    GroupBind          e[kStashMax];
};
GroupStash g_stash;

void stash_begin()
{
    g_stash.on = true;
    g_stash.overflow = false;
    g_stash.n = 0;
    for (int i = 0; i < 5; ++i)
    {
        g_stash.sh[i] = nullptr;
        g_stash.smp[i] = 0;
        g_stash.cbDecl[i] = g_stash.smpDecl[i] = 0;
        g_stash.tDecl[i][0] = g_stash.tDecl[i][1] = 0;
    }
}

/* Takes over the caller's reference. */
void stash_push(IUnknown* p, int stage, int kind, int slot)
{
    if (g_stash.n >= kStashMax)
    {
        g_stash.overflow = true;
        p->Release();
        return;
    }
    g_stash.e[g_stash.n++] = { p, 0, 0, static_cast<uint8_t>(stage), static_cast<uint8_t>(kind),
                               static_cast<uint8_t>(slot), 0 };
}

void stash_end()
{
    if (!g_stash.on)
        return;
    for (uint32_t i = 0; i < g_stash.n; ++i)
        if (g_stash.e[i].p != nullptr)
            g_stash.e[i].p->Release();
    for (auto& s : g_stash.sh)
        if (s != nullptr)
        {
            s->Release();
            s = nullptr;
        }
    g_stash.n = 0;
    g_stash.on = false;
}

/* ponytail: 8 vertex buffers and 4 viewports/scissors - the engine binds 5 and 1
   in every capture (TEST 1250); a draw with more would lose the rest. */
constexpr UINT kGroupVb = 8;
constexpr UINT kGroupVp = 4;

/* Everything one draw reads, held. Replayed with the batch's twin targets. */
struct GroupRec
{
    ID3D11InputLayout*       il;
    D3D11_PRIMITIVE_TOPOLOGY topo;
    ID3D11Buffer*            vb[kGroupVb];
    UINT                     vbStride[kGroupVb];
    UINT                     vbOff[kGroupVb];
    ID3D11Buffer*            ib;
    DXGI_FORMAT              ibFmt;
    UINT                     ibOff;
    ID3D11DeviceChild*       sh[5];
    ID3D11RasterizerState*   rs;
    ID3D11BlendState*        bs;
    FLOAT                    blend[4];
    UINT                     sampleMask;
    ID3D11DepthStencilState* dss;
    UINT                     stencilRef;
    UINT                     nVp;
    UINT                     nSc;
    D3D11_VIEWPORT           vp[kGroupVp];
    D3D11_RECT               sc[kGroupVp];
    bool                     vrs;
    bool                     masked;        /* TEST 1263: sc[0] is the eye-1 strip */
    uint32_t                 bind0;
    uint32_t                 nBind;
    uint8_t                  kind;          /* StereoDrawKind */
    void*                    fn;            /* the hook's trampoline */
    UINT                     a[5];
    ID3D11Buffer*            argBuf[kStereoMaxViews];   /* indirect: view v's arguments [v-1], held */
};

struct GroupBatch
{
    bool                       open = false;
    uint64_t                   id = 1;
    DWORD                      thread = 0;
    ID3D11DeviceContext*       ctx = nullptr;     /* the engine's, not held */
    ID3D11RenderTargetView*    rtv[kStereoOutSlots] = {};
    ID3D11DepthStencilView*    dsv = nullptr;
    ID3D11RenderTargetView*    trtv[kStereoOutSlots] = {};
    ID3D11DepthStencilView*    tdsv = nullptr;
    ID3D11RenderTargetView*    mtrtv[kStereoMaxViews - 1][kStereoOutSlots] = {};   /* views 2..N */
    ID3D11DepthStencilView*    mtdsv[kStereoMaxViews - 1] = {};
    uint32_t                   nRec = 0;
    bool                       deferred = false;  /* eye 1 replays at the flush (TEST 1252) */
    bool                       tiny = false;      /* TEST 1263: 1x1 targets - focus views copy */
    uint8_t                    shaft = 0;         /* TEST 1267: sun shaft batch - focus views skip or crop */
    bool                       verify = false;    /* immediate, plus a replay into a scratch to compare */
    float                      smpExtra = 0.0f;   /* TEST 1310: the outer views' extra mip bias, 0 = none */
    bool                       smpSet = false;    /* TEST 1310: a twin went onto the context */
};

constexpr uint32_t kGroupMaxRec = 1024;
GroupBatch             g_batch;
std::vector<GroupRec>  g_recs;
std::vector<GroupBind> g_binds;
uint32_t               g_nBind = 0;

/* The batch's constant snapshots, 256-byte aligned (the offset-binding unit),
   uploaded into g_ring in one Map at the flush. */
std::vector<uint8_t> g_arena;
uint32_t             g_arenaUsed = 0;
constexpr uint32_t   kRingBytes = 8u << 20;
constexpr uint32_t   kArenaMax = kRingBytes / 4;
ID3D11Buffer*        g_ring = nullptr;      /* held for the process */
ID3D11DeviceContext1* g_ctx1 = nullptr;     /* the engine context's 11.1 face, held */

/* TEST 1310: THE OUTER VIEWS' TEXTURES AT THE HEADSET'S MIP LEVEL.
   Every quad view renders the same pixel count, so the outer (the whole eye,
   shown 1/quad_scale bigger than it renders) picks mips log2(1/scale) coarser
   than the box: alpha-tested grass thins out (its tone changes), normal maps
   flatten (corner shading). The engine's DLSS-biased samplers (MipLODBias != 0,
   not comparison) get a twin at bias + quad_outer_mip_match * log2(scale).
   Deferred batches bind the twin for views 0 and 1 and the engine's own for the
   focus views; the engine's own goes back at the flush, so shadows, UI and
   ungrouped draws never see a twin. Pixel shaders only (the materials). */
struct SmpTwin { ID3D11SamplerState* orig; ID3D11SamplerState* twin; float extra; };
constexpr int kSmpTwinMax = 64;
SmpTwin g_smpTwin[kSmpTwinMax];      /* both held for the process; render thread only */
int     g_nSmpTwin = 0;

/* TEST 1350: default 0. Native mips on a 1/scale-res image are point samples of
   detail the outer cannot show - it aliased ("no LOD", far ground sharper and
   grainier than the box, more specular sparkle). The outer is the box image at
   lower res; its own DLSS-biased mips are exactly that.
   TEST 1351: but FOLIAGE is cut out by its alpha (SDF clip in the prepass, the
   threshold off CalculateLevelOfDetail): at the outer's mips leaves and trees
   melt into blobs - a "low LOD" look. quad_outer_mip_match: 2 (default) = foliage
   draws only (material id 6-9, the stencil ref's low nibble, as SAO reads it),
   1 = every draw (1310), 0 = none. The bias is the BOX's density now, log2(box),
   so the outer's foliage samples exactly the square's mip. */
int smp_mode()
{
    static const int m = std::clamp(static_cast<int>(config_float("quad_outer_mip_match", 2.0f)), 0, 2);
    return m;
}

float smp_outer_extra()
{
    if (!quad_live() || smp_mode() == 0 || g_vdef[2].kx <= 1.001f)
        return 0.0f;
    return roundf(log2f(1.0f / g_vdef[2].kx) * 20.0f) / 20.0f;   /* < 0: finer */
}

ID3D11SamplerState* smp_make_twin(ID3D11DeviceContext* c, ID3D11SamplerState* p, float extra)
{
    D3D11_SAMPLER_DESC d = {};
    p->GetDesc(&d);
    if (d.MipLODBias == 0.0f || d.MaxLOD <= 0.0f || D3D11_DECODE_IS_COMPARISON_FILTER(d.Filter))
        return nullptr;
    const float engine = d.MipLODBias;
    d.MipLODBias = (std::max)(-16.0f, (std::min)(15.99f, engine + extra));
    ID3D11Device* dev = nullptr;
    c->GetDevice(&dev);
    ID3D11SamplerState* t = nullptr;
    if (dev == nullptr || FAILED(dev->CreateSamplerState(&d, &t)))
        t = nullptr;
    if (dev) dev->Release();
    static int said = 0;
    if (t != nullptr && said++ < 8)
        BVR_INFO("Quad views (TEST 1310): sampler %p (filter 0x%X, bias %.2f) -> outer twin %p at "
                 "bias %.2f.", static_cast<void*>(p), static_cast<unsigned>(d.Filter), engine,
                 static_cast<void*>(t), d.MipLODBias);
    return t;
}

/* The sampler view `view` binds for p (the engine's, or a twin read back off
   the context): outer views the twin, focus views the engine's own. */
ID3D11SamplerState* smp_for_view(ID3D11DeviceContext* c, ID3D11SamplerState* p, int view, float extra)
{
    if (p == nullptr || extra == 0.0f)
        return p;
    const bool focus = g_vdef[view].zoom;
    for (int i = 0; i < g_nSmpTwin; ++i)
    {
        SmpTwin& t = g_smpTwin[i];
        if (t.twin == p)
            return focus ? t.orig : p;
        if (t.orig != p)
            continue;
        if (t.twin != nullptr && t.extra != extra)
        {
            t.twin->Release();        /* a held record or binding keeps it alive */
            t.twin = smp_make_twin(c, p, extra);
            t.extra = extra;
        }
        return focus || t.twin == nullptr ? p : t.twin;
    }
    if (g_nSmpTwin >= kSmpTwinMax)
        return p;                     /* ponytail: 64 engine samplers; it makes ~24 */
    p->AddRef();
    g_smpTwin[g_nSmpTwin++] = { p, smp_make_twin(c, p, extra), extra };
    return focus || g_smpTwin[g_nSmpTwin - 1].twin == nullptr ? p : g_smpTwin[g_nSmpTwin - 1].twin;
}

/* TEST 1351: a record's extra bias - all draws, or foliage only (the stencil
   ref carries the material id: 6 flora, 7/9 billboards, 8 grass). */
template <typename R>
float rec_smp_extra(const R& r, float e)
{
    if (e == 0.0f || smp_mode() == 1)
        return e;
    /* how far toward the box's mip: 1 = the box's, 0.5 halfway (thin far blades
       alias less at the outer's pixel size) */
    static const float amount = std::clamp(config_float("quad_foliage_mip", 1.0f), 0.0f, 1.0f);
    const UINT id = r.stencilRef & 15u;
    return id >= 6u && id <= 9u ? roundf(e * amount * 20.0f) / 20.0f : 0.0f;
}

/* smp_for_view, or with no extra the engine's own (a record may have read a
   twin a foliage draw left on the context). */
ID3D11SamplerState* smp_map(ID3D11DeviceContext* c, ID3D11SamplerState* p, int view, float rx)
{
    if (rx != 0.0f)
        return smp_for_view(c, p, view, rx);
    for (int i = 0; p != nullptr && i < g_nSmpTwin; ++i)
        if (g_smpTwin[i].twin == p)
            return g_smpTwin[i].orig;
    return p;
}

/* Puts the engine's own samplers back over any twin left on the context. */
void smp_restore(ID3D11DeviceContext* c)
{
    ID3D11SamplerState* s[D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT] = {};
    c->PSGetSamplers(0, D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT, s);
    for (UINT i = 0; i < D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT; ++i)
    {
        if (s[i] == nullptr)
            continue;
        for (int k = 0; k < g_nSmpTwin; ++k)
            if (g_smpTwin[k].twin == s[i])
            {
                c->PSSetSamplers(i, 1, &g_smpTwin[k].orig);
                break;
            }
        s[i]->Release();
    }
}
uint32_t             g_ringHead = kRingBytes;   /* the first upload DISCARDs */

std::atomic<uint64_t> g_gRecords{0}, g_gBatches{0}, g_gLargest{0}, g_gImmediate{0}, g_gUnrec{0};
std::atomic<uint64_t> g_gSnap{0}, g_gSnapCam{0}, g_gSnapBytes{0}, g_gPinned{0}, g_gRingWraps{0};
std::atomic<uint64_t> g_gRingFail{0}, g_gCrossThread{0}, g_tGroupRec{0}, g_tGroupFlush{0};
std::atomic<uint64_t> g_tGroupWrite{0};
std::atomic<uint64_t> g_gWhy[GW_COUNT] = {};

uint32_t arena_put(const uint8_t* src, uint32_t n)
{
    const uint32_t at = g_arenaUsed;
    const uint32_t size = (n + 255u) & ~255u;
    if (g_arena.size() < at + size)
        g_arena.resize(std::max<size_t>(static_cast<size_t>(at) + size, g_arena.size() * 2 + 65536));
    memcpy(g_arena.data() + at, src, n);
    g_arenaUsed = at + size;
    g_gSnapBytes.fetch_add(n, std::memory_order_relaxed);
    return at;
}

/* Once: grouping needs offset binding and NO_OVERWRITE maps of a constant
   buffer. Without them it stays off. */
bool group_caps(ID3D11DeviceContext* c)
{
    static int ok = -1;
    if (ok >= 0)
        return ok == 1;
    ok = 0;
    ID3D11Device* dev = nullptr;
    c->GetDevice(&dev);
    D3D11_FEATURE_DATA_D3D11_OPTIONS o = {};
    if (dev != nullptr &&
        SUCCEEDED(dev->CheckFeatureSupport(D3D11_FEATURE_D3D11_OPTIONS, &o, sizeof(o))) &&
        o.ConstantBufferOffsetting && o.MapNoOverwriteOnDynamicConstantBuffer)
    {
        D3D11_BUFFER_DESC bd = {};
        bd.ByteWidth = kRingBytes;
        bd.Usage = D3D11_USAGE_DYNAMIC;
        bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (SUCCEEDED(dev->CreateBuffer(&bd, nullptr, &g_ring)) && g_ring != nullptr &&
            SUCCEEDED(c->QueryInterface(__uuidof(ID3D11DeviceContext1),
                                        reinterpret_cast<void**>(&g_ctx1))) && g_ctx1 != nullptr)
            ok = 1;
    }
    BVR_INFO("Stereo group (TEST 1250): constant-buffer offsetting %d, no-overwrite maps of "
             "constant buffers %d -> grouping %s.", o.ConstantBufferOffsetting,
             o.MapNoOverwriteOnDynamicConstantBuffer, ok ? "available (8 MB ring)" : "UNAVAILABLE, stays off");
    if (dev != nullptr)
        dev->Release();
    return ok == 1;
}

/* The arena into the ring: one Map. Returns the ring offset of arena byte 0. */
bool ring_upload(ID3D11DeviceContext* c, uint32_t* base)
{
    *base = 0;
    if (g_arenaUsed == 0)
        return true;
    D3D11_MAP type = D3D11_MAP_WRITE_NO_OVERWRITE;
    if (g_ringHead + g_arenaUsed > kRingBytes)
    {
        type = D3D11_MAP_WRITE_DISCARD;
        g_ringHead = 0;
        g_gRingWraps.fetch_add(1, std::memory_order_relaxed);
    }
    D3D11_MAPPED_SUBRESOURCE m = {};
    if (FAILED(vp_raw_map(c, g_ring, 0, type, 0, &m)) || m.pData == nullptr)
    {
        g_gRingFail.fetch_add(1, std::memory_order_relaxed), g_totRingFail.fetch_add(1, std::memory_order_relaxed);
        return false;
    }
    memcpy(static_cast<uint8_t*>(m.pData) + g_ringHead, g_arena.data(), g_arenaUsed);
    vp_raw_unmap(c, g_ring, 0);
    *base = g_ringHead;
    g_ringHead += g_arenaUsed;
    return true;
}

inline void rel(IUnknown* p) { if (p != nullptr) p->Release(); }

/* Takes over the caller's reference (p may be null for a ring bind). */
void push_bind(const GroupBind& b)
{
    if (g_binds.size() <= g_nBind)
        g_binds.resize(g_nBind + 256);
    g_binds[g_nBind++] = b;
}

void push_ring(int st, int slot, uint32_t off, uint32_t bytes, int view = 0)
{
    push_bind({ nullptr, off, bytes, static_cast<uint8_t>(st), 3, static_cast<uint8_t>(slot),
                static_cast<uint8_t>(view) });
}

void push_held(IUnknown* p, int st, int kind, int slot, int view = 0)
{
    push_bind({ p, 0, 0, static_cast<uint8_t>(st), static_cast<uint8_t>(kind), static_cast<uint8_t>(slot),
                static_cast<uint8_t>(view) });
}

void pin(CbBlock* blk)
{
    if (blk != nullptr)
        blk->pinBatch = g_batch.id;
    g_gPinned.fetch_add(1, std::memory_order_relaxed);
}

/* An engine constant buffer a recorded draw reads (reference taken over): its
   snapshot, or the buffer itself, pinned. */
void record_cb(int st, int slot, ID3D11Buffer* buf, int view = 0)
{
    CbBlock* blk = cb_block(buf);
    if (blk != nullptr && blk->hasBytes && blk->data != nullptr &&
        blk->epoch == g_groupEpoch.load(std::memory_order_relaxed))
    {
        if (blk->snapBatch != g_batch.id || blk->snapVer != blk->ver)
        {
            blk->snapOff = arena_put(blk->data, blk->bytes);
            blk->snapBatch = g_batch.id;
            blk->snapVer = blk->ver;
            g_gSnap.fetch_add(1, std::memory_order_relaxed);
        }
        push_ring(st, slot, blk->snapOff, blk->bytes, view);
        buf->Release();
        return;
    }
    pin(blk);
    push_held(buf, st, 0, slot, view);
}

/* A camera slot begin_op swapped: view v's bytes of this version (its copy
   `twin` when no bytes are kept). */
void record_camera(const StereoSwap& s, int v, void* twinCb)
{
    ID3D11Buffer* orig = static_cast<ID3D11Buffer*>(s.orig);
    CbEntry* e = cb_find(orig, false);
    if (e != nullptr && e->eye1[v] != nullptr && e->eye1Frame[v] == g_frame)
    {
        if (e->eye1SnapBatch[v] != g_batch.id || e->eye1SnapVer[v] != e->eye1Ver[v])
        {
            e->eye1SnapOff[v] = arena_put(e->eye1[v], e->bytes);
            e->eye1SnapBatch[v] = g_batch.id;
            e->eye1SnapVer[v] = e->eye1Ver[v];
            g_gSnapCam.fetch_add(1, std::memory_order_relaxed);
        }
        push_ring(s.stage, s.slot, e->eye1SnapOff[v], e->bytes, v);
        return;
    }
    pin(cb_block(orig));              /* the view's copy is rewritten with the engine's */
    IUnknown* twin = static_cast<IUnknown*>(twinCb);
    twin->AddRef();
    push_held(twin, s.stage, 0, s.slot, v);
}

void get_stage_samplers(ID3D11DeviceContext* c, int st, UINT lo, UINT n, ID3D11SamplerState** out)
{
    switch (st)
    {
    case 0: c->VSGetSamplers(lo, n, out); break;
    case 1: c->HSGetSamplers(lo, n, out); break;
    case 2: c->DSGetSamplers(lo, n, out); break;
    case 3: c->GSGetSamplers(lo, n, out); break;
    default: c->PSGetSamplers(lo, n, out); break;
    }
}

/* Fills g_recs[g_batch.nRec] from the stash and the live state - the engine's
   draw, about to run. Consumes the stash. False when it cannot be recorded. */
bool group_record(ID3D11DeviceContext* c, const StereoOp& op, bool vrsEye)
{
    if (!g_stash.on || g_stash.overflow || op.drawKind == SDK_NONE || op.drawFn == nullptr)
        return false;

    if (g_recs.size() <= g_batch.nRec)
        g_recs.resize(g_batch.nRec + 64);
    GroupRec& r = g_recs[g_batch.nRec];

    c->IAGetVertexBuffers(0, kGroupVb, r.vb, r.vbStride, r.vbOff);
    c->IAGetInputLayout(&r.il);
    c->IAGetPrimitiveTopology(&r.topo);
    c->IAGetIndexBuffer(&r.ib, &r.ibFmt, &r.ibOff);

    r.bind0 = g_nBind;
    for (uint32_t i = 0; i < g_stash.n; ++i)
    {
        GroupBind& s = g_stash.e[i];
        /* Shared textures only: begin_op keeps the diverged ones in op.swap. */
        if (s.kind == 0)
            record_cb(s.stage, s.slot, static_cast<ID3D11Buffer*>(s.p));
        else
            push_held(s.p, s.stage, 1, s.slot);
        s.p = nullptr;
    }
    g_stash.n = 0;

    /* Per view (TEST 1262): a diverged texture begin_op swapped is not in the
       stash (it kept the original) - bind that view's twin; a camera slot gets
       that view's bytes. One view: tags 1, exactly today's binds. */
    for (int v = 1; v <= g_viewCount; ++v)
    {
        for (int k = 0; k < op.nSwap; ++k)
        {
            const StereoSwap& w = op.swap[k];
            void* twin = v == 1 ? w.twin : op.more[v - 2].twin[k];
            if (w.isSrv)
            {
                if (twin != nullptr)
                {
                    static_cast<IUnknown*>(twin)->AddRef();
                    push_held(static_cast<IUnknown*>(twin), w.stage, 1, w.slot, v);
                }
            }
            else if ((w.pad & 1) && !g_vdef[v].zoom)
            {
                /* TEST 1263: a rider on a non-focus view - the engine's own bytes */
                static_cast<IUnknown*>(w.orig)->AddRef();
                record_cb(w.stage, w.slot, static_cast<ID3D11Buffer*>(w.orig), v);
            }
            else
                record_camera(w, v, twin);
        }
    }

    for (int st = 0; st < 5; ++st)
    {
        r.sh[st] = g_stash.sh[st];       /* the stash's reference */
        g_stash.sh[st] = nullptr;
        const uint32_t smm = g_stash.smp[st];
        if (r.sh[st] == nullptr || smm == 0)
            continue;
        const int lo = lowest_bit(smm), hi = highest_bit(smm);
        ID3D11SamplerState* s[D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT] = {};
        get_stage_samplers(c, st, static_cast<UINT>(lo), static_cast<UINT>(hi - lo + 1), s);
        for (int i = 0; i <= hi - lo; ++i)
        {
            if (s[i] == nullptr)
                continue;
            if ((smm >> (lo + i)) & 1u)
                push_held(s[i], st, 2, lo + i);
            else
                s[i]->Release();
        }
    }
    /* Declared slots the draw had empty: bound empty in the replay. */
    {
        uint32_t haveCb[5] = {}, haveSmp[5] = {};
        uint64_t haveT[5][2] = {};
        for (uint32_t i = r.bind0; i < g_nBind; ++i)
        {
            const GroupBind& x = g_binds[i];
            if (x.kind == 0 || x.kind == 3) haveCb[x.stage] |= 1u << x.slot;
            else if (x.kind == 1) haveT[x.stage][x.slot >> 6] |= 1ull << (x.slot & 63);
            else haveSmp[x.stage] |= 1u << x.slot;
        }
        for (int st = 0; st < 5; ++st)
        {
            if (r.sh[st] == nullptr)
                continue;
            for (uint32_t m = g_stash.cbDecl[st] & ~haveCb[st]; m != 0; m &= m - 1)
                push_held(nullptr, st, 0, lowest_bit(m));
            for (int w = 0; w < 2; ++w)
                for (uint64_t m = g_stash.tDecl[st][w] & ~haveT[st][w]; m != 0; m &= m - 1)
                    push_held(nullptr, st, 1, w * 64 + lowest_bit(m));
            for (uint32_t m = g_stash.smpDecl[st] & ~haveSmp[st]; m != 0; m &= m - 1)
                push_held(nullptr, st, 2, lowest_bit(m));
        }
    }
    r.nBind = g_nBind - r.bind0;

    c->RSGetState(&r.rs);
    c->OMGetBlendState(&r.bs, r.blend, &r.sampleMask);
    c->OMGetDepthStencilState(&r.dss, &r.stencilRef);
    r.nVp = kGroupVp;
    c->RSGetViewports(&r.nVp, r.vp);
    r.masked = op.masked;
    if (op.masked)
    {
        r.nSc = 1;                    /* TEST 425: the second eye's strip */
        r.sc[0] = op.maskRect[1];
    }
    else
    {
        r.nSc = kGroupVp;
        c->RSGetScissorRects(&r.nSc, r.sc);
    }
    r.vrs = vrsEye;
    r.kind = op.drawKind;
    r.fn = op.drawFn;
    memcpy(r.a, op.drawArgs, sizeof(r.a));
    for (int v = 1; v <= kStereoMaxViews; ++v)
    {
        r.argBuf[v - 1] = nullptr;
        if (op.drawArgBuf != nullptr && v <= g_viewCount)
        {
            ViewScope vs(v);
            r.argBuf[v - 1] = stereo_eye1_args(op.drawArgBuf);   /* the twin when that view wrote its own */
            if (r.argBuf[v - 1] != nullptr)
                r.argBuf[v - 1]->AddRef();
        }
    }
    return true;
}

void group_release(GroupRec& r)
{
    rel(r.il);
    for (auto* b : r.vb)
        rel(b);
    rel(r.ib);
    for (auto* s : r.sh)
        rel(s);
    rel(r.rs);
    rel(r.bs);
    rel(r.dss);
    for (auto* a : r.argBuf)
        rel(a);
}

/* --- the replay (TEST 1252) -------------------------------------------------- */

void set_stage_shader(ID3D11DeviceContext* c, int st, ID3D11DeviceChild* s)
{
    switch (st)
    {
    case 0: c->VSSetShader(static_cast<ID3D11VertexShader*>(s), nullptr, 0); break;
    case 1: c->HSSetShader(static_cast<ID3D11HullShader*>(s), nullptr, 0); break;
    case 2: c->DSSetShader(static_cast<ID3D11DomainShader*>(s), nullptr, 0); break;
    case 3: c->GSSetShader(static_cast<ID3D11GeometryShader*>(s), nullptr, 0); break;
    default: c->PSSetShader(static_cast<ID3D11PixelShader*>(s), nullptr, 0); break;
    }
}

void set_stage_samplers(ID3D11DeviceContext* c, int st, UINT lo, UINT n, ID3D11SamplerState* const* s)
{
    switch (st)
    {
    case 0: c->VSSetSamplers(lo, n, s); break;
    case 1: c->HSSetSamplers(lo, n, s); break;
    case 2: c->DSSetSamplers(lo, n, s); break;
    case 3: c->GSSetSamplers(lo, n, s); break;
    default: c->PSSetSamplers(lo, n, s); break;
    }
}

void get_stage_cbs1(ID3D11DeviceContext1* c, int st, UINT lo, UINT n, ID3D11Buffer** b, UINT* f, UINT* k)
{
    switch (st)
    {
    case 0: c->VSGetConstantBuffers1(lo, n, b, f, k); break;
    case 1: c->HSGetConstantBuffers1(lo, n, b, f, k); break;
    case 2: c->DSGetConstantBuffers1(lo, n, b, f, k); break;
    case 3: c->GSGetConstantBuffers1(lo, n, b, f, k); break;
    default: c->PSGetConstantBuffers1(lo, n, b, f, k); break;
    }
}

void set_stage_cbs1(ID3D11DeviceContext1* c, int st, UINT lo, UINT n, ID3D11Buffer* const* b,
                    const UINT* f, const UINT* k)
{
    switch (st)
    {
    case 0: c->VSSetConstantBuffers1(lo, n, b, f, k); break;
    case 1: c->HSSetConstantBuffers1(lo, n, b, f, k); break;
    case 2: c->DSSetConstantBuffers1(lo, n, b, f, k); break;
    case 3: c->GSSetConstantBuffers1(lo, n, b, f, k); break;
    default: c->PSSetConstantBuffers1(lo, n, b, f, k); break;
    }
}

/* The engine's state at the flush, for exactly what the replay touches. Static:
   the texture arrays are 5 KB. Render thread only. */
struct GroupSaved
{
    ID3D11RenderTargetView*   rtv[kStereoOutSlots];
    ID3D11DepthStencilView*   dsv;
    ID3D11InputLayout*        il;
    D3D11_PRIMITIVE_TOPOLOGY  topo;
    ID3D11Buffer*             vb[kGroupVb];
    UINT                      vbS[kGroupVb], vbO[kGroupVb];
    ID3D11Buffer*             ib;
    DXGI_FORMAT               ibF;
    UINT                      ibO;
    ID3D11DeviceChild*        sh[5];
    uint32_t                  cbm[5];
    uint64_t                  tm[5][2];
    uint32_t                  smm[5];
    ID3D11Buffer*             cb[5][14];
    UINT                      cbF[5][14], cbN[5][14];
    ID3D11ShaderResourceView* srv[5][128];
    ID3D11SamplerState*       smp[5][16];
    ID3D11RasterizerState*    rs;
    ID3D11BlendState*         bs;
    FLOAT                     bf[4];
    UINT                      sm;
    ID3D11DepthStencilState*  dss;
    UINT                      ref;
    UINT                      nVp, nSc;
    D3D11_VIEWPORT            vp[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE];
    D3D11_RECT                sc[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE];
};
GroupSaved g_saved;

void range_of(uint64_t lo64, uint64_t hi64, int& lo, int& hi)
{
    lo = lo64 ? lowest_bit(lo64) : 64 + lowest_bit(hi64);
    hi = hi64 ? 64 + highest_bit(hi64) : highest_bit(lo64);
}

void save_state(ID3D11DeviceContext* c)
{
    GroupSaved& s = g_saved;
    c->OMGetRenderTargets(kStereoOutSlots, s.rtv, &s.dsv);
    c->IAGetInputLayout(&s.il);
    c->IAGetPrimitiveTopology(&s.topo);
    c->IAGetVertexBuffers(0, kGroupVb, s.vb, s.vbS, s.vbO);
    c->IAGetIndexBuffer(&s.ib, &s.ibF, &s.ibO);
    for (int st = 0; st < 5; ++st)
    {
        s.sh[st] = get_stage_shader(c, st);
        if (s.cbm[st] != 0)
        {
            const int lo = lowest_bit(s.cbm[st]), hi = highest_bit(s.cbm[st]);
            get_stage_cbs1(g_ctx1, st, lo, hi - lo + 1, &s.cb[st][lo], &s.cbF[st][lo], &s.cbN[st][lo]);
        }
        if ((s.tm[st][0] | s.tm[st][1]) != 0)
        {
            int lo, hi;
            range_of(s.tm[st][0], s.tm[st][1], lo, hi);
            get_stage_srvs(c, st, lo, hi - lo + 1, &s.srv[st][lo]);
        }
        if (s.smm[st] != 0)
        {
            const int lo = lowest_bit(s.smm[st]), hi = highest_bit(s.smm[st]);
            get_stage_samplers(c, st, lo, hi - lo + 1, &s.smp[st][lo]);
        }
    }
    c->RSGetState(&s.rs);
    c->OMGetBlendState(&s.bs, s.bf, &s.sm);
    c->OMGetDepthStencilState(&s.dss, &s.ref);
    s.nVp = D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;
    c->RSGetViewports(&s.nVp, s.vp);
    s.nSc = D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;
    c->RSGetScissorRects(&s.nSc, s.sc);
}

/* Output merger first (the twins leave the pipeline before anything reads them
   as textures), then the rest; every reference the Gets took is dropped. */
void restore_state(ID3D11DeviceContext* c)
{
    GroupSaved& s = g_saved;
    c->OMSetRenderTargets(kStereoOutSlots, s.rtv, s.dsv);
    c->IASetInputLayout(s.il);
    c->IASetPrimitiveTopology(s.topo);
    c->IASetVertexBuffers(0, kGroupVb, s.vb, s.vbS, s.vbO);
    c->IASetIndexBuffer(s.ib, s.ibF, s.ibO);
    for (int st = 0; st < 5; ++st)
    {
        set_stage_shader(c, st, s.sh[st]);
        if (s.cbm[st] != 0)
        {
            const int lo = lowest_bit(s.cbm[st]), hi = highest_bit(s.cbm[st]);
            /* A buffer bound whole reads back as 0 / 4096 constants: bound whole
               again, not as a 4096-constant window past a small buffer's end. */
            for (int i = lo; i <= hi; ++i)
            {
                if (s.cbF[st][i] == 0 && s.cbN[st][i] == 4096)
                    set_stage_cbs(c, st, i, 1, &s.cb[st][i]);
                else
                    set_stage_cbs1(g_ctx1, st, i, 1, &s.cb[st][i], &s.cbF[st][i], &s.cbN[st][i]);
                rel(s.cb[st][i]);
                s.cb[st][i] = nullptr;
            }
        }
        if ((s.tm[st][0] | s.tm[st][1]) != 0)
        {
            int lo, hi;
            range_of(s.tm[st][0], s.tm[st][1], lo, hi);
            set_stage_srvs(c, st, lo, hi - lo + 1, &s.srv[st][lo]);
            for (int i = lo; i <= hi; ++i) { rel(s.srv[st][i]); s.srv[st][i] = nullptr; }
        }
        if (s.smm[st] != 0)
        {
            const int lo = lowest_bit(s.smm[st]), hi = highest_bit(s.smm[st]);
            set_stage_samplers(c, st, lo, hi - lo + 1, &s.smp[st][lo]);
            for (int i = lo; i <= hi; ++i) { rel(s.smp[st][i]); s.smp[st][i] = nullptr; }
        }
        rel(s.sh[st]);
        s.sh[st] = nullptr;
    }
    c->RSSetState(s.rs);
    c->OMSetBlendState(s.bs, s.bf, s.sm);
    c->OMSetDepthStencilState(s.dss, s.ref);
    c->RSSetViewports(s.nVp, s.vp);
    c->RSSetScissorRects(s.nSc, s.sc);

    for (auto* v : s.rtv) rel(v);
    rel(s.dsv);
    rel(s.il);
    for (auto* b : s.vb) rel(b);
    rel(s.ib);
    rel(s.rs);
    rel(s.bs);
    rel(s.dss);
}

void issue(ID3D11DeviceContext* c, const GroupRec& r, int view)
{
    ID3D11Buffer* const argBuf = r.argBuf[view - 1];
    switch (r.kind)
    {
    case SDK_DRAW_INDEXED:
        reinterpret_cast<void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, INT)>(r.fn)(
            c, r.a[0], r.a[1], static_cast<INT>(r.a[2]));
        break;
    case SDK_DRAW_INDEXED_INSTANCED:
        reinterpret_cast<void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, INT, UINT)>(r.fn)(
            c, r.a[0], r.a[1], r.a[2], static_cast<INT>(r.a[3]), r.a[4]);
        break;
    case SDK_DRAW:
        reinterpret_cast<void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT)>(r.fn)(c, r.a[0], r.a[1]);
        break;
    case SDK_DRAW_INSTANCED:
        reinterpret_cast<void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, UINT)>(r.fn)(
            c, r.a[0], r.a[1], r.a[2], r.a[3]);
        break;
    case SDK_DRAW_INDEXED_INSTANCED_INDIRECT:
    case SDK_DRAW_INSTANCED_INDIRECT:
        if (argBuf != nullptr)
            reinterpret_cast<void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Buffer*, UINT)>(r.fn)(
                c, argBuf, r.a[0]);
        break;
    default:
        break;
    }
}

std::atomic<uint64_t> g_gReplayed{0}, g_gReplayDraws{0}, g_tGroupReplay{0}, g_gReplayLost{0};

/* TEST 1380: CULLING GO/NO-GO, MEASURED. The focus views replay every draw the
   engine's eye made, though the box sees ~box^2 of it. On one frame in 45 each
   focus-view draw is wrapped in a pipeline-statistics query; a draw whose
   clipper output is 0 lies wholly outside the box and could be skipped there
   without any change to the picture. Read back frames later, never waited on.
   quad_cull_probe = 1. Measurement only. Render thread. */
constexpr int kCullQ = 6144;
ID3D11Query* g_cq[kCullQ] = {};
uint8_t      g_cqInst[kCullQ] = {};   /* 1 = instanced or indirect (a per-mesh box may not cover it) */
int          g_cqN = 0, g_cqState = 0, g_cqWait = 0;   /* state 0 idle, 1 recording this frame, 2 reading */
uint64_t     g_cqFrames = 0, g_cqDraws = 0, g_cqOff = 0, g_cqOffSingle = 0, g_cqSingle = 0;
uint64_t     g_cqVs = 0, g_cqVsOff = 0, g_cqVsOffSingle = 0, g_cqCin = 0, g_cqCout = 0, g_cqLost = 0;

bool cull_probe_on() { static const bool on = config_bool("quad_cull_probe", false); return on; }

void cull_probe_issue(ID3D11DeviceContext* c, const GroupRec& r, int view)
{
    if (g_cqState != 1 || !g_vdef[view].zoom || g_cqN >= kCullQ)
    {
        issue(c, r, view);
        return;
    }
    ID3D11Query*& q = g_cq[g_cqN];
    if (q == nullptr)
    {
        ID3D11Device* dev = nullptr;
        c->GetDevice(&dev);
        D3D11_QUERY_DESC qd = { D3D11_QUERY_PIPELINE_STATISTICS, 0 };
        if (dev == nullptr || FAILED(dev->CreateQuery(&qd, &q)))
            q = nullptr;
        if (dev) dev->Release();
        if (q == nullptr)
        {
            issue(c, r, view);
            return;
        }
    }
    bool inst = r.kind == SDK_DRAW_INDEXED_INSTANCED_INDIRECT || r.kind == SDK_DRAW_INSTANCED_INDIRECT;
    if (r.kind == SDK_DRAW_INDEXED_INSTANCED || r.kind == SDK_DRAW_INSTANCED)
        inst = r.a[1] > 1;
    g_cqInst[g_cqN] = inst ? 1 : 0;
    c->Begin(q);
    issue(c, r, view);
    c->End(q);
    ++g_cqN;
}

/* At the frame boundary: start a sampled frame, or read the last one back. */
void cull_probe_frame(uint64_t frame)
{
    if (g_cqState == 1)
    {
        g_cqState = g_cqN > 0 ? 2 : 0;
        g_cqWait = 0;
        return;
    }
    if (g_cqState == 2)
    {
        ID3D11DeviceContext* c = engine_context();
        if (c == nullptr)
            return;
        D3D11_QUERY_DATA_PIPELINE_STATISTICS s = {};
        if (c->GetData(g_cq[g_cqN - 1], &s, sizeof(s), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
        {
            if (++g_cqWait > 30)          /* never came back: drop the sample */
            {
                ++g_cqLost;
                g_cqState = 0;
                g_cqN = 0;
            }
            return;
        }
        for (int i = 0; i < g_cqN; ++i)
        {
            if (c->GetData(g_cq[i], &s, sizeof(s), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
                continue;
            ++g_cqDraws;
            g_cqVs += s.VSInvocations;
            g_cqCin += s.CInvocations;
            g_cqCout += s.CPrimitives;
            const bool off = s.CPrimitives == 0;
            if (!g_cqInst[i]) ++g_cqSingle;
            if (off)
            {
                ++g_cqOff;
                g_cqVsOff += s.VSInvocations;
                if (!g_cqInst[i]) { ++g_cqOffSingle; g_cqVsOffSingle += s.VSInvocations; }
            }
        }
        ++g_cqFrames;
        g_cqState = 0;
        g_cqN = 0;
        return;
    }
    if (cull_probe_on() && quad_live() && frame % 45 == 0)
    {
        g_cqState = 1;
        g_cqN = 0;
    }
}

void cull_probe_report()
{
    if (!cull_probe_on() || g_cqFrames == 0)
        return;
    const double f = static_cast<double>(g_cqFrames);
    const auto pct = [](uint64_t a, uint64_t b) { return b ? 100.0 * static_cast<double>(a) / static_cast<double>(b) : 0.0; };
    BVR_INFO("Cull probe (TEST 1380): %llu sampled frame(s): the two boxes replayed %.0f draws a frame (%.2f M vertices). "
             "Wholly outside its box: %.1f%% of draws, %.1f%% of vertices. Of those, single-instance (cullable by the "
             "mesh's own box): %.1f%% of all draws, %.1f%% of all vertices (single-instance draws are %.1f%% of all). "
             "Clipper kept %.1f%% of primitives overall. %llu sample(s) lost.",
             static_cast<unsigned long long>(g_cqFrames), static_cast<double>(g_cqDraws) / f,
             static_cast<double>(g_cqVs) / f / 1e6, pct(g_cqOff, g_cqDraws), pct(g_cqVsOff, g_cqVs),
             pct(g_cqOffSingle, g_cqDraws), pct(g_cqVsOffSingle, g_cqVs), pct(g_cqSingle, g_cqDraws),
             pct(g_cqCout, g_cqCin), static_cast<unsigned long long>(g_cqLost));
    g_cqFrames = g_cqDraws = g_cqOff = g_cqOffSingle = g_cqSingle = 0;
    g_cqVs = g_cqVsOff = g_cqVsOffSingle = g_cqCin = g_cqCout = g_cqLost = 0;
}

/* Verify only: a texture view of a target being verified, re-made on its scratch
   (TEST 1255). Defined with the verify code. */
ID3D11ShaderResourceView* verify_srv(ID3D11ShaderResourceView* v);
bool verify_armed();

/* The batch's second eye, in record order, into `rtv` / `dsv` (its twins, or
   the verify scratches), then the engine's state back. Our own work: nothing of it
   reaches the stereo bookkeeping (t_inDup) or our draw hooks (trampolines). */
float g_probeScale = 1.0f;   /* TEST 1261 view probe: replay viewport scale */
bool  g_probing = false;

/* TEST 1274b: what the replay last set, so a record only issues what differs from
   the record before it. The TEST 1273 profile had the replay at ~20% of the render
   thread, ~25-35 D3D calls per replayed draw, each taking the runtime's lock -
   while neighbouring draws of a batch mostly share their state. Valid within one
   group_replay call only: it binds its targets once and nothing else changes the
   pipeline until restore_state, and every object compared is held by the records
   for the whole replay, so an address cannot be reused. Reset (all bytes 0xFF,
   matching no real pointer, count or topology) at the start of each replay.
   stereo_replay_dedup = 0 disables it. */
struct ReplayLast
{
    ID3D11InputLayout*       il;
    D3D11_PRIMITIVE_TOPOLOGY topo;
    ID3D11Buffer*            vb[kGroupVb];
    UINT                     vbStride[kGroupVb];
    UINT                     vbOff[kGroupVb];
    ID3D11Buffer*            ib;
    DXGI_FORMAT              ibFmt;
    UINT                     ibOff;
    ID3D11DeviceChild*       sh[5];
    ID3D11RasterizerState*   rs;
    ID3D11BlendState*        bs;
    FLOAT                    blend[4];
    UINT                     sampleMask;
    ID3D11DepthStencilState* dss;
    UINT                     stencilRef;
    UINT                     nVp, nSc;
    D3D11_VIEWPORT           vp[kGroupVp];
    D3D11_RECT               sc[kGroupVp];
    void*                    cb[5][D3D11_COMMONSHADER_CONSTANT_BUFFER_API_SLOT_COUNT];
    UINT                     cbFirst[5][D3D11_COMMONSHADER_CONSTANT_BUFFER_API_SLOT_COUNT];
    UINT                     cbNum[5][D3D11_COMMONSHADER_CONSTANT_BUFFER_API_SLOT_COUNT];
    void*                    srv[5][D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT];
    void*                    smp[5][D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT];
    float                    smpRx[5][D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT];   /* TEST 1351: 0xFF fill = NaN = fresh */
};
ReplayLast g_last;
std::atomic<uint64_t> g_gDedupSet{0}, g_gDedupSkip{0};

bool replay_dedup_on()
{
    static const bool on = config_bool("stereo_replay_dedup", true);
    return on;
}

/* TEST 1279b: ONE SAVE AND ONE RESTORE PER FLUSH, NOT PER VIEW.
   With quad views each flush replayed three times, and each replay saved and put
   back the engine's whole state (~45 Get* + ~45 Set* calls). replay_open saves
   once for all of the flush's views (the masks cover every view's bindings:
   g_binds holds them all), replay_close puts it back once; a group_replay in
   between neither saves nor restores. The quad helpers that run between views
   (draw_into saves and restores what it touches; the rest are copies) run with
   t_inDup as they did. stereo_replay_bracket = 0 restores per-view saves. */
bool g_replayOpen = false;
bool g_replayWasInDup = false;

bool replay_bracket_on()
{
    static const bool on = config_bool("stereo_replay_bracket", true);
    return on;
}

void replay_open(ID3D11DeviceContext* c)
{
    GroupSaved& s = g_saved;
    for (int st = 0; st < 5; ++st)
    {
        s.cbm[st] = s.smm[st] = 0;
        s.tm[st][0] = s.tm[st][1] = 0;
    }
    for (uint32_t i = 0; i < g_nBind; ++i)
    {
        const GroupBind& x = g_binds[i];
        if (x.kind == 0 || x.kind == 3) s.cbm[x.stage] |= 1u << x.slot;
        else if (x.kind == 1) s.tm[x.stage][x.slot >> 6] |= 1ull << (x.slot & 63);
        else s.smm[x.stage] |= 1u << x.slot;
    }
    g_replayWasInDup = t_inDup;
    t_inDup = true;
    save_state(c);
}

void replay_close(ID3D11DeviceContext* c)
{
    restore_state(c);
    t_inDup = g_replayWasInDup;
}

void group_replay(ID3D11DeviceContext* c, uint32_t base, ID3D11RenderTargetView* const* rtv,
                  ID3D11DepthStencilView* dsv, int view = 1)
{
    const GroupBatch& b = g_batch;
    const float smpExtra = b.deferred ? b.smpExtra : 0.0f;   /* TEST 1310; a verify replay compares as-is */
    const bool own = !g_replayOpen;      /* not inside a flush-wide replay_open */
    if (own)
        replay_open(c);
    c->OMSetRenderTargets(kStereoOutSlots, rtv, dsv);

    /* TEST 1274b: `fresh` says the call must be made; with dedup off it always is. */
    ReplayLast& L = g_last;
    const bool dedup = replay_dedup_on();
    memset(&L, 0xFF, sizeof(L));
    uint64_t nSet = 0, nSkip = 0;
    auto fresh = [&](bool differs) { if (!dedup || differs) { ++nSet; return true; } ++nSkip; return false; };

    for (uint32_t k = 0; k < b.nRec; ++k)
    {
        const GroupRec& r = g_recs[k];
        if (fresh(L.il != r.il))
            c->IASetInputLayout(L.il = r.il);
        if (fresh(L.topo != r.topo))
            c->IASetPrimitiveTopology(L.topo = r.topo);
        if (fresh(memcmp(L.vb, r.vb, sizeof(r.vb)) != 0 || memcmp(L.vbStride, r.vbStride, sizeof(r.vbStride)) != 0 ||
                  memcmp(L.vbOff, r.vbOff, sizeof(r.vbOff)) != 0))
        {
            c->IASetVertexBuffers(0, kGroupVb, r.vb, r.vbStride, r.vbOff);
            memcpy(L.vb, r.vb, sizeof(r.vb));
            memcpy(L.vbStride, r.vbStride, sizeof(r.vbStride));
            memcpy(L.vbOff, r.vbOff, sizeof(r.vbOff));
        }
        if (fresh(L.ib != r.ib || L.ibFmt != r.ibFmt || L.ibOff != r.ibOff))
        {
            c->IASetIndexBuffer(r.ib, r.ibFmt, r.ibOff);
            L.ib = r.ib; L.ibFmt = r.ibFmt; L.ibOff = r.ibOff;
        }
        for (int st = 0; st < 5; ++st)
            if (fresh(L.sh[st] != r.sh[st]))
            {
                L.sh[st] = r.sh[st];
                set_stage_shader(c, st, st == 4 ? contact_for_view(r.sh[st], view) : r.sh[st]);   /* TEST 1312 */
            }
        for (uint32_t i = r.bind0; i < r.bind0 + r.nBind; ++i)
        {
            const GroupBind& x = g_binds[i];
            if (x.view != 0 && x.view != view)
                continue;             /* TEST 1262: another view's twin or camera */
            switch (x.kind)
            {
            case 3:
            {
                const UINT first = (base + x.off) / 16u;
                const UINT num = ((x.bytes + 255u) / 256u) * 16u;
                if (fresh(L.cb[x.stage][x.slot] != g_ring || L.cbFirst[x.stage][x.slot] != first ||
                          L.cbNum[x.stage][x.slot] != num))
                {
                    set_stage_cbs1(g_ctx1, x.stage, x.slot, 1, &g_ring, &first, &num);
                    L.cb[x.stage][x.slot] = g_ring;
                    L.cbFirst[x.stage][x.slot] = first;
                    L.cbNum[x.stage][x.slot] = num;
                }
                break;
            }
            case 0:
            {
                /* the whole buffer (resets offsets a ring bind left) */
                ID3D11Buffer* buf = static_cast<ID3D11Buffer*>(x.p);
                if (fresh(L.cb[x.stage][x.slot] != buf || L.cbFirst[x.stage][x.slot] != ~0u))
                {
                    set_stage_cbs(c, x.stage, x.slot, 1, &buf);
                    L.cb[x.stage][x.slot] = buf;
                    L.cbFirst[x.stage][x.slot] = ~0u;     /* "whole buffer", never a ring offset */
                }
                break;
            }
            case 1:
            {
                ID3D11ShaderResourceView* v = static_cast<ID3D11ShaderResourceView*>(x.p);
                if (v != nullptr && verify_armed())
                    v = verify_srv(v);  /* a pass reading its own depth/stencil reads the scratch */
                if (fresh(L.srv[x.stage][x.slot] != v))
                {
                    set_stage_srvs(c, x.stage, x.slot, 1, &v);
                    L.srv[x.stage][x.slot] = v;
                }
                break;
            }
            default:
            {
                ID3D11SamplerState* sm = static_cast<ID3D11SamplerState*>(x.p);
                const float rx = x.stage == 4 ? rec_smp_extra(r, smpExtra) : 0.0f;   /* TEST 1351 */
                if (fresh(L.smp[x.stage][x.slot] != sm || !(L.smpRx[x.stage][x.slot] == rx)))
                {
                    L.smp[x.stage][x.slot] = sm;     /* as recorded: the mapping is per view */
                    L.smpRx[x.stage][x.slot] = rx;
                    if (smpExtra != 0.0f && x.stage == 4)
                        sm = smp_map(c, sm, view, rx);   /* TEST 1310/1351 */
                    set_stage_samplers(c, x.stage, x.slot, 1, &sm);
                }
                break;
            }
            }
        }
        if (fresh(L.rs != r.rs))
            c->RSSetState(L.rs = r.rs);
        if (fresh(L.bs != r.bs || memcmp(L.blend, r.blend, sizeof(r.blend)) != 0 || L.sampleMask != r.sampleMask))
        {
            c->OMSetBlendState(r.bs, r.blend, r.sampleMask);
            L.bs = r.bs; memcpy(L.blend, r.blend, sizeof(r.blend)); L.sampleMask = r.sampleMask;
        }
        if (fresh(L.dss != r.dss || L.stencilRef != r.stencilRef))
        {
            c->OMSetDepthStencilState(r.dss, r.stencilRef);
            L.dss = r.dss; L.stencilRef = r.stencilRef;
        }
        if (g_probeScale != 1.0f)
        {
            /* TEST 1261 probe: the same draws into a smaller view */
            D3D11_VIEWPORT vp[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE];
            D3D11_RECT sc[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE];
            for (UINT i = 0; i < r.nVp; ++i)
            {
                vp[i] = r.vp[i];
                vp[i].TopLeftX *= g_probeScale; vp[i].TopLeftY *= g_probeScale;
                vp[i].Width *= g_probeScale;    vp[i].Height *= g_probeScale;
            }
            for (UINT i = 0; i < r.nSc; ++i)
            {
                sc[i].left = static_cast<LONG>(r.sc[i].left * g_probeScale);
                sc[i].top = static_cast<LONG>(r.sc[i].top * g_probeScale);
                sc[i].right = static_cast<LONG>(r.sc[i].right * g_probeScale);
                sc[i].bottom = static_cast<LONG>(r.sc[i].bottom * g_probeScale);
            }
            c->RSSetViewports(r.nVp, vp);
            c->RSSetScissorRects(r.nSc, sc);
            L.nVp = L.nSc = ~0u;      /* the probe's own: the next record sets its own */
        }
        else
        {
            if (fresh(L.nVp != r.nVp || memcmp(L.vp, r.vp, sizeof(D3D11_VIEWPORT) * r.nVp) != 0))
            {
                c->RSSetViewports(r.nVp, r.vp);
                L.nVp = r.nVp;
                memcpy(L.vp, r.vp, sizeof(D3D11_VIEWPORT) * r.nVp);
            }
            static const D3D11_RECT kAll = { 0, 0, 16384, 16384 };   /* TEST 1263: no strip */
            const bool all = r.masked && g_vdef[view].zoom;
            const UINT nSc = all ? 1 : r.nSc;
            const D3D11_RECT* sc = all ? &kAll : r.sc;
            if (fresh(L.nSc != nSc || memcmp(L.sc, sc, sizeof(D3D11_RECT) * nSc) != 0))
            {
                c->RSSetScissorRects(nSc, sc);
                L.nSc = nSc;
                memcpy(L.sc, sc, sizeof(D3D11_RECT) * nSc);
            }
        }
        vrs_draw(c, r.vrs && r.nVp != 0 && !g_probing && !g_vdef[view].zoom ? &r.vp[0] : nullptr);
        cull_probe_issue(c, r, view);   /* TEST 1380: issue(), wrapped in a query on sampled frames */
    }
    vrs_draw(c, nullptr);     /* the next draw's stereo_begin sets its own */

    if (own)
        replay_close(c);
    g_gDedupSet.fetch_add(nSet, std::memory_order_relaxed);
    g_gDedupSkip.fetch_add(nSkip, std::memory_order_relaxed);
    if (!g_probing)
    {
        g_gReplayed.fetch_add(1, std::memory_order_relaxed);
        g_gReplayDraws.fetch_add(b.nRec, std::memory_order_relaxed);
    }
}

/* --- verify (stereo_group_verify) -------------------------------------------
   Every N s one batch runs the IMMEDIATE path as today and is recorded too -
   each time the next batch of the frame, so every pass gets its turn (TEST 1253).
   When it opens, each of its twin targets is copied into a scratch; at the flush
   the records replay into the scratches, and scratch and twin are read back and
   compared texel for texel on the subresource the view writes. 0 differing is
   the only pass. */
struct VerifyTarget
{
    ID3D11Texture2D*     twin;        /* held while armed */
    ID3D11Texture2D*     scratch;
    ID3D11View*          view;        /* RTV or DSV on the scratch */
    ID3D11Texture2D*     st[2];
    D3D11_TEXTURE2D_DESC desc;
    UINT                 sub;
};
constexpr int kVerifySlots = kStereoOutSlots + 1;     /* RTVs 0..7, then the DSV */
struct GroupVerify
{
    VerifyTarget t[kVerifySlots];
    bool         armed;
    uint32_t     pick;                /* the batch of the frame checked next */
    uint32_t     frameBatches;        /* eligible batches opened this frame */
    uint64_t     nextMs, runs, failed;
};
GroupVerify g_ver = {};
bool verify_armed() { return g_ver.armed; }

int group_verify_every_s()
{
    static const int s = static_cast<int>(config_float("stereo_group_verify", 0.0f));
    return s;
}

void verify_drop(VerifyTarget& t)
{
    rel(t.scratch);
    rel(t.view);
    rel(t.st[0]);
    rel(t.st[1]);
    t.scratch = nullptr;
    t.view = nullptr;
    t.st[0] = t.st[1] = nullptr;
}

/* TEST 1255: 377 lighting draws a frame read their own depth (t16) and stencil
   (t33) as textures while stencil-testing it. In the verify replay the targets
   are scratches, so those views must be too - reading the twin, which the
   immediate path had already finished, made the stencil 'differ'. */
struct VerifySrv { ID3D11ShaderResourceView* from; ID3D11ShaderResourceView* to; };
VerifySrv g_vsrv[64];
int       g_nVsrv = 0;

ID3D11ShaderResourceView* verify_srv(ID3D11ShaderResourceView* v)
{
    for (int i = 0; i < g_nVsrv; ++i)
        if (g_vsrv[i].from == v)
            return g_vsrv[i].to;
    ID3D11ShaderResourceView* to = v;
    ID3D11Resource* r = nullptr;
    v->GetResource(&r);
    for (auto& t : g_ver.t)
    {
        if (t.twin == nullptr || static_cast<ID3D11Resource*>(t.twin) != r)
            continue;
        ID3D11Device* dev = nullptr;
        v->GetDevice(&dev);
        D3D11_SHADER_RESOURCE_VIEW_DESC vd = {};
        v->GetDesc(&vd);
        ID3D11ShaderResourceView* made = nullptr;
        if (dev != nullptr && SUCCEEDED(dev->CreateShaderResourceView(t.scratch, &vd, &made)) && made)
            to = made;
        rel(dev);
        break;
    }
    rel(r);
    if (g_nVsrv < 64)
        g_vsrv[g_nVsrv++] = { v, to };
    return to;
}

void verify_disarm()
{
    for (auto& t : g_ver.t)
    {
        rel(t.twin);
        t.twin = nullptr;
    }
    for (int i = 0; i < g_nVsrv; ++i)
        if (g_vsrv[i].to != g_vsrv[i].from)
            rel(g_vsrv[i].to);
    g_nVsrv = 0;
    g_ver.armed = false;
}

/* The 2D texture and subresource a render-target or depth view writes. */
bool view_target(ID3D11View* v, bool depth, ID3D11Texture2D** tex, UINT* sub)
{
    *tex = nullptr;
    ID3D11Resource* r = nullptr;
    v->GetResource(&r);
    if (r == nullptr)
        return false;
    const HRESULT hr = r->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(tex));
    r->Release();
    if (FAILED(hr) || *tex == nullptr)
        return false;
    D3D11_TEXTURE2D_DESC d = {};
    (*tex)->GetDesc(&d);
    bool ok = d.SampleDesc.Count == 1;
    if (depth)
    {
        D3D11_DEPTH_STENCIL_VIEW_DESC vd = {};
        static_cast<ID3D11DepthStencilView*>(v)->GetDesc(&vd);
        if (vd.ViewDimension == D3D11_DSV_DIMENSION_TEXTURE2D)
            *sub = vd.Texture2D.MipSlice;
        else if (vd.ViewDimension == D3D11_DSV_DIMENSION_TEXTURE2DARRAY && vd.Texture2DArray.ArraySize == 1)
            *sub = D3D11CalcSubresource(vd.Texture2DArray.MipSlice, vd.Texture2DArray.FirstArraySlice, d.MipLevels);
        else
            ok = false;
    }
    else
    {
        D3D11_RENDER_TARGET_VIEW_DESC vd = {};
        static_cast<ID3D11RenderTargetView*>(v)->GetDesc(&vd);
        if (vd.ViewDimension == D3D11_RTV_DIMENSION_TEXTURE2D)
            *sub = vd.Texture2D.MipSlice;
        else if (vd.ViewDimension == D3D11_RTV_DIMENSION_TEXTURE2DARRAY && vd.Texture2DArray.ArraySize == 1)
            *sub = D3D11CalcSubresource(vd.Texture2DArray.MipSlice, vd.Texture2DArray.FirstArraySlice, d.MipLevels);
        else
            ok = false;
    }
    if (!ok)
    {
        (*tex)->Release();
        *tex = nullptr;
    }
    return ok;
}

bool verify_prepare(VerifyTarget& t, ID3D11Device* dev, ID3D11View* twinView, bool depth)
{
    ID3D11Texture2D* tex = nullptr;
    UINT sub = 0;
    if (!view_target(twinView, depth, &tex, &sub))
        return false;
    D3D11_TEXTURE2D_DESC d = {};
    tex->GetDesc(&d);
    if (t.scratch == nullptr || memcmp(&d, &t.desc, sizeof(d)) != 0)
    {
        verify_drop(t);
        D3D11_TEXTURE2D_DESC sd = d;
        sd.Usage = D3D11_USAGE_STAGING;
        sd.BindFlags = 0;
        sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        sd.MiscFlags = 0;
        const bool ok = SUCCEEDED(dev->CreateTexture2D(&d, nullptr, &t.scratch)) &&
                        SUCCEEDED(dev->CreateTexture2D(&sd, nullptr, &t.st[0])) &&
                        SUCCEEDED(dev->CreateTexture2D(&sd, nullptr, &t.st[1]));
        if (!ok)
        {
            verify_drop(t);
            tex->Release();
            BVR_WARN("Stereo group verify: could not make a scratch for a %ux%u %s (format %d).",
                     d.Width, d.Height, depth ? "depth" : "target", static_cast<int>(d.Format));
            return false;
        }
        t.desc = d;
    }

    /* TEST 1256: the view is made from THIS batch's view every time. A cached
       writable depth view, made for an earlier batch, under a pass whose own view
       is read-only made the runtime unbind that pass's depth texture in the
       replay: colour 'differed' in 5 of 17 checks. */
    rel(t.view);
    t.view = nullptr;
    bool ok = false;
    if (depth)
    {
        D3D11_DEPTH_STENCIL_VIEW_DESC vd = {};
        static_cast<ID3D11DepthStencilView*>(twinView)->GetDesc(&vd);
        ok = SUCCEEDED(dev->CreateDepthStencilView(t.scratch, &vd,
                                                   reinterpret_cast<ID3D11DepthStencilView**>(&t.view)));
    }
    else
    {
        D3D11_RENDER_TARGET_VIEW_DESC vd = {};
        static_cast<ID3D11RenderTargetView*>(twinView)->GetDesc(&vd);
        ok = SUCCEEDED(dev->CreateRenderTargetView(t.scratch, &vd,
                                                   reinterpret_cast<ID3D11RenderTargetView**>(&t.view)));
    }
    if (!ok)
    {
        tex->Release();
        return false;
    }
    t.twin = tex;
    t.sub = sub;
    return true;
}

/* At batch open, for an eligible batch: true when this one is checked. */
bool verify_arm(ID3D11DeviceContext* c, const StereoOp& op)
{
    const uint32_t idx = g_ver.frameBatches++;
    const int every = group_verify_every_s();
    if (every <= 0 || idx != g_ver.pick || GetTickCount64() < g_ver.nextMs)
        return false;

    ++g_ver.pick;
    g_ver.nextMs = GetTickCount64() + static_cast<uint64_t>(every) * 1000ull;
    ID3D11Device* dev = nullptr;
    c->GetDevice(&dev);
    bool ok = dev != nullptr;
    for (int i = 0; ok && i < kStereoOutSlots; ++i)
        if (op.trtv[i] != nullptr)
            ok = verify_prepare(g_ver.t[i], dev, op.trtv[i], false);
    if (ok && op.tdsv != nullptr)
        ok = verify_prepare(g_ver.t[kStereoOutSlots], dev, op.tdsv, true);
    rel(dev);
    if (!ok)
    {
        verify_disarm();
        return false;
    }

    const bool wasInDup = t_inDup;
    t_inDup = true;
    for (auto& t : g_ver.t)
        if (t.twin != nullptr)
            c->CopyResource(t.scratch, t.twin);    /* the twin as it is before the batch */
    t_inDup = wasInDup;
    g_ver.armed = true;
    return true;
}

/* Frame end: start the rotation again once it has passed the frame's last batch. */
void verify_frame()
{
    if (g_ver.pick >= g_ver.frameBatches)
        g_ver.pick = 0;
    g_ver.frameBatches = 0;
}

uint32_t texel_bytes(DXGI_FORMAT f)
{
    const int v = static_cast<int>(f);
    if (v >= 1 && v <= 4) return 16;
    if (v >= 5 && v <= 8) return 12;
    if (v >= 9 && v <= 22) return 8;
    if ((v >= 23 && v <= 47) || v == 67 || (v >= 87 && v <= 93)) return 4;
    if ((v >= 48 && v <= 59) || v == 85 || v == 86 || v == 115) return 2;
    if (v >= 60 && v <= 65) return 1;
    return 0;                                      /* not compared */
}

/* Two staging copies of one subresource, compared texel for texel (TEST 1253).
   TEST 1254: depth formats are compared as depth and stencil only. The X24 of
   D32_S8X24 is never written and the GPU leaves it as it likes - naval batch 13
   'differed' in 28% of texels with an identical colour target. */
struct TexelDiff
{
    uint64_t differ, dz, dst, pad;
    UINT     w, h;
    uint32_t tb;
    bool     mapped, d32s8, d24s8;
};

TexelDiff texel_diff(ID3D11DeviceContext* c, ID3D11Texture2D* st0, ID3D11Texture2D* st1,
                     const D3D11_TEXTURE2D_DESC& desc, UINT sub)
{
    TexelDiff r = {};
    r.tb = texel_bytes(desc.Format);
    const UINT mip = sub % (desc.MipLevels ? desc.MipLevels : 1);
    r.w = std::max(1u, desc.Width >> mip);
    r.h = std::max(1u, desc.Height >> mip);
    const int fv = static_cast<int>(desc.Format);
    r.d32s8 = fv >= 19 && fv <= 22;
    r.d24s8 = fv >= 44 && fv <= 47;
    D3D11_MAPPED_SUBRESOURCE m0 = {}, m1 = {};
    r.mapped = r.tb != 0 &&
               SUCCEEDED(vp_raw_map(c, st0, sub, D3D11_MAP_READ, 0, &m0)) &&
               SUCCEEDED(vp_raw_map(c, st1, sub, D3D11_MAP_READ, 0, &m1));
    if (r.mapped)
    {
        const uint32_t tb = r.tb;
        for (UINT y = 0; y < r.h; ++y)
        {
            const uint8_t* a = static_cast<const uint8_t*>(m0.pData) + static_cast<size_t>(y) * m0.RowPitch;
            const uint8_t* b = static_cast<const uint8_t*>(m1.pData) + static_cast<size_t>(y) * m1.RowPitch;
            if (memcmp(a, b, static_cast<size_t>(r.w) * tb) == 0)
                continue;
            for (UINT x = 0; x < r.w; ++x)
            {
                const uint8_t* p = a + x * tb;
                const uint8_t* q = b + x * tb;
                if (r.d32s8 || r.d24s8)
                {
                    const size_t zb = r.d32s8 ? 4 : 3;
                    const bool z = memcmp(p, q, zb) != 0;
                    const bool st = p[zb] != q[zb];
                    r.dz += z;
                    r.dst += st;
                    r.differ += (z || st);
                    if (!z && !st && r.d32s8 && memcmp(p + 5, q + 5, 3) != 0)
                        ++r.pad;
                }
                else if (memcmp(p, q, tb) != 0)
                    ++r.differ;
            }
        }
    }
    if (m0.pData) vp_raw_unmap(c, st0, sub);
    if (m1.pData) vp_raw_unmap(c, st1, sub);
    return r;
}

void verify_run(ID3D11DeviceContext* c, uint32_t base)
{
    ID3D11RenderTargetView* rt[kStereoOutSlots] = {};
    for (int i = 0; i < kStereoOutSlots; ++i)
        if (g_ver.t[i].twin != nullptr)
            rt[i] = static_cast<ID3D11RenderTargetView*>(g_ver.t[i].view);
    VerifyTarget& dt = g_ver.t[kStereoOutSlots];
    group_replay(c, base, rt, dt.twin != nullptr ? static_cast<ID3D11DepthStencilView*>(dt.view) : nullptr);

    char line[768] = {};
    size_t at = 0;
    uint64_t differAll = 0;
    bool readFail = false;
    for (int i = 0; i < kVerifySlots; ++i)
    {
        VerifyTarget& t = g_ver.t[i];
        if (t.twin == nullptr)
            continue;
        const bool wasInDup = t_inDup;
        t_inDup = true;
        c->CopyResource(t.st[0], t.twin);
        c->CopyResource(t.st[1], t.scratch);
        t_inDup = wasInDup;

        const TexelDiff td = texel_diff(c, t.st[0], t.st[1], t.desc, t.sub);
        const uint32_t tb = td.tb;
        const bool mapped = td.mapped, d32s8 = td.d32s8, d24s8 = td.d24s8;
        const uint64_t differ = td.differ, dz = td.dz, dst = td.dst, pad = td.pad;
        const UINT w = td.w, h = td.h;
        if (tb != 0 && !mapped)
            readFail = true;
        differAll += differ;
        if (at < sizeof(line))
        {
            at += static_cast<size_t>(_snprintf_s(line + at, sizeof(line) - at, _TRUNCATE,
                "%s%s%d f%d %llu/%llu%s", at ? ", " : "", i == kStereoOutSlots ? "ds" : "rt",
                i == kStereoOutSlots ? 0 : i, static_cast<int>(t.desc.Format),
                static_cast<unsigned long long>(differ),
                static_cast<unsigned long long>(static_cast<uint64_t>(w) * h),
                tb == 0 ? " (format not compared)" : mapped ? "" : " (READBACK FAILED)"));
            if ((d32s8 || d24s8) && (differ != 0 || pad != 0) && at < sizeof(line))
                at += static_cast<size_t>(_snprintf_s(line + at, sizeof(line) - at, _TRUNCATE,
                    " [depth %llu, stencil %llu, unused bits only %llu - ignored]",
                    static_cast<unsigned long long>(dz), static_cast<unsigned long long>(dst),
                    static_cast<unsigned long long>(pad)));
        }
    }

    ++g_ver.runs;
    if (differAll != 0 || readFail)
        ++g_ver.failed;
    BVR_INFO("Stereo group verify (TEST 1256): batch %u of the frame, %u draws replayed into "
             "scratches - differing texels: %s (%llu check(s), %llu failed so far).",
             g_ver.pick - 1, g_batch.nRec, line, static_cast<unsigned long long>(g_ver.runs),
             static_cast<unsigned long long>(g_ver.failed));
    verify_disarm();
}

/* --- view probe (stereo_view_probe = 1, TEST 1261) ------------------------
   Quad views go/no-go: what does ONE MORE view cost now that the second eye is
   grouped? Every deferred batch is replayed a second time into scratch copies of
   its twins (same camera, nothing shown), with the viewport at full size or at
   half width and height - the size of one view of the three-view plan. The
   phases rotate OFF / FULL / QUARTER, one per "Stereo perf" window, so the
   GPU engine frame of each window reads the cost directly. Dispatches, copies
   and DLSS stay single: a real extra view would pay those too (small). */
const GUID kProbeTex  = { 0x3c41e7a2, 0x9b06, 0x4d2f, { 0xb5, 0x18, 0x6a, 0xe0, 0x27, 0x9d, 0x41, 0xc3 } };
const GUID kProbeView = { 0x3c41e7a3, 0x9b06, 0x4d2f, { 0xb5, 0x18, 0x6a, 0xe0, 0x27, 0x9d, 0x41, 0xc3 } };
std::atomic<int> g_probePhase{0};    /* 0 OFF, 1 FULL, 2 QUARTER */

bool probe_enabled()
{
    static const bool on = config_float("stereo_view_probe", 0.0f) > 0.0f;
    return on;
}

/* The probe's own view of a twin target: kept on the twin view, its scratch on
   the twin texture, so both live exactly as long as the twin. Borrowed pointer. */
ID3D11View* probe_view(ID3D11View* twinView, bool depth)
{
    IUnknown* held = nullptr;
    UINT size = sizeof(held);
    if (SUCCEEDED(twinView->GetPrivateData(kProbeView, &size, &held)) && held != nullptr)
    {
        held->Release();              /* the twin view keeps it */
        return reinterpret_cast<ID3D11View*>(held);   /* stored as the view itself */
    }
    ID3D11Texture2D* tex = nullptr;
    UINT sub = 0;
    if (!view_target(twinView, depth, &tex, &sub))
        return nullptr;
    ID3D11Device* dev = nullptr;
    tex->GetDevice(&dev);
    ID3D11Texture2D* scratch = nullptr;
    size = sizeof(scratch);
    if (FAILED(tex->GetPrivateData(kProbeTex, &size, &scratch)) || scratch == nullptr)
    {
        D3D11_TEXTURE2D_DESC d = {};
        tex->GetDesc(&d);
        d.MiscFlags &= ~(D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX |
                         D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_GDI_COMPATIBLE);
        if (dev == nullptr || FAILED(dev->CreateTexture2D(&d, nullptr, &scratch)) || scratch == nullptr)
        {
            BVR_WARN("View probe: could not make a %ux%u scratch (format %d).", d.Width, d.Height,
                     static_cast<int>(d.Format));
            rel(dev);
            tex->Release();
            return nullptr;
        }
        tex->SetPrivateDataInterface(kProbeTex, scratch);
    }
    ID3D11View* made = nullptr;
    if (depth)
    {
        D3D11_DEPTH_STENCIL_VIEW_DESC vd = {};
        static_cast<ID3D11DepthStencilView*>(twinView)->GetDesc(&vd);
        dev->CreateDepthStencilView(scratch, &vd, reinterpret_cast<ID3D11DepthStencilView**>(&made));
    }
    else
    {
        D3D11_RENDER_TARGET_VIEW_DESC vd = {};
        static_cast<ID3D11RenderTargetView*>(twinView)->GetDesc(&vd);
        dev->CreateRenderTargetView(scratch, &vd, reinterpret_cast<ID3D11RenderTargetView**>(&made));
    }
    if (made != nullptr)
    {
        twinView->SetPrivateDataInterface(kProbeView, made);
        made->Release();              /* the twin view keeps it */
    }
    scratch->Release();
    rel(dev);
    tex->Release();
    return made;
}

/* The engine cleared a twin: clear the probe's copy too, as a real view would be. */
void probe_clear(ID3D11DeviceContext* c, ID3D11View* twinView, bool depth, const FLOAT* col,
                 UINT flags, FLOAT z, UINT8 stencil)
{
    if (g_probePhase.load(std::memory_order_relaxed) == 0)
        return;
    IUnknown* held = nullptr;
    UINT size = sizeof(held);
    if (FAILED(twinView->GetPrivateData(kProbeView, &size, &held)) || held == nullptr)
        return;
    if (depth)
        c->ClearDepthStencilView(reinterpret_cast<ID3D11DepthStencilView*>(held), flags, z, stencil);
    else
        c->ClearRenderTargetView(reinterpret_cast<ID3D11RenderTargetView*>(held), col);
    held->Release();
}

void probe_run(ID3D11DeviceContext* c, uint32_t base)
{
    const int phase = g_probePhase.load(std::memory_order_relaxed);
    if (phase == 0)
        return;
    const GroupBatch& b = g_batch;
    ID3D11RenderTargetView* rt[kStereoOutSlots] = {};
    for (int i = 0; i < kStereoOutSlots; ++i)
        if (b.trtv[i] != nullptr && (rt[i] = static_cast<ID3D11RenderTargetView*>(probe_view(b.trtv[i], false))) == nullptr)
            return;                   /* not a plain 2D target: this batch is not probed */
    ID3D11DepthStencilView* ds = nullptr;
    if (b.tdsv != nullptr && (ds = static_cast<ID3D11DepthStencilView*>(probe_view(b.tdsv, true))) == nullptr)
        return;
    g_probing = true;
    g_probeScale = phase == 2 ? 0.5f : 1.0f;
    group_replay(c, base, rt, ds);
    g_probeScale = 1.0f;
    g_probing = false;
}

/* --- views self-check (stereo_views = 2, TEST 1262) ------------------------
   View 2 sits at view 1's offset until the focus views exist, so after every
   replay both must hold the same texels. Every stereo_views_check s (default 5)
   the next batch of the frame in turn is read back, view 1's targets against
   view 2's; 0 differing is the only pass. */
struct ViewsCheck
{
    uint32_t             pick, frameBatches;
    uint64_t             nextMs, runs, failed;
    ID3D11Texture2D*     st[kVerifySlots][2];
    D3D11_TEXTURE2D_DESC desc[kVerifySlots];
};
ViewsCheck g_vc = {};

void views_check(ID3D11DeviceContext* c)
{
    if (g_viewCount < 2 || view_offset(2) != view_offset(1) || g_vdef[2].zoom)
        return;
    static const int every = static_cast<int>(config_float("stereo_views_check", 5.0f));
    const uint32_t idx = g_vc.frameBatches++;
    const uint64_t now = GetTickCount64();
    if (every <= 0 || idx != g_vc.pick || now < g_vc.nextMs)
        return;
    ++g_vc.pick;
    g_vc.nextMs = now + static_cast<uint64_t>(every) * 1000ull;

    const GroupBatch& b = g_batch;
    char line[768] = {};
    size_t at = 0;
    uint64_t differAll = 0;
    bool readFail = false;
    ID3D11Device* dev = engine_device();
    for (int i = 0; i < kVerifySlots && dev != nullptr; ++i)
    {
        const bool depth = i == kStereoOutSlots;
        ID3D11View* v1 = depth ? static_cast<ID3D11View*>(b.tdsv) : b.trtv[i];
        ID3D11View* v2 = depth ? static_cast<ID3D11View*>(b.mtdsv[0]) : b.mtrtv[0][i];
        if (v1 == nullptr || v2 == nullptr)
            continue;
        ID3D11Texture2D* t1 = nullptr;
        ID3D11Texture2D* t2 = nullptr;
        UINT sub1 = 0, sub2 = 0;
        if (!view_target(v1, depth, &t1, &sub1) || !view_target(v2, depth, &t2, &sub2) || sub1 != sub2)
        {
            rel(t1);
            rel(t2);
            continue;
        }
        D3D11_TEXTURE2D_DESC d = {};
        t1->GetDesc(&d);
        if (g_vc.st[i][0] == nullptr || memcmp(&d, &g_vc.desc[i], sizeof(d)) != 0)
        {
            rel(g_vc.st[i][0]);
            rel(g_vc.st[i][1]);
            g_vc.st[i][0] = g_vc.st[i][1] = nullptr;
            D3D11_TEXTURE2D_DESC sd = d;
            sd.Usage = D3D11_USAGE_STAGING;
            sd.BindFlags = 0;
            sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            sd.MiscFlags = 0;
            if (FAILED(dev->CreateTexture2D(&sd, nullptr, &g_vc.st[i][0])) ||
                FAILED(dev->CreateTexture2D(&sd, nullptr, &g_vc.st[i][1])))
            {
                rel(g_vc.st[i][0]);
                rel(g_vc.st[i][1]);
                g_vc.st[i][0] = g_vc.st[i][1] = nullptr;
                rel(t1);
                rel(t2);
                readFail = true;
                continue;
            }
            g_vc.desc[i] = d;
        }
        const bool wasInDup = t_inDup;
        t_inDup = true;
        c->CopyResource(g_vc.st[i][0], t1);
        c->CopyResource(g_vc.st[i][1], t2);
        t_inDup = wasInDup;
        rel(t1);
        rel(t2);
        const TexelDiff td = texel_diff(c, g_vc.st[i][0], g_vc.st[i][1], d, sub1);
        if (td.tb != 0 && !td.mapped)
            readFail = true;
        differAll += td.differ;
        if (at < sizeof(line))
            at += static_cast<size_t>(_snprintf_s(line + at, sizeof(line) - at, _TRUNCATE,
                "%s%s%d f%d %llu/%llu%s", at ? ", " : "", depth ? "ds" : "rt", depth ? 0 : i,
                static_cast<int>(d.Format), static_cast<unsigned long long>(td.differ),
                static_cast<unsigned long long>(static_cast<uint64_t>(td.w) * td.h),
                td.tb == 0 ? " (format not compared)" : td.mapped ? "" : " (READBACK FAILED)"));
    }
    ++g_vc.runs;
    if (differAll != 0 || readFail)
        ++g_vc.failed;
    BVR_INFO("Stereo views check (TEST 1262): batch %u of the frame, %u draws, view 1 against "
             "view 2 - differing texels: %s (%llu check(s), %llu failed so far).",
             g_vc.pick - 1, b.nRec, at ? line : "no comparable target",
             static_cast<unsigned long long>(g_vc.runs), static_cast<unsigned long long>(g_vc.failed));
}

void views_check_frame()
{
    if (g_vc.pick >= g_vc.frameBatches)
        g_vc.pick = 0;
    g_vc.frameBatches = 0;
}

bool g_inFlush = false;

/* TEST 1390: THE GPU TRAIL - WHERE A HANG STOPPED. A TDR names no draw, and the
   CPU runs a frame or two ahead, so the CPU side cannot say what the GPU was on.
   An event query is ended at fixed points (before and after each grouped batch's
   replay, before DLSS, around our Present work); polled without a flush, the last
   one done and the first one not done bracket the work the GPU never finished.
   ~2 queries per batch, no waits. gpu_trail = 0 off. Written on the render thread
   only; the crash reports read it racily, which is fine.
   TEST 1500: TM_STEP marks name each pass of our Present work (stereo_trail_step),
   and every mark but the batch ones runs with grouping off too - the AMD device
   losses happen on 0.3.0 without grouping, on the map and in menus. */
enum TrailKind : uint8_t { TM_REPLAY, TM_REPLAYED, TM_NGX, TM_PRESENT, TM_SUBMITTED, TM_STEP };
struct TrailMark
{
    uint64_t    frame;
    uint64_t    batch;
    uint32_t    recs;
    uint8_t     why;
    uint8_t     kind;
    uint8_t     views;
    const char* step;     /* TM_STEP: a string literal naming the pass just issued */
};
constexpr uint32_t    kTrail = 512;
ID3D11Query*          g_trailQ[kTrail] = {};
TrailMark             g_trailM[kTrail] = {};
std::atomic<uint64_t> g_trailIssued{ 0 }, g_trailDone{ 0 };
bool                  g_trailDead = false;   /* a GetData failed: device gone, stop touching it */

bool trail_on(TrailKind kind)
{
    static const bool want = config_float("gpu_trail", 1.0f) != 0.0f;
    if (!want || g_trailDead)
        return false;
    if (kind > TM_REPLAYED)
        return true;
    return group_mode() >= 2 && g_groupOn.load(std::memory_order_relaxed);
}

void trail_poll(ID3D11DeviceContext* c)
{
    uint64_t done = g_trailDone.load(std::memory_order_relaxed);
    const uint64_t issued = g_trailIssued.load(std::memory_order_relaxed);
    while (done < issued)
    {
        const HRESULT hr = c->GetData(g_trailQ[done % kTrail], nullptr, 0, D3D11_ASYNC_GETDATA_DONOTFLUSH);
        if (hr == S_FALSE)
            break;
        if (FAILED(hr))
        {
            g_trailDead = true;
            break;
        }
        ++done;
    }
    g_trailDone.store(done, std::memory_order_relaxed);
}

void trail_mark(ID3D11DeviceContext* c, TrailKind kind, uint64_t batch = 0, uint32_t recs = 0, int why = 0,
                const char* step = nullptr)
{
    if (c == nullptr || c != engine_context() || !trail_on(kind) || GetCurrentThreadId() != present_thread_id())
        return;                                  /* render thread only: the lock may be off */
    trail_poll(c);
    const uint64_t seq = g_trailIssued.load(std::memory_order_relaxed);
    if (seq - g_trailDone.load(std::memory_order_relaxed) >= kTrail)
        return;                                  /* the GPU is 512 marks behind: keep the old ones */
    ID3D11Query*& q = g_trailQ[seq % kTrail];
    if (q == nullptr)
    {
        const D3D11_QUERY_DESC d = { D3D11_QUERY_EVENT, 0 };
        if (engine_device() == nullptr || FAILED(engine_device()->CreateQuery(&d, &q)))
        {
            q = nullptr;
            return;
        }
    }
    g_trailM[seq % kTrail] = { present_frame_count(), batch, recs, static_cast<uint8_t>(why),
                               kind, static_cast<uint8_t>(g_viewCount), step };
    c->End(q);
    g_trailIssued.store(seq + 1, std::memory_order_relaxed);
}

void trail_name(uint64_t seq, char* out, size_t n)
{
    const TrailMark& m = g_trailM[seq % kTrail];
    static const char* const kWhat[] = { "start of the replay of grouped batch", "end of the replay of grouped batch",
                                         "DLSS", "the engine's frame end (our Present work next)",
                                         "the end of our Present work (compose/submit)" };
    if (m.kind <= TM_REPLAYED)
        _snprintf_s(out, n, _TRUNCATE, "frame %llu, %s %llu (%u draws x %u extra view(s), flushed for '%s')",
                    static_cast<unsigned long long>(m.frame), kWhat[m.kind], static_cast<unsigned long long>(m.batch),
                    m.recs, m.views, m.why < GW_COUNT ? kGroupWhy[m.why] : "?");
    else if (m.kind == TM_STEP)
        _snprintf_s(out, n, _TRUNCATE, "frame %llu, our Present work after '%s'",
                    static_cast<unsigned long long>(m.frame), m.step ? m.step : "?");
    else
        _snprintf_s(out, n, _TRUNCATE, "frame %llu, %s", static_cast<unsigned long long>(m.frame),
                    kWhat[m.kind < 5 ? m.kind : 4]);
}

void trail_describe(char* out, size_t n)
{
    const uint64_t issued = g_trailIssued.load(std::memory_order_relaxed);
    const uint64_t done = g_trailDone.load(std::memory_order_relaxed);
    if (issued == 0)
    {
        _snprintf_s(out, n, _TRUNCATE, "GPU trail: no marks (gpu_trail 0, or no Present yet)");
        return;
    }
    char a[200] = "nothing yet", b[200] = {};
    if (done != 0)
        trail_name(done - 1, a, sizeof(a));
    if (done == issued)
    {
        _snprintf_s(out, n, _TRUNCATE, "GPU trail: the GPU had finished every mark, the last = %s - "
                    "whatever stopped it came after that", a);
        return;
    }
    trail_name(done, b, sizeof(b));
    _snprintf_s(out, n, _TRUNCATE, "GPU trail: last FINISHED = %s; first NOT finished = %s - the GPU stopped "
                "between those two (%llu marks queued behind)", a, b,
                static_cast<unsigned long long>(issued - done - 1));
}

void group_flush(GroupWhy why)
{
    GroupBatch& b = g_batch;
    if (!b.open || g_inFlush)
        return;
    if (GetCurrentThreadId() != b.thread)
    {
        g_gCrossThread.fetch_add(1, std::memory_order_relaxed), g_totCrossThread.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    g_inFlush = true;
    const int64_t t0 = qpc_now();

    if (b.nRec != 0)
    {
        g_gWhy[why].fetch_add(1, std::memory_order_relaxed);
        g_gBatches.fetch_add(1, std::memory_order_relaxed);
        uint64_t big = g_gLargest.load(std::memory_order_relaxed);
        while (b.nRec > big && !g_gLargest.compare_exchange_weak(big, b.nRec, std::memory_order_relaxed))
            ;
    }

    /* The snapshots go up in one Map. A deferred batch then replays its second
       eye; a verified one replays into the scratch and compares; any other (the
       dry run) already ran its second eye in place. */
    uint32_t base = 0;
    const bool up = ring_upload(b.ctx, &base);
    g_arenaUsed = 0;
    if (b.nRec != 0 && (b.deferred || b.verify))
    {
        const int64_t r0 = qpc_now();
        if (!up)
            g_gReplayLost.fetch_add(b.deferred ? b.nRec : 0, std::memory_order_relaxed), g_totReplayLost.fetch_add(b.deferred ? b.nRec : 0, std::memory_order_relaxed);
        else if (b.deferred)
        {
            trail_mark(b.ctx, TM_REPLAY, b.id, b.nRec, why);   /* TEST 1390 */
            /* TEST 1279b: one save/restore around every view's replay */
            const bool bracket = g_viewCount > 1 && replay_bracket_on();
            if (bracket)
            {
                replay_open(b.ctx);
                g_replayOpen = true;
            }
            if (!g_qpSkip)                              /* TEST 1360 */
                group_replay(b.ctx, base, b.trtv, b.tdsv);
            for (int v = 2; v <= g_viewCount; ++v)      /* TEST 1262 */
            {
                if (b.shaft != 0 && g_vdef[v].zoom)
                {
                    /* TEST 1267: the sun shafts are the parent eye's, cropped */
                    if (b.shaft == 2)
                    {
                        const bool d = t_inDup;
                        if (bracket) t_inDup = g_replayWasInDup;   /* as before 1279b */
                        quad_crop_parent(b.ctx, b.mtrtv[v - 2][0],
                                         g_vdef[v].parent == 0 ? b.rtv[0] : b.trtv[0], v);
                        t_inDup = d;
                    }
                    continue;
                }
                if (b.tiny && g_vdef[v].zoom)
                {
                    /* TEST 1263: the exposure is the parent eye's */
                    const bool d = t_inDup;
                    if (bracket) t_inDup = g_replayWasInDup;
                    for (int i = 0; i < kStereoOutSlots; ++i)
                        copy_view_target(b.ctx, b.mtrtv[v - 2][i],
                                         g_vdef[v].parent == 0 ? b.rtv[i] : b.trtv[i]);
                    t_inDup = d;
                    continue;
                }
                group_replay(b.ctx, base, b.mtrtv[v - 2], b.mtdsv[v - 2], v);
            }
            if (bracket)
            {
                g_replayOpen = false;
                replay_close(b.ctx);
            }
            trail_mark(b.ctx, TM_REPLAYED, b.id, b.nRec, why);   /* TEST 1390 */
            views_check(b.ctx);
            probe_run(b.ctx, base);
        }
        else
            verify_run(b.ctx, base);
        g_tGroupReplay.fetch_add(static_cast<uint64_t>(qpc_now() - r0), std::memory_order_relaxed);
    }
    if (g_ver.armed)
        verify_disarm();              /* an empty or unreplayed verified batch */
    if (b.smpSet)
        smp_restore(b.ctx);           /* TEST 1310: the engine's own samplers back */
    b.smpSet = false;
    b.smpExtra = 0.0f;

    for (uint32_t i = 0; i < b.nRec; ++i)
        group_release(g_recs[i]);
    for (uint32_t i = 0; i < g_nBind; ++i)
        rel(g_binds[i].p);
    g_nBind = 0;
    for (int i = 0; i < kStereoOutSlots; ++i)
    {
        rel(b.rtv[i]);
        rel(b.trtv[i]);
        b.rtv[i] = b.trtv[i] = nullptr;
    }
    rel(b.dsv);
    rel(b.tdsv);
    b.dsv = b.tdsv = nullptr;
    for (int m = 0; m < kStereoMaxViews - 1; ++m)
    {
        for (auto& t : b.mtrtv[m])
        {
            rel(t);
            t = nullptr;
        }
        rel(b.mtdsv[m]);
        b.mtdsv[m] = nullptr;
    }
    b.nRec = 0;
    b.open = false;
    b.deferred = b.verify = false;
    ++b.id;

    const int64_t spent = qpc_now() - t0;
    t_flushTicks += spent;            /* TEST 1269 */
    g_tGroupFlush.fetch_add(static_cast<uint64_t>(spent), std::memory_order_relaxed);
    g_inFlush = false;
}

void group_set_on(bool on, const char* why);

/* A duplicated draw, about to run: joins the open batch, or flushes it and opens
   one of its own. True when its second eye is deferred to the batch replay. */
bool group_join(ID3D11DeviceContext* c, const StereoOp& op, bool vrsEye)
{
    const int64_t t0 = qpc_now();
    if (!group_caps(c))
    {
        group_set_on(false, "no constant-buffer offsetting on this GPU");
        return false;
    }

    GroupBatch& b = g_batch;
    if (b.open)
    {
        bool same = b.ctx == c && b.dsv == op.dsv && b.tdsv == op.tdsv && b.shaft == op.shaft;
        for (int i = 0; same && i < kStereoOutSlots; ++i)
            same = b.rtv[i] == op.rtv[i] && b.trtv[i] == op.trtv[i];
        if (!same)
            group_flush(GW_TARGETS);
        else if (b.nRec >= kGroupMaxRec || g_arenaUsed > kArenaMax)
            group_flush(GW_CAPACITY);
    }

    if (!group_record(c, op, vrsEye))
    {
        group_flush(GW_UNRECORDABLE);
        g_gUnrec.fetch_add(1, std::memory_order_relaxed), g_totUnrec.fetch_add(1, std::memory_order_relaxed);
        g_tGroupRec.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
        return false;
    }

    if (!b.open)
    {
        b.open = true;
        b.thread = GetCurrentThreadId();
        b.ctx = c;
        for (int i = 0; i < kStereoOutSlots; ++i)
        {
            if ((b.rtv[i] = op.rtv[i]) != nullptr) b.rtv[i]->AddRef();
            if ((b.trtv[i] = op.trtv[i]) != nullptr) b.trtv[i]->AddRef();
        }
        if ((b.dsv = op.dsv) != nullptr) b.dsv->AddRef();
        if ((b.tdsv = op.tdsv) != nullptr) b.tdsv->AddRef();
        b.tiny = op.tiny;
        b.shaft = op.shaft;
        for (int m = 0; m < op.nMore; ++m)
        {
            for (int i = 0; i < kStereoOutSlots; ++i)
                if ((b.mtrtv[m][i] = op.more[m].trtv[i]) != nullptr) b.mtrtv[m][i]->AddRef();
            if ((b.mtdsv[m] = op.more[m].tdsv) != nullptr) b.mtdsv[m]->AddRef();
        }

        /* stereo_group_draws 2: depth-only batches (the prepass) replay; 3: all.
           A depth-only batch now and then is verified instead (immediate + a
           replay into a scratch, compared). */
        bool depthOnly = op.dsv != nullptr;
        for (int i = 0; depthOnly && i < kStereoOutSlots; ++i)
            depthOnly = op.rtv[i] == nullptr;
        const int mode = group_mode();
        b.deferred = mode >= 3 || (mode == 2 && depthOnly);
        if (b.deferred && verify_arm(c, op))
        {
            b.verify = true;
            b.deferred = false;
        }
        b.smpExtra = b.deferred ? smp_outer_extra() : 0.0f;   /* TEST 1310 */
    }
    if (b.smpExtra != 0.0f)
    {
        /* TEST 1310: view 0 is the engine's own draw, about to run - its twins now */
        const GroupRec& r = g_recs[b.nRec];
        const float rx = rec_smp_extra(r, b.smpExtra);   /* TEST 1351: foliage only by default */
        for (uint32_t i = r.bind0; i < r.bind0 + r.nBind; ++i)
        {
            const GroupBind& x = g_binds[i];
            if (x.kind != 2 || x.stage != 4)
                continue;
            ID3D11SamplerState* p = static_cast<ID3D11SamplerState*>(x.p);
            ID3D11SamplerState* t = smp_map(c, p, 0, rx);   /* no extra: a left twin goes back */
            if (t != p)
            {
                c->PSSetSamplers(x.slot, 1, &t);
                b.smpSet = true;
            }
        }
    }
    ++b.nRec;
    g_gRecords.fetch_add(1, std::memory_order_relaxed);
    g_tGroupRec.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
    return b.deferred;
}

bool group_toggle_file_present()
{
    wchar_t docs[MAX_PATH] = {};
    if (FAILED(SHGetFolderPathW(nullptr, CSIDL_MYDOCUMENTS, nullptr, 0, docs)))
        return false;
    wchar_t path[MAX_PATH] = {};
    _snwprintf_s(path, _TRUNCATE,
                 L"%s\\Mount and Blade II Bannerlord\\Logs\\BannerlordVR.Group.toggle", docs);
    if (GetFileAttributesW(path) == INVALID_FILE_ATTRIBUTES)
        return false;
    DeleteFileW(path);
    return true;
}

void group_set_on(bool on, const char* why)
{
    if (g_groupOn.exchange(on, std::memory_order_relaxed) == on)
        return;
    if (on)
        g_groupEpoch.fetch_add(1, std::memory_order_relaxed);   /* writes went untracked */
    BVR_INFO("Stereo group: %s (%s).", on ? "ON" : "OFF", why);
}

/* Per Present, render thread: the frame's last flush, the block cache emptied,
   the toggle file and the A/B timer. */
void group_frame()
{
    group_flush(GW_PRESENT);
    verify_frame();
    views_check_frame();
    if (group_mode() <= 0)
        return;
    static bool wasLive = false;
    const bool live = group_live();
    if (wasLive && !live)
        cb_cache_clear();              /* nothing versions the buffers while off */
    wasLive = live;

    static int poll = 0;
    if (++poll >= 45)
    {
        poll = 0;
        if (group_toggle_file_present())
            group_set_on(!g_groupOn.load(std::memory_order_relaxed), "toggle file");
    }

    static const float ab = config_float("stereo_group_ab_seconds", 0.0f);
    if (ab > 0.0f)
    {
        static uint64_t next = 0;
        const uint64_t now = GetTickCount64();
        if (next == 0)
            next = now + static_cast<uint64_t>(ab * 1000.0f);
        else if (now >= next)
        {
            next = now + static_cast<uint64_t>(ab * 1000.0f);
            group_set_on(!g_groupOn.load(std::memory_order_relaxed), "A/B timer");
        }
    }
}

void group_report(uint64_t nFrames)
{
    if (group_mode() <= 0)
        return;
    const double f = static_cast<double>(nFrames ? nFrames : 1);
    const uint64_t recs = g_gRecords.exchange(0, std::memory_order_relaxed);
    const uint64_t batches = g_gBatches.exchange(0, std::memory_order_relaxed);
    const uint64_t imm = g_gImmediate.exchange(0, std::memory_order_relaxed);
    const uint64_t unrec = g_gUnrec.exchange(0, std::memory_order_relaxed);
    char why[512] = {};
    size_t at = 0;
    for (int i = 0; i < GW_COUNT; ++i)
    {
        const uint64_t n = g_gWhy[i].exchange(0, std::memory_order_relaxed);
        if (n != 0 && at < sizeof(why))
            at += static_cast<size_t>(_snprintf_s(why + at, sizeof(why) - at, _TRUNCATE,
                                                  "%s%s %.1f", at ? ", " : "", kGroupWhy[i],
                                                  static_cast<double>(n) / f));
    }
    BVR_INFO("Stereo group (TEST 1254, %s, %s): a frame %.1f draws recorded into %.1f batches "
             "(largest %llu), %.1f duplicated dispatches immediate, %.1f draws unrecordable; "
             "target swaps %.0f today -> %.0f grouped. Flushes of a batch: %s. Snapshots %.1f "
             "+ %.1f camera (%.0f KB), %.1f pinned bindings; ring wraps %llu, ring map failures "
             "%llu; record %.3f ms, flush %.3f ms (replay %.3f ms: %.1f batches, %.1f draws), "
             "constant writes %.3f ms a frame (%.1f block lookups missed); %llu cross-thread "
             "flush(es) skipped, %llu replayed draw(s) LOST. Replay state calls (TEST 1274b): "
             "%.0f made, %.0f skipped as unchanged a frame.",
             group_mode() == 1 ? "dry run" : group_mode() == 2 ? "replay depth-only" : "replay all",
             !g_groupOn.load(std::memory_order_relaxed) ? "OFF"
             : quad_mode() <= 0 ? "paused (quad views off)" : "on",
             recs / f, batches / f,
             static_cast<unsigned long long>(g_gLargest.exchange(0, std::memory_order_relaxed)),
             imm / f, unrec / f, 2.0 * (recs + imm + unrec) / f, 2.0 * (batches + imm + unrec) / f,
             why[0] ? why : "none",
             g_gSnap.exchange(0, std::memory_order_relaxed) / f,
             g_gSnapCam.exchange(0, std::memory_order_relaxed) / f,
             g_gSnapBytes.exchange(0, std::memory_order_relaxed) / 1024.0 / f,
             g_gPinned.exchange(0, std::memory_order_relaxed) / f,
             static_cast<unsigned long long>(g_gRingWraps.exchange(0, std::memory_order_relaxed)),
             static_cast<unsigned long long>(g_gRingFail.exchange(0, std::memory_order_relaxed)),
             qpc_ms(g_tGroupRec.exchange(0, std::memory_order_relaxed)) / f,
             qpc_ms(g_tGroupFlush.exchange(0, std::memory_order_relaxed)) / f,
             qpc_ms(g_tGroupReplay.exchange(0, std::memory_order_relaxed)) / f,
             g_gReplayed.exchange(0, std::memory_order_relaxed) / f,
             g_gReplayDraws.exchange(0, std::memory_order_relaxed) / f,
             qpc_ms(g_tGroupWrite.exchange(0, std::memory_order_relaxed)) / f,
             g_gCbMiss.exchange(0, std::memory_order_relaxed) / f,
             static_cast<unsigned long long>(g_gCrossThread.exchange(0, std::memory_order_relaxed)),
             static_cast<unsigned long long>(g_gReplayLost.exchange(0, std::memory_order_relaxed)),
             g_gDedupSet.exchange(0, std::memory_order_relaxed) / f,
             g_gDedupSkip.exchange(0, std::memory_order_relaxed) / f);
}

bool group_live()
{
    /* Grouping only with quad views: quad off = grouping off at once, and the
       alternating eye order (armed by perf_pingpong) takes the draws instead. */
    return group_mode() > 0 && g_groupOn.load(std::memory_order_relaxed) &&
           quad_mode() > 0 && g_active.load(std::memory_order_relaxed);
}

void group_flush_twin() { group_flush(GW_TWIN); }

} // namespace

void stereo_group_on_write(ID3D11DeviceContext* c, ID3D11Resource* r, D3D11_MAP type, bool update)
{
    (void)c;
    if (r == nullptr || (!group_live() && !g_batch.open) ||
        GetCurrentThreadId() != present_thread_id())
        return;
    const int64_t t0 = qpc_now();

    CbBlock* blk = cb_cached(r);
    if (blk == nullptr)
    {
        D3D11_RESOURCE_DIMENSION dim = D3D11_RESOURCE_DIMENSION_UNKNOWN;
        r->GetType(&dim);
        bool cb = false;
        if (dim == D3D11_RESOURCE_DIMENSION_BUFFER)
        {
            D3D11_BUFFER_DESC d = {};
            static_cast<ID3D11Buffer*>(r)->GetDesc(&d);
            cb = (d.BindFlags & D3D11_BIND_CONSTANT_BUFFER) != 0;
        }
        if (!cb)
        {
            if (update || type != D3D11_MAP_READ)
                group_flush(update ? GW_UPDATE : GW_MAP);
            g_tGroupWrite.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
            return;
        }
        blk = cb_block(r);
    }

    if (type != D3D11_MAP_READ || update)
    {
        if (blk == nullptr)
            group_flush(GW_PINNED);   /* cannot tell: assume the worst */
        else
        {
            if (g_batch.open && blk->pinBatch == g_batch.id)
                group_flush(GW_PINNED);
            ++blk->ver;
            blk->hasBytes = false;    /* stereo_group_cb_block sets it when the bytes are ours */
            blk->epoch = g_groupEpoch.load(std::memory_order_relaxed);
        }
    }
    g_tGroupWrite.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
}

uint8_t* stereo_group_cb_block(ID3D11Resource* r, uint32_t bytes)
{
    /* The render thread only: on_map also serves deferred contexts, which may be
       recorded anywhere, and the blocks are not locked. */
    if (r == nullptr || bytes == 0 || !group_live() || GetCurrentThreadId() != present_thread_id())
        return nullptr;
    CbBlock* blk = cb_block(r);
    if (blk == nullptr)
        return nullptr;
    if (blk->data == nullptr || blk->bytes != bytes)
    {
        free(blk->data);
        blk->data = static_cast<uint8_t*>(malloc(bytes));
        blk->bytes = blk->data ? bytes : 0;
        if (blk->data == nullptr)
            return nullptr;
    }
    blk->hasBytes = true;
    blk->epoch = g_groupEpoch.load(std::memory_order_relaxed);
    return blk->data;
}

void stereo_group_flush_ngx()
{
    group_flush(GW_NGX);
    trail_mark(engine_context(), TM_NGX);       /* TEST 1390 */
}
void stereo_group_flush_present()
{
    group_flush(GW_PRESENT);
    trail_mark(engine_context(), TM_PRESENT);   /* TEST 1390 */
}
void stereo_trail_submitted() { trail_mark(engine_context(), TM_SUBMITTED); }
void stereo_trail_step(const char* step) { trail_mark(engine_context(), TM_STEP, 0, 0, 0, step); }

/* TEST 1340: for the GPU LOST line. TEST 1390: + the GPU trail. No locks, no D3D
   calls - the crash handler and the watchdog call it too. */
void stereo_describe_for_crash(char* out, size_t n)
{
    const bool on = g_active.load(std::memory_order_relaxed);
    char trail[600] = {};
    trail_describe(trail, sizeof(trail));
    char vram[160] = {};
    stereo_perf_vram_describe(vram, sizeof(vram));   /* TEST 1501 */

    /* TEST 1502: which optimizations were running, and their warning signs since
       start - so one crash log says what was on without the player's cfg. Plain
       reads only (no cfg lookups: those allocate). */
    char opts[512] = {};
    const int qm = g_quadMode.load(std::memory_order_relaxed);
    const int qw = g_quadWarpOn.load(std::memory_order_relaxed);
    const int vrsP = vrs_preset_peek();
    char quad[96] = "quad views off";
    if (qm > 0)
        _snprintf_s(quad, sizeof(quad), _TRUNCATE, "quad views %d (box %.2f, outer %.2f%s)", qm,
                    g_quadBoxApplied > 0.0f ? g_quadBoxApplied : g_quadBoxWant.load(std::memory_order_relaxed),
                    xr_quad_outer_scale(), qw > 0 ? ", warp" : "");
    _snprintf_s(opts, sizeof(opts), _TRUNCATE,
                "%s, RT cache %s, cascade cache %s, CB map shadow %s, %s%s, VRS %d, depth layer %s | "
                "warning signs since start: RT-cache disagreed %llu, twin creations failed %llu, CB ring "
                "allocations failed %llu, CB slots full %llu, cross-thread flushes %llu, replayed draws lost "
                "%llu, unrecordable draws %llu, swap overflows %llu",
                quad, g_rtcOff ? "OFF (disagreed)" : "on", cascade_cache_state(),
                vp_map_shadow_on() ? "on" : "off", ngx_mode_name(), ngx_cheeky_running() ? " + Cheeky foveated" : "",
                vrsP, xr_depth_layer_ready() ? "on" : "off",
                static_cast<unsigned long long>(g_cRtcBad.load(std::memory_order_relaxed)),
                static_cast<unsigned long long>(g_cTwinFail.load(std::memory_order_relaxed)),
                static_cast<unsigned long long>(g_totRingFail.load(std::memory_order_relaxed)),
                static_cast<unsigned long long>(g_cCbFull.load(std::memory_order_relaxed)),
                static_cast<unsigned long long>(g_totCrossThread.load(std::memory_order_relaxed)),
                static_cast<unsigned long long>(g_totReplayLost.load(std::memory_order_relaxed)),
                static_cast<unsigned long long>(g_totUnrec.load(std::memory_order_relaxed)),
                static_cast<unsigned long long>(g_totSwapOverflow.load(std::memory_order_relaxed)));
    _snprintf_s(out, n, _TRUNCATE, "stereo %s (%.1f s after it went on), %d extra view(s), grouping %s; %s; %s; %s",
                on ? "on" : "off", on ? static_cast<double>(GetTickCount64() - g_activeTick) / 1000.0 : 0.0,
                g_viewCount,
                group_mode() <= 0 ? "not configured (stereo_group_draws = 0)"
                : !g_groupOn.load(std::memory_order_relaxed) ? "configured but OFF"
                : quad_mode() <= 0 ? "paused (quad views off)"
                : group_mode() == 1 ? "ON (dry run)" : "ON (replaying)", opts, vram, trail);
}

/* TEST 1270: the bound render targets and their ViewInfos, kept between draws.
   ~4,400 operations a frame asked OMGetRenderTargets and looked up each view's
   info (0.9 ms in a town); the targets change only at OMSetRenderTargets(+UAVs),
   whose hooks bump g_rtGen, so within one generation the answer is the same. The
   references are held (so nothing cached can die under it) and dropped at every
   frame boundary. On timed frames the real binding is compared; any difference
   turns the cache off for the run. stereo_rt_cache = 0 disables it. */
struct RtCache
{
    ID3D11DeviceContext*    ctx = nullptr;
    DWORD                   thread = 0;
    uint32_t                gen = 0;
    ID3D11RenderTargetView* rtv[kStereoOutSlots] = {};
    ID3D11DepthStencilView* dsv = nullptr;
    ViewInfo                rtvInfo[kStereoOutSlots] = {};
    ViewInfo                dsvInfo = {};
    bool                    rtvOk[kStereoOutSlots] = {};
    bool                    dsvOk = false;
};
RtCache g_rtc;

void rt_cache_drop()
{
    for (auto& r : g_rtc.rtv)
    {
        if (r) r->Release();
        r = nullptr;
    }
    if (g_rtc.dsv) g_rtc.dsv->Release();
    g_rtc.dsv = nullptr;
    g_rtc.ctx = nullptr;
    g_rtc.gen = 0;
}

void outputs_fetch(ID3D11DeviceContext* c, StereoOp& op, ViewInfo* rtvInfo, bool* rtvOk,
                   ViewInfo& dsvInfo, bool& dsvOk, bool check)
{
    static const bool on = config_bool("stereo_rt_cache", true);
    const uint32_t gen = g_rtGen.load(std::memory_order_relaxed);
    if (on && !g_rtcOff && g_rtc.ctx == c && g_rtc.gen == gen && g_rtc.thread == GetCurrentThreadId())
    {
        bool same = true;
        if (check)
        {
            ID3D11RenderTargetView* r[kStereoOutSlots] = {};
            ID3D11DepthStencilView* d = nullptr;
            c->OMGetRenderTargets(kStereoOutSlots, r, &d);
            same = d == g_rtc.dsv;
            for (int i = 0; i < kStereoOutSlots; ++i)
            {
                same = same && r[i] == g_rtc.rtv[i];
                if (r[i]) r[i]->Release();
            }
            if (d) d->Release();
            if (!same)
            {
                g_cRtcBad.fetch_add(1, std::memory_order_relaxed);
                g_rtcOff = true;
                rt_cache_drop();
                BVR_WARN("Stereo (TEST 1270): the render-target cache disagreed with what is bound - "
                         "a bind the hooks did not see. Cache off for this run.");
            }
        }
        if (same)
        {
            for (int i = 0; i < kStereoOutSlots; ++i)
            {
                if ((op.rtv[i] = g_rtc.rtv[i]) != nullptr) op.rtv[i]->AddRef();
                rtvInfo[i] = g_rtc.rtvInfo[i];
                rtvOk[i] = g_rtc.rtvOk[i];
            }
            if ((op.dsv = g_rtc.dsv) != nullptr) op.dsv->AddRef();
            dsvInfo = g_rtc.dsvInfo;
            dsvOk = g_rtc.dsvOk;
            g_cRtcHit.fetch_add(1, std::memory_order_relaxed);
            return;
        }
    }

    g_cRtcMiss.fetch_add(1, std::memory_order_relaxed);
    c->OMGetRenderTargets(kStereoOutSlots, op.rtv, &op.dsv);
    for (int i = 0; i < kStereoOutSlots; ++i)
        rtvOk[i] = op.rtv[i] != nullptr && view_info(op.rtv[i], 0, rtvInfo[i]);
    dsvOk = op.dsv != nullptr && view_info(op.dsv, 1, dsvInfo);
    if (!on || g_rtcOff)
        return;
    rt_cache_drop();
    for (int i = 0; i < kStereoOutSlots; ++i)
    {
        if ((g_rtc.rtv[i] = op.rtv[i]) != nullptr) g_rtc.rtv[i]->AddRef();
        g_rtc.rtvInfo[i] = rtvInfo[i];
        g_rtc.rtvOk[i] = rtvOk[i];
    }
    if ((g_rtc.dsv = op.dsv) != nullptr) g_rtc.dsv->AddRef();
    g_rtc.dsvInfo = dsvInfo;
    g_rtc.dsvOk = dsvOk;
    g_rtc.ctx = c;
    g_rtc.thread = GetCurrentThreadId();
    g_rtc.gen = gen;
}

/* TEST 1269: splits begin_op's time into phases; does nothing on untimed frames. */
struct PhaseClock
{
    int64_t t = 0, f = 0;
    bool on = false;
    void start(int64_t t0) { t = t0; f = t_flushTicks; on = t0 != 0; }
    void mark(int ph)
    {
        if (!on)
            return;
        const int64_t now = qpc_now();
        const int64_t fl = t_flushTicks - f;
        const int64_t own = now - t - fl;
        g_tPh[ph].fetch_add(static_cast<uint64_t>(own > 0 ? own : 0), std::memory_order_relaxed);
        g_tPh[PH_FLUSH].fetch_add(static_cast<uint64_t>(fl > 0 ? fl : 0), std::memory_order_relaxed);
        t = now;
        f = t_flushTicks;
    }
};

static bool begin_op(ID3D11DeviceContext* c, StereoOp& op, bool compute)
{
    op.masked = false;
    op.maskRs = nullptr;
    op.duplicate = false;
    op.tiny = false;
    op.shaft = 0;
    op.terrain = 0;
    op.compute = compute;
    op.nSwap = 0;
    memset(op.rtv, 0, sizeof(op.rtv));
    op.dsv = nullptr;
    memset(op.uav, 0, sizeof(op.uav));
    memset(op.trtv, 0, sizeof(op.trtv));
    op.tdsv = nullptr;
    memset(op.tuav, 0, sizeof(op.tuav));
    op.nMore = 0;

    if (!g_active.load(std::memory_order_relaxed) || c == nullptr || ignored())
        return false;

    if (compute)
        group_flush(GW_DISPATCH);      /* TEST 1250: dispatches stay immediate */

    /* TEST 1251: a draw's fetched bindings go to the grouping recorder instead
       of being released (stash_end in stereo_begin releases what it leaves). */
    const bool stash = !compute && group_live();
    if (stash)
        stash_begin();

    /* Zero means this frame is not being timed - see kTimeEvery. */
    const int64_t t0 = g_timeOps.load(std::memory_order_relaxed) ? qpc_now() : 0;
    g_cOps.fetch_add(1, std::memory_order_relaxed);
    PhaseClock ph;
    ph.start(t0);

    static const int kDrawStages[5] = { 0, 1, 2, 3, 4 };
    static const int kCsStage[1] = { 5 };
    const int* stages = compute ? kCsStage : kDrawStages;
    const int nStages = compute ? 1 : 5;

    bool vd = false;
    bool refuse = false;
    bool mainCb = false;          /* a declared constant slot holds the main view */
    bool lightCb = false;         /* one holds a light view at the player (shadows) */
    uint32_t csUav = 0xFFu;
    uint32_t why = 0;
    ViewInfo swapVi[kStereoSwapMax];   /* TEST 1271: each SRV swap's info (twins included) */

    for (int si = 0; si < nStages; ++si)
    {
        const int st = stages[si];
        ID3D11DeviceChild* sh = get_stage_shader(c, st);
        if (sh == nullptr)
            continue;

        ShaderDecl d;
        const bool known = decl_of(sh, d);
        if (stash)
        {
            g_stash.sh[st] = sh;
            g_stash.smp[st] = known ? d.smp : 0xFFFFu;
            if (known)
            {
                g_stash.cbDecl[st] = d.cb;
                g_stash.tDecl[st][0] = d.t[0];
                g_stash.tDecl[st][1] = d.t[1];
                g_stash.smpDecl[st] = d.smp == 0xFFFFu ? 0 : d.smp;
            }
        }
        else
            sh->Release();
        if (!known)
        {
            g_cUnknownDecl.fetch_add(1, std::memory_order_relaxed);
            d.flags = 0;
            d.cb = (1u << 14) - 1;
            d.uav = 0xFFu;
            d.t[0] = d.t[1] = ~0ull;
            d.shared[0] = d.shared[1] = 0;
        }
        ph.mark(PH_SHADER);

        if (st == 5)
            csUav = d.uav;
        else if (st == 4 && known && d.uav != 0)
            refuse = true;        /* pixel-shader UAVs: measured absent; not handled */
        if ((d.flags & DECL_UAV_HIGH) != 0)
            refuse = true;

        /* constants: the declared slots, fetched as one range */
        if (d.cb != 0)
        {
            const int lo = lowest_bit(d.cb), hi = highest_bit(d.cb);
            ID3D11Buffer* b[14] = {};
            get_stage_cbs(c, st, static_cast<UINT>(lo), static_cast<UINT>(hi - lo + 1), b);
            for (int i = 0; i <= hi - lo; ++i)
            {
                if (b[i] == nullptr)
                    continue;
                const int slot = lo + i;
                ID3D11Buffer* shadow = ((d.cb >> slot) & 1u) ? cb_shadow_live(b[i]) : nullptr;
                if (shadow != nullptr && op.nSwap < kStereoSwapMax)
                {
                    StereoSwap& s = op.swap[op.nSwap++];
                    s.stage = static_cast<uint8_t>(st);
                    s.isSrv = 0;
                    s.slot = static_cast<uint8_t>(slot);
                    s.pad = 0;
                    s.orig = b[i];          /* keeps the Get's reference */
                    s.twin = shadow;
                    if (why == 0)
                        why = why_code(WHY_CB, st, slot);
                    vd = true;
                    mainCb = true;
                    continue;
                }
                /* TEST 1263: postfxf with focus-view copies - a rider: view 1
                   keeps the engine's (twin = orig), focus views get theirs. It
                   never makes the operation per-view by itself. */
                if (shadow == nullptr && ((d.cb >> slot) & 1u) != 0 && quad_live() &&
                    cb_rider_live(b[i]) && op.nSwap < kStereoSwapMax)
                {
                    StereoSwap& s = op.swap[op.nSwap++];
                    s.stage = static_cast<uint8_t>(st);
                    s.isSrv = 0;
                    s.slot = static_cast<uint8_t>(slot);
                    s.pad = 1;
                    s.orig = b[i];
                    s.twin = b[i];
                    continue;
                }
                if (shadow != nullptr)
                    g_cSwapOverflow.fetch_add(1, std::memory_order_relaxed), g_totSwapOverflow.fetch_add(1, std::memory_order_relaxed), refuse = true;
                else if (((d.cb >> slot) & 1u) != 0 && cb_light_live(b[i]))
                    lightCb = true;
                if (stash && ((d.cb >> slot) & 1u) != 0)
                    stash_push(b[i], st, 0, slot);
                else
                    b[i]->Release();
            }
        }
        ph.mark(PH_CB);

        /* textures: the declared slots whose subresources differ between the eyes.
         *
         * FETCHED IN RUNS, NOT AS ONE RANGE.
         *
         * This used to ask for everything between the lowest and highest
         * declared slot and then skip what it did not want. The shadow casters
         * declare t0 alongside the terrain virtual texture's t44 and t47, so
         * that was 48 views fetched for three - and every fetched view is an
         * AddRef the loop then has to Release, per stage, per draw, for ~810
         * cascade draws a frame.
         *
         * Runs are merged across gaps of up to kSrvGap because the opposite
         * mistake is just as easy: one call per scattered slot pays more in
         * call overhead than the refcounts it saves. Measured, not guessed -
         * the 187 shaders with texture declarations in the 20260917_201428
         * capture, costed as (views fetched) + ratio * (Get* calls), where
         * ratio is what one locked Get* costs against one AddRef/Release:
         *
         *     ratio   gap=2    gap=4    gap=8    gap=12   gap=16
         *       4    -42.5%   -45.4%   -43.1%   -40.3%   -32.3%
         *      10     -6.3%   -18.6%   -23.0%   -23.3%   -21.0%
         *      20    +32.1%   +10.0%    -1.5%    -5.3%    -9.0%
         *
         * Note gap=0 (split on every gap) is +69.6% - WORSE than fetching the
         * whole range. 8 sits in the flat optimum for every plausible ratio and
         * is the last value that is still a win if Get* turns out to be dear.
         * The shadow-caster shape t0 + t44/t47 comes out as 5 views in two
         * fetches instead of 48 in one. */
        if ((d.t[0] | d.t[1]) != 0)
        {
            const bool cachedRuns = known && perf_shader_runs();
            int runIndex = 0;
            const int kSrvGap = 8;
            const int last = d.t[1] ? 64 + highest_bit(d.t[1]) : highest_bit(d.t[0]);
            int lo = d.t[0] ? lowest_bit(d.t[0]) : 64 + lowest_bit(d.t[1]);

            /* Zeroed once per stage, as before - get_stage_srvs fills exactly
               the slots it is asked for, so runs after the first reuse it. */
            ID3D11ShaderResourceView* v[D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT] = {};

            while (cachedRuns ? runIndex < d.srvRuns.count : lo <= last)
            {
                if (!cachedRuns && !slot_declared(d, lo)) { ++lo; continue; }

                /* Extend while the next declared slot is within kSrvGap of the
                   run so far - the bound grows with hi, so a contiguous block
                   is taken whole and only a real gap ends the run. */
                int hi = lo;
                if (cachedRuns)
                {
                    const SrvRun& run = d.srvRuns.runs[runIndex++];
                    lo = run.first;
                    hi = run.last;
                }
                else
                {
                    for (int look = lo + 1; look <= last && look <= hi + kSrvGap; ++look)
                        if (slot_declared(d, look)) hi = look;
                }

                get_stage_srvs(c, st, static_cast<UINT>(lo), static_cast<UINT>(hi - lo + 1), v);
                for (int i = 0; i <= hi - lo; ++i)
                {
                    if (v[i] == nullptr)
                        continue;
                    const int slot = lo + i;
                    const bool shared = ((d.shared[slot >> 6] >> (slot & 63)) & 1ull) != 0 &&
                                        vt_reads_shared();
                    ViewInfo vi;
                    if (slot_declared(d, slot) && view_info(v[i], 3, vi) &&
                        (div_vi(vi) & vi.mask) != 0)
                    {
                        if (shared)
                        {
                            g_cVtShared.fetch_add(1, std::memory_order_relaxed);
                            if (stash)
                                stash_push(v[i], st, 1, slot);
                            else
                                v[i]->Release();
                            continue;
                        }
                        if (op.nSwap < kStereoSwapMax)
                        {
                            StereoSwap& s = op.swap[op.nSwap++];
                            s.stage = static_cast<uint8_t>(st);
                            s.isSrv = 1;
                            s.slot = static_cast<uint8_t>(slot);
                            s.pad = 0;
                            s.orig = v[i];
                            s.twin = nullptr;   /* made below, only if duplicating */
                            swapVi[op.nSwap - 1] = vi;
                            if (why == 0)
                                why = why_code(WHY_SRV, st, slot);
                            vd = true;
                            continue;
                        }
                        g_cSwapOverflow.fetch_add(1, std::memory_order_relaxed), g_totSwapOverflow.fetch_add(1, std::memory_order_relaxed);
                        refuse = true;
                    }
                    if (stash && slot_declared(d, slot))
                        stash_push(v[i], st, 1, slot);
                    else
                        v[i]->Release();
                }

                lo = hi + 1;
            }
        }
        ph.mark(PH_SRV);
    }

    /* outputs */
    DsUse ds = { false, false };
    ViewInfo rtvInfo[kStereoOutSlots] = {};
    ViewInfo uavInfo[kStereoOutSlots] = {};
    ViewInfo dsvInfo = {};
    if (compute)
    {
        c->CSGetUnorderedAccessViews(0, kStereoOutSlots, op.uav);
        for (int i = 0; i < kStereoOutSlots; ++i)
        {
            if (op.uav[i] != nullptr && ((csUav >> i) & 1u) == 0)
            {
                op.uav[i]->Release();      /* bound but not declared: untouched */
                op.uav[i] = nullptr;
            }
            if (op.uav[i] != nullptr && view_info(op.uav[i], 2, uavInfo[i]) &&
                (div_vi(uavInfo[i]) & uavInfo[i].mask) != 0)
            {
                vd = true;                  /* read-write: reads the other eye's data */
                if (why == 0)
                    why = why_code(WHY_UAV, 5, i);
            }
        }
    }
    else
    {
        bool rtvOk[kStereoOutSlots] = {};
        bool dsvOk = false;
        outputs_fetch(c, op, rtvInfo, rtvOk, dsvInfo, dsvOk, t0 != 0);   /* TEST 1270 */
        for (int i = 0; i < kStereoOutSlots; ++i)
        {
            if (op.rtv[i] != nullptr && rtvOk[i] &&
                (div_vi(rtvInfo[i]) & rtvInfo[i].mask) != 0)
            {
                vd = true;                  /* blending into, or partly over, a per-eye image */
                if (why == 0)
                    why = why_code(WHY_RTV, 4, i);
            }
        }
        if (op.dsv != nullptr)
        {
            ds = depth_use(c);
            if (dsvOk && (ds.read || ds.write) &&
                (div_vi(dsvInfo) & dsvInfo.mask) != 0)
            {
                vd = true;                  /* depth-tested against a per-eye depth */
                if (why == 0)
                    why = why_code(WHY_DSV, 4, 0);
            }
        }
    }

    ph.mark(PH_OUT);

    /* TEST 1252: a draw into other targets ends the open batch HERE, before the
       pass timer below opens the next pass - a replay's GPU time stays in the
       pass it belongs to. */
    if (!compute && g_batch.open)
    {
        bool same = g_batch.dsv == op.dsv;
        for (int i = 0; same && i < kStereoOutSlots; ++i)
            same = g_batch.rtv[i] == op.rtv[i];
        if (!same)
            group_flush(GW_TARGETS);
    }

    /* TEST 196: the GPU time of each pass, on a sampled frame (stereo_perf). */
    {
        ID3D11Resource* first = nullptr;
        int count = 0;
        for (int i = 0; i < kStereoOutSlots; ++i)
        {
            ID3D11Resource* r = compute ? uavInfo[i].res : rtvInfo[i].res;
            if (r == nullptr)
                continue;
            if (first == nullptr)
                first = r;
            ++count;
        }
        if (first == nullptr && !compute && dsvInfo.res != nullptr)
            stereo_perf_pass(c, dsvInfo.res, 1, 0);
        else
            stereo_perf_pass(c, first, compute ? 2 : 0, count);
    }
    ph.mark(PH_PASS);

    const bool dsvOut = op.dsv != nullptr && ds.write;

    /* A LIGHT-SPACE PASS IS SHARED, WHATEVER IT SAMPLES (TEST 182).
     *
       The shadow cascades are one for both eyes by definition - the sun does not
       move with the eye. TEST 181's census still showed ~100k cascade operations
       per 10 s re-issued, "first: per-eye texture PS t47": alpha-tested foliage
       and terrain casters sample the virtual-texture page table (t47) and cache
       (t44), which went per-eye because the passes updating them bind the camera
       constants. One such caster made its cascade slice per-eye, every later
       caster in that slice then depth-tested "a per-eye depth" and ran twice, and
       the lighting pass read a shadow atlas whose other slices were stale in the
       second eye - the missing right-eye shadows. Replayed with the page table
       tainted: 162 cascade draws a frame re-issued before, 0 with this.
     *
       A pass whose declared per-view constants are a light view at the player's
       position, and none the main view, runs once and reads the first eye's
       inputs. stereo_light_shared = 0 restores TEST 181. */
    if (vd && lightCb && !mainCb && light_passes_shared())
    {
        g_cLightShared.fetch_add(1, std::memory_order_relaxed);
        vd = false;
    }

    if (!vd)
    {
        group_flush(GW_NOT_VD);
        /* A write the second eye does not repeat leaves the twin's copy of those
           subresources out of date. */
        for (int i = 0; i < kStereoOutSlots; ++i)
        {
            if (rtvInfo[i].res != nullptr)
                mark_shared_write_p(st_of(rtvInfo[i]), rtvInfo[i].mask);
            if (uavInfo[i].res != nullptr)
                mark_shared_write_p(st_of(uavInfo[i]), uavInfo[i].mask);
        }
        if (dsvOut && dsvInfo.res != nullptr)
            mark_shared_write_p(st_of(dsvInfo), dsvInfo.mask);
        release_all(op);
        ph.mark(PH_NOTVD);
        if (t0) g_cPhNotVd.fetch_add(1, std::memory_order_relaxed);
        if (t0) g_tExamine.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
        return false;
    }

    g_cTainted.fetch_add(1, std::memory_order_relaxed);
    {
        ID3D11Resource* key = nullptr;
        for (int i = 0; i < kStereoOutSlots && key == nullptr; ++i)
            key = compute ? uavInfo[i].res : rtvInfo[i].res;
        if (key == nullptr && !compute)
            key = dsvInfo.res;
        census_note(key, why);
    }

    /* What this operation writes, subresource by subresource. */
    struct Out { ID3D11Resource* r; uint64_t mask; SurfState* st; };   /* st: TEST 1272 */
    /* Not zeroed: nOut bounds every read of this, and every entry below it is
       fully assigned. (rtvInfo/uavInfo/dsvInfo above are a different case and
       must stay zeroed - the branch not taken never fills its array, and the
       loop that builds outs reads both.) */
    Out outs[kStereoOutSlots * 2 + 1];
    int nOut = 0;
    for (int i = 0; i < kStereoOutSlots; ++i)
    {
        if (rtvInfo[i].res != nullptr)
            outs[nOut++] = { rtvInfo[i].res, rtvInfo[i].mask, st_of(rtvInfo[i]) };
        if (uavInfo[i].res != nullptr)
            outs[nOut++] = { uavInfo[i].res, uavInfo[i].mask, st_of(uavInfo[i]) };
    }
    if (dsvOut && dsvInfo.res != nullptr)
        outs[nOut++] = { dsvInfo.res, dsvInfo.mask, st_of(dsvInfo) };

    if (refuse)
    {
        group_flush(GW_REFUSED);
        /* The engine's own write still happens; the second eye's does not. A twin
           left as it was would silently miss this operation, so it is marked out
           of date instead and eye 1 reads the shared result. */
        for (int i = 0; i < nOut; ++i)
            mark_shared_write_p(outs[i].st, outs[i].mask);
        g_cRefused.fetch_add(1, std::memory_order_relaxed);
        release_all(op);
        ph.mark(PH_REFUSE);
        if (t0) g_tExamine.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
        return false;
    }

    /* EVERY SUBRESOURCE THIS WRITES MUST HOLD THE RIGHT PIXELS BEFORE IT RUNS -
       see prepare_write. Doing it after the original ran (TEST 164) copied this
       operation's own eye-0 result into the second eye's base.
     *
       Outputs are unbound around the copy: copying a surface that is bound for
       writing is not something D3D11 promises anything about. */
    bool needSync = false;
    for (int i = 0; i < nOut && !needSync; ++i)
    {
        SurfState s;
        state_get_p(outs[i].st, s);
        if ((outs[i].mask & ~(s.div | s.sync)) != 0)
            needSync = true;
    }

    /* A TWIN THAT IS READ MUST BE WHOLE (TEST 182). A texture view swapped to its
       twin is read in EVERY subresource it covers, not only the diverged ones -
       and since TEST 181 a view can span subresources in different states: one
       shadow cascade slice per-eye, three shared and stale in the twin. Those
       were read as they were in the twin (cleared, never drawn): no shadows in
       those cascades in the second eye. Any subresource of a read view that is
       not in step is filled from the original first. */
    struct Read { ID3D11Resource* r; uint64_t mask; };
    /* Not zeroed - nRead bounds it. 96 entries is 1536 bytes of memset that
       every duplicated op was paying for entries it never looked at. */
    Read reads[kStereoSwapMax];
    int nRead = 0;
    for (int i = 0; i < op.nSwap; ++i)
    {
        const StereoSwap& s = op.swap[i];
        if (!s.isSrv)
            continue;
        const ViewInfo& vi = swapVi[i];   /* TEST 1272: fetched in the input loop */
        SurfState st;
        state_get_p(st_of(vi), st);
        if ((vi.mask & ~(st.div | st.sync)) == 0)
            continue;
        reads[nRead++] = { vi.res, vi.mask };
        needSync = true;
    }

    if (needSync)
    {
        group_flush(GW_RESYNC);        /* the copy writes twins a batch may still read */
        t_inDup = true;
        ID3D11UnorderedAccessView* noUav[kStereoOutSlots] = {};
        UINT keep[kStereoOutSlots];
        for (auto& k : keep)
            k = static_cast<UINT>(-1);
        if (compute)
            c->CSSetUnorderedAccessViews(0, kStereoOutSlots, noUav, keep);
        else
            c->OMSetRenderTargets(0, nullptr, nullptr);

        for (int i = 0; i < nOut; ++i)
            prepare_write(c, outs[i].r, outs[i].mask);
        for (int i = 0; i < nRead; ++i)
            if (prepare_write(c, reads[i].r, reads[i].mask))
                g_cReadSync.fetch_add(1, std::memory_order_relaxed);

        if (compute)
            c->CSSetUnorderedAccessViews(0, kStereoOutSlots, op.uav, keep);
        else
            c->OMSetRenderTargets(kStereoOutSlots, op.rtv, op.dsv);
        t_inDup = false;
    }
    ph.mark(PH_SYNC);

    /* Twin views for everything the second pass binds. Any one missing means the
       second pass would write into the ORIGINAL - eye 0's image - so the whole
       operation is refused rather than half done. */
    bool ok = true;
    for (int i = 0; i < kStereoOutSlots && ok; ++i)
    {
        if (op.rtv[i] != nullptr)
            ok = (op.trtv[i] = static_cast<ID3D11RenderTargetView*>(twin_from(rtvInfo[i], op.rtv[i], 0))) != nullptr;
        if (ok && op.uav[i] != nullptr)
            ok = (op.tuav[i] = static_cast<ID3D11UnorderedAccessView*>(twin_from(uavInfo[i], op.uav[i], 2))) != nullptr;
    }
    if (ok && op.dsv != nullptr)
    {
        const bool dsvDiv = dsvInfo.res != nullptr && (div_vi(dsvInfo) & dsvInfo.mask) != 0;
        if (dsvOut || dsvDiv)
            ok = (op.tdsv = static_cast<ID3D11DepthStencilView*>(twin_from(dsvInfo, op.dsv, 1))) != nullptr;
        else
        {
            op.tdsv = op.dsv;          /* read-only and shared: the original serves */
            op.tdsv->AddRef();
        }
    }
    for (int i = 0; i < op.nSwap && ok; ++i)
    {
        StereoSwap& s = op.swap[i];
        if (s.isSrv)
            ok = (s.twin = twin_from(swapVi[i], static_cast<ID3D11View*>(s.orig), 3)) != nullptr;
    }
    ph.mark(PH_TWIN1);

    /* TEST 1262: the same for views 2..N, each into its own twins. One missing
       refuses the whole operation, as for view 1. */
    for (int v = 2; v <= g_viewCount && ok; ++v)
    {
        ViewScope vs(v);
        StereoOp::MoreView& m = op.more[v - 2];
        memset(m.trtv, 0, sizeof(m.trtv));
        memset(m.tuav, 0, sizeof(m.tuav));
        m.tdsv = nullptr;
        for (int i = 0; i < op.nSwap; ++i)
            m.twin[i] = nullptr;
        op.nMore = v - 1;
        for (int i = 0; i < kStereoOutSlots && ok; ++i)
        {
            if (op.rtv[i] != nullptr)
                ok = (m.trtv[i] = static_cast<ID3D11RenderTargetView*>(twin_from(rtvInfo[i], op.rtv[i], 0))) != nullptr;
            if (ok && op.uav[i] != nullptr)
                ok = (m.tuav[i] = static_cast<ID3D11UnorderedAccessView*>(twin_from(uavInfo[i], op.uav[i], 2))) != nullptr;
        }
        if (ok && op.dsv != nullptr)
        {
            if (op.tdsv == op.dsv)
            {
                m.tdsv = op.dsv;
                m.tdsv->AddRef();
            }
            else
                ok = (m.tdsv = static_cast<ID3D11DepthStencilView*>(twin_from(dsvInfo, op.dsv, 1))) != nullptr;
        }
        for (int i = 0; i < op.nSwap && ok; ++i)
        {
            StereoSwap& s = op.swap[i];
            if (s.isSrv)
                ok = (m.twin[i] = twin_from(swapVi[i], static_cast<ID3D11View*>(s.orig), 3)) != nullptr;
            else if (s.pad & 1)
                ok = (m.twin[i] = g_vdef[v].zoom ? cb_rider_shadow(static_cast<ID3D11Buffer*>(s.orig))
                                                 : s.orig) != nullptr;
            else
                ok = (m.twin[i] = cb_shadow_live(static_cast<ID3D11Buffer*>(s.orig))) != nullptr;
        }
    }
    ph.mark(PH_TWINN);

    if (!ok)
    {
        group_flush(GW_REFUSED);
        for (int i = 0; i < nOut; ++i)
            mark_shared_write_p(outs[i].st, outs[i].mask);
        g_cRefused.fetch_add(1, std::memory_order_relaxed);
        release_all(op);
        ph.mark(PH_REFUSE);
        if (t0) g_tExamine.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
        return false;
    }

    for (int i = 0; i < nOut; ++i)
        mark_div_p(outs[i].st != nullptr ? outs[i].st : surf_of(outs[i].r, true), outs[i].mask);

    op.duplicate = true;
    op.tiny = quad_live() && op.dsv == nullptr &&
              (compute ? all_tiny(reinterpret_cast<ID3D11View* const*>(op.uav), kStereoOutSlots)
                       : all_tiny(reinterpret_cast<ID3D11View* const*>(op.rtv), kStereoOutSlots));
    op.shaft = quad_live() && !compute ? shaft_of(c) : 0;   /* TEST 1267 */
    op.terrain = quad_live() && compute ? terrain_of(c) : 0;   /* TEST 1352 */
    if (!compute && mask_enabled())
        mask_apply(c, op);
    ph.mark(PH_TAIL);
    if (t0) g_cPhVd.fetch_add(1, std::memory_order_relaxed);
    if (t0) g_tExamine.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
    return true;
}

/* TEST 1330: the decision from the state shadow, and ping-pong - see the file. */
#include "stereo_dup_fast.inl"

bool stereo_begin(ID3D11DeviceContext* c, StereoOp& op, bool compute)
{
    note_ctx_call(c, _ReturnAddress());     /* TEST 1276: draws and dispatches */
    /* TEST 548: a probed water op is not issued at all - the caller checks
       op.skip - and nothing is held, so there is no stereo_end to come. */
    op.sao = nullptr;
    op.contact = false;
    op.aoShare = 0;
    op.fast = false;
    op.pp = false;
    op.eye1First = false;
    op.held = false;
    op.skip = water_probe_skip(c, compute);
    if (op.skip)
    {
        op.duplicate = false;
        stereo_flip_flush(c);
        return false;
    }

    /* TEST 1330: begin_op, or the same decision from the state shadow. With
       perf_shadow off this is begin_op and nothing else. */
    ShadowState* shadow = nullptr;
    const bool dup = shadow_usable() ? begin_op_any(c, op, compute, &shadow)
                                     : begin_op(c, op, compute);

    /* TEST 1290: the AO pass in quad views - each view its own disk size. */
    if (dup && compute && quad_live() && (op.sao = sao_bound(c, &op.saoSrc)) != nullptr)
    {
        if (ID3D11ComputeShader* v = sao_for_view(op.saoSrc, 0))
            c->CSSetShader(v, nullptr, 0);
    }
    if (dup && compute && quad_live())
        op.aoShare = ao_share_role(c);   /* TEST 1320 */
    if (compute && quad_live())          /* TEST 1381: map terrain census */
        if (terrain_of(c) != 0)
        {
            ++g_tdSeen;
            if (dup) ++g_tdDup;
        }

    /* TEST 1312: the shadow mask pass - view 0 (outer) without contact shadows.
       The stash still holds the bound PS here (group_join takes it next). */
    if (dup && !compute && g_contact.orig != nullptr && g_stash.on &&
        g_stash.sh[4] == g_contact.orig)
    {
        ID3D11DeviceChild* v = contact_for_view(g_stash.sh[4], 0);
        if (v != g_stash.sh[4])
        {
            c->PSSetShader(static_cast<ID3D11PixelShader*>(v), nullptr, 0);
            op.contact = true;
        }
    }

    /* TEST 427: VRS on for a re-issued eye-shaped draw, off for every other
       draw - our own work included, which reaches here as an ignored op. The
       re-issue keeps it: one map serves both eyes. A dispatch has no pixel
       shading to rate, so it leaves the state alone. */
    bool vrsEye = false;
    D3D11_VIEWPORT vp = {};
    if (!compute && c != nullptr)
        vrsEye = dup && vrs_preset() > 0 && vrs_supported() != 0 &&
                 (shadow != nullptr ? eye_viewport_shadow(c, *shadow, vp) : eye_viewport(c, vp)) &&
                 (!quad_live() || quad_vrs());   /* TEST 1294: quad's outer is already low-res -
                                    VRS on it shaded 2x2 blocks of half-res pixels (blocky, no
                                    fine AO). quad_vrs = 1 keeps it for the GPU time (TEST 1297). */

    /* TEST 1250/1252: the draw's second eye joins a batch - recorded, and in
       stereo_group_draws >= 2 deferred to the batch's replay (the hook then does
       not re-issue it). Before VRS is set: a flush in here replays other draws. */
    op.deferred = false;
    if (dup)
    {
        if (compute)
        {
            if (group_live())
                g_gImmediate.fetch_add(1, std::memory_order_relaxed);
        }
        else if (group_live())
            op.deferred = group_join(c, op, vrsEye);
        else
            group_flush(GW_TARGETS);
    }
    stash_end();

    if (!compute && c != nullptr)
        vrs_draw(c, vrsEye ? &vp : nullptr);
    return dup;
}

bool stereo_begin_draw(ID3D11DeviceContext* c, StereoOp& op)
{
    t_ppCall = true;
    const bool dup = stereo_begin(c, op, false);
    t_ppCall = false;
    return dup;
}

bool stereo_bind(ID3D11DeviceContext* c, StereoOp& op, int view)
{
    if (!op.duplicate || view < 1 || view > 1 + op.nMore)
        return false;

    if (op.eye1First)
    {
        /* TEST 1330 ping-pong: the caller's first draw went to the LAST view, left
           bound by the draw before. TEST 1341: the views run backwards from there -
           call 1 binds view N-1, ..., call N the engine's own bindings, for the
           draw the engine asked for. Plain stereo (N = 1): call 1 is the engine's. */
        if (view == 1)
            op.t0 = g_timeOps.load(std::memory_order_relaxed) ? qpc_now() : 0;
        const int actual = 1 + op.nMore - view;
        if (actual == 0)
        {
            t_inDup = true;
            shadow_hold_begin();
            c->OMSetRenderTargets(kStereoOutSlots, op.rtv, op.dsv);
            apply_swaps(c, op, false);
            shadow_hold_end(false);
            if (op.held)
            {
                shadow_hold_end(false);       /* the reversed views' hold */
                op.held = false;
            }
            t_inDup = false;
            t_view = 1;
            g_cDup.fetch_add(1, std::memory_order_relaxed);
            return true;
        }
        view = actual;
    }
    else if (view == 1)
        op.t0 = g_timeOps.load(std::memory_order_relaxed) ? qpc_now() : 0;
    if (view == 1 && g_qpSkip)
        return false;             /* TEST 1360: the other eye's outer, not rendered */
    t_inDup = true;
    t_view = view;            /* TEST 1262: stereo_eye1_args resolves this view's arguments */
    ID3D11RenderTargetView* const* rtv = view == 1 ? op.trtv : op.more[view - 2].trtv;
    ID3D11DepthStencilView* dsv = view == 1 ? op.tdsv : op.more[view - 2].tdsv;
    ID3D11UnorderedAccessView* const* uav = view == 1 ? op.tuav : op.more[view - 2].tuav;
    const ViewDef& vd = g_vdef[view];

    if (op.shaft != 0 && vd.zoom)
    {
        /* TEST 1267: a focus view's sun shafts are its eye's, cropped - not drawn. */
        if (op.shaft == 2)
            quad_crop_parent(c, rtv[0], vd.parent == 0 ? op.rtv[0] : op.trtv[0], view);
        return false;
    }

    if (op.compute && op.terrain != 0 && vd.zoom)
    {
        /* TEST 1352: the map terrain is its eye's - this view's twins take the
           eye's buffers at the last pass (the eye's dispatch already ran). */
        terrain_take(c, view, uav, vd.parent == 0 ? op.uav : op.tuav, op.terrain == 2);
        ++g_tdTake;                   /* TEST 1381 */
        return false;
    }

    if (op.aoShare != 0 && vd.zoom)
    {
        /* TEST 1320: a focus view's AO is its eye's - the upsample resamples it,
           the passes before it are not run. */
        if (op.aoShare == 2)
        {
            UINT keep[kStereoOutSlots];
            for (auto& k : keep)
                k = static_cast<UINT>(-1);
            c->CSSetUnorderedAccessViews(0, kStereoOutSlots, uav, keep);
            apply_swaps(c, op, true, view);
            ao_from_parent(c, op, view);
        }
        return false;
    }

    if (op.tiny && vd.zoom)
    {
        /* TEST 1263: a focus view's exposure is its eye's, copied - not drawn. */
        for (int i = 0; i < kStereoOutSlots; ++i)
        {
            if (op.compute)
                copy_view_target(c, uav[i], vd.parent == 0 ? op.uav[i] : op.tuav[i]);
            else
                copy_view_target(c, rtv[i], vd.parent == 0 ? op.rtv[i] : op.trtv[i]);
        }
        return false;
    }

    /* TEST 1330: a shadow-decided op puts back every bind below in stereo_end
       (the copy stays the engine's view meanwhile). TEST 1341: held from the
       first view bound, whichever that is (a reversed draw starts at N-1). */
    if (op.fast && !op.held)
    {
        shadow_hold_begin();
        op.held = true;
    }

    if (op.compute)
    {
        UINT keep[kStereoOutSlots];
        for (auto& k : keep)
            k = static_cast<UINT>(-1);
        c->CSSetUnorderedAccessViews(0, kStereoOutSlots, uav, keep);
        if (op.sao != nullptr)
        {
            ID3D11ComputeShader* v = sao_for_view(op.saoSrc, view);   /* TEST 1290 */
            c->CSSetShader(v != nullptr ? v : op.sao, nullptr, 0);
        }
    }
    else
    {
        c->OMSetRenderTargets(kStereoOutSlots, rtv, dsv);
        if (op.masked)
        {
            const D3D11_RECT all = { 0, 0, 16384, 16384 };   /* TEST 1263: a focus view has no strip */
            c->RSSetScissorRects(1, vd.zoom ? &all : &op.maskRect[1]);
        }
        if (vd.zoom)
            vrs_draw(c, nullptr);                             /* nor the eye's shading-rate map */
        if (op.contact)                                       /* TEST 1312 */
            c->PSSetShader(static_cast<ID3D11PixelShader*>(contact_for_view(g_contact.orig, view)), nullptr, 0);
    }

    apply_swaps(c, op, true, view);

    g_cDup.fetch_add(1, std::memory_order_relaxed);
    return true;
}

void stereo_end(ID3D11DeviceContext* c, StereoOp& op)
{
    if (op.duplicate && op.deferred)
        mask_restore(c, op);          /* TEST 1252: eye 1 is the batch's; only eye 0's mask */
    else if (op.duplicate && op.eye1First)
    {
        /* TEST 1330: already back on the engine's bindings - stereo_bind did it.
           TEST 1341: unless the view loop stopped before the engine's view (still
           held): then here. */
        if (op.held)
        {
            c->OMSetRenderTargets(kStereoOutSlots, op.rtv, op.dsv);
            apply_swaps(c, op, false);
            t_inDup = false;
        }
        t_view = 1;
        if (op.t0) g_tDup.fetch_add(static_cast<uint64_t>(qpc_now() - op.t0), std::memory_order_relaxed);
    }
    else if (op.duplicate && op.pp && op.held && !op.compute && !op.masked && !op.tiny &&
             op.shaft == 0 && !op.contact && op.nSwap <= kFlipSwapMax && pp_enabled())
    {
        /* TEST 1330 ping-pong: leave the last view bound (TEST 1341: view N with
           quad views). The next duplicated draw starts from it; anything else
           puts the engine's bindings back. */
        flip_capture(op);
        shadow_hold_end(false);
        op.held = false;
        t_inDup = false;
        t_view = 1;
        if (op.t0) g_tDup.fetch_add(static_cast<uint64_t>(qpc_now() - op.t0), std::memory_order_relaxed);
    }
    else if (op.duplicate)
    {
        if (op.compute)
        {
            UINT keep[kStereoOutSlots];
            for (auto& k : keep)
                k = static_cast<UINT>(-1);
            c->CSSetUnorderedAccessViews(0, kStereoOutSlots, op.uav, keep);
        }
        else
        {
            c->OMSetRenderTargets(kStereoOutSlots, op.rtv, op.dsv);
            mask_restore(c, op);
        }

        apply_swaps(c, op, false);
        t_inDup = false;
        t_view = 1;
        if (op.t0) g_tDup.fetch_add(static_cast<uint64_t>(qpc_now() - op.t0), std::memory_order_relaxed);
    }
    if (op.held)
    {
        /* TEST 1330: a dispatch's restore rebinds only the declared UAV slots,
           so the compute outputs are read back next time. */
        shadow_hold_end(op.compute);
        op.held = false;
    }

    if (op.sao != nullptr)
    {
        c->CSSetShader(op.sao, nullptr, 0);   /* TEST 1290: the engine's own back */
        op.sao->Release();
        op.sao = nullptr;
    }
    if (op.contact)
    {
        c->PSSetShader(g_contact.orig, nullptr, 0);   /* TEST 1312: the engine's own back */
        op.contact = false;
    }
    release_all(op);
    op.duplicate = false;
    op.deferred = false;
}

/* INDIRECT OPERATIONS ARE RE-ISSUED TOO (TEST 340). The campaign map's ground
   is the engine's adaptive terrain: compute passes cull it into a patch list
   and write the draw arguments, and DrawIndexedInstancedIndirect draws it with
   g_view_proj. Only the direct draws were re-issued, so eye 1 had no ground at
   all - forests, towns and the sea plane over nothing. The arguments come from
   the buffer the eye's own pass wrote, when that buffer is per-eye. */
ID3D11Buffer* stereo_eye1_args(ID3D11Buffer* b)
{
    g_cIndirect.fetch_add(1, std::memory_order_relaxed);
    const int tv = (t_view >= 1 && t_view <= 3) ? t_view : 0;   /* TEST 1381 */
    if (b == nullptr || (div_of(b) & 1ull) == 0)
    {
        ++g_tdArgOrig[tv];
        return b;
    }
    ID3D11Resource* t = twin_lookup(b);      /* AddRef'd */
    if (t == nullptr)
    {
        ++g_tdArgOrig[tv];
        return b;
    }
    ++g_tdArgTwin[tv];
    t->Release();       /* the original holds its twin for as long as it lives */
    return static_cast<ID3D11Buffer*>(t);
}

// --- the operations that write without drawing ------------------------------
//
// All of these are called BEFORE the original operation runs.

namespace {

/* A clear of the subresources a view covers: repeated on the twin, and - when it
   leaves nothing of the old contents behind - both copies of those subresources
   hold exactly the same thing again. Per subresource, which is what lets the
   shadow atlas's one-slice-at-a-time clears release it every frame. */
template <typename ClearFn>
void clear_common(ID3D11View* v, int kind, bool whole, ClearFn fn)
{
    ViewInfo vi;
    if (!view_info(v, kind, vi))
        return;

    SurfState s;
    if (!state_get(vi.res, s))
        return;                   /* no twin contents to keep in step */

    const uint64_t tracked = (s.div | s.sync | s.stale) & vi.mask;
    if (tracked == 0)
        return;
    if (!whole && ((s.div | s.sync) & vi.mask) == 0)
        return;                   /* stale: re-synced in full before it is next needed */

    if (!fn())
        return;

    if (whole)
    {
        s.sync |= vi.mask;
        s.div &= ~vi.mask;
        s.stale &= ~vi.mask;
        state_put(vi.res, s);
    }
}

} // namespace

void stereo_clear_rtv(ID3D11DeviceContext* c, ID3D11RenderTargetView* v, const FLOAT col[4])
{
    if (!ignored()) group_flush(GW_CLEAR);   /* TEST 1250; ours (the verify copies) never flush */
    if (!g_active.load(std::memory_order_relaxed) || ignored() || v == nullptr || c == nullptr)
        return;
    clear_common(v, 0, true, [&]() -> bool { return each_view([&]() -> bool {
        ID3D11RenderTargetView* twin = twin_rtv(v);
        if (twin == nullptr)
            return false;
        t_inDup = true;
        c->ClearRenderTargetView(twin, col);
        probe_clear(c, twin, false, col, 0, 0.0f, 0);
        t_inDup = false;
        twin->Release();
        return true;
    }); });
}

void stereo_clear_dsv(ID3D11DeviceContext* c, ID3D11DepthStencilView* v, UINT flags,
                      FLOAT depth, UINT8 stencil)
{
    if (!ignored()) group_flush(GW_CLEAR);   /* TEST 1250; ours (the verify copies) never flush */
    if (!g_active.load(std::memory_order_relaxed) || ignored() || v == nullptr || c == nullptr)
        return;

    /* Whole only when nothing of the old contents survives: depth AND stencil,
       or depth on a format that has no stencil. */
    D3D11_DEPTH_STENCIL_VIEW_DESC vd = {};
    v->GetDesc(&vd);
    const bool hasStencil = vd.Format == DXGI_FORMAT_D24_UNORM_S8_UINT ||
                            vd.Format == DXGI_FORMAT_D32_FLOAT_S8X24_UINT;
    const bool whole = (flags & D3D11_CLEAR_DEPTH) != 0 &&
                       (!hasStencil || (flags & D3D11_CLEAR_STENCIL) != 0);

    clear_common(v, 1, whole, [&]() -> bool { return each_view([&]() -> bool {
        ID3D11DepthStencilView* twin = twin_dsv(v);
        if (twin == nullptr)
            return false;
        t_inDup = true;
        c->ClearDepthStencilView(twin, flags, depth, stencil);
        probe_clear(c, twin, true, nullptr, flags, depth, stencil);
        t_inDup = false;
        twin->Release();
        return true;
    }); });
}

void stereo_clear_uav_f(ID3D11DeviceContext* c, ID3D11UnorderedAccessView* v, const FLOAT v4[4])
{
    if (!ignored()) group_flush(GW_CLEAR);   /* TEST 1250; ours (the verify copies) never flush */
    if (!g_active.load(std::memory_order_relaxed) || ignored() || v == nullptr || c == nullptr)
        return;
    clear_common(v, 2, true, [&]() -> bool { return each_view([&]() -> bool {
        ID3D11UnorderedAccessView* twin = twin_uav(v);
        if (twin == nullptr)
            return false;
        t_inDup = true;
        c->ClearUnorderedAccessViewFloat(twin, v4);
        t_inDup = false;
        twin->Release();
        return true;
    }); });
}

void stereo_clear_uav_u(ID3D11DeviceContext* c, ID3D11UnorderedAccessView* v, const UINT v4[4])
{
    if (!ignored()) group_flush(GW_CLEAR);   /* TEST 1250; ours (the verify copies) never flush */
    if (!g_active.load(std::memory_order_relaxed) || ignored() || v == nullptr || c == nullptr)
        return;
    clear_common(v, 2, true, [&]() -> bool { return each_view([&]() -> bool {
        ID3D11UnorderedAccessView* twin = twin_uav(v);
        if (twin == nullptr)
            return false;
        t_inDup = true;
        c->ClearUnorderedAccessViewUint(twin, v4);
        t_inDup = false;
        twin->Release();
        return true;
    }); });
}

/* ClearView takes render-target and unordered-access views (never depth). The
   frame map has seen it once a frame, on the DLSS output. */
void stereo_clear_view(ID3D11DeviceContext1* c, ID3D11View* v, const FLOAT col[4],
                       const D3D11_RECT* rects, UINT n)
{
    if (!ignored()) group_flush(GW_CLEAR);   /* TEST 1250; ours (the verify copies) never flush */
    if (!g_active.load(std::memory_order_relaxed) || ignored() || v == nullptr || c == nullptr)
        return;

    int kind = -1;
    ID3D11RenderTargetView* asRtv = nullptr;
    ID3D11UnorderedAccessView* asUav = nullptr;
    if (SUCCEEDED(v->QueryInterface(__uuidof(ID3D11RenderTargetView),
                                    reinterpret_cast<void**>(&asRtv))) && asRtv != nullptr)
    {
        kind = 0;
        asRtv->Release();
    }
    else if (SUCCEEDED(v->QueryInterface(__uuidof(ID3D11UnorderedAccessView),
                                         reinterpret_cast<void**>(&asUav))) && asUav != nullptr)
    {
        kind = 2;
        asUav->Release();
    }
    if (kind < 0)
        return;

    const bool whole = rects == nullptr || n == 0;
    clear_common(v, kind, whole, [&]() -> bool { return each_view([&]() -> bool {
        ID3D11View* twin = twin_view_generic(v, kind);
        if (twin == nullptr)
            return false;
        t_inDup = true;
        c->ClearView(twin, col, rects, n);
        t_inDup = false;
        twin->Release();
        return true;
    }); });
}

void stereo_copy_resource(ID3D11DeviceContext* c, ID3D11Resource* dst, ID3D11Resource* src)
{
    if (!ignored()) group_flush(GW_COPY);   /* TEST 1250; ours (the verify copies) never flush */
    if (!g_active.load(std::memory_order_relaxed) || ignored() || dst == nullptr ||
        src == nullptr || c == nullptr)
        return;

    if (mesh_prev_copy(c, dst, 0, 0, src, nullptr))
        return;

    SurfState ss;
    if (state_get(src, ss) && ss.div != 0)
    {
        /* A per-eye image copied somewhere makes that somewhere per-eye too, in
           the same subresources; the rest carries the shared contents. Every
           view's twin (TEST 1262); the state only when all of them took it. */
        ResInfo ri;
        const bool known = res_info(src, ri);
        const bool copied = each_view([&]() -> bool {
            bool readback = false;
            ID3D11Resource* dstTwin = twin_create(dst, readback);
            if (dstTwin == nullptr)
            {
                if (readback && t_view == 1)
                    g_cReadback.fetch_add(1, std::memory_order_relaxed);
                return false;
            }
            ID3D11Resource* srcTwin = twin_lookup(src);
            const bool ok = srcTwin != nullptr && known;
            if (ok)
            {
                const uint64_t all = all_bits(ri);
                if (ri.collapsed || (ss.div & all) == all)
                    copy_raw(c, dstTwin, srcTwin);
                else
                {
                    copy_raw(c, dstTwin, src);
                    uint64_t m = ss.div;
                    while (m != 0)
                    {
                        const UINT i = static_cast<UINT>(bit_index(m));
                        m &= m - 1;
                        copy_sub_raw(c, dstTwin, i, 0, 0, 0, srcTwin, i, nullptr);
                    }
                }
            }
            if (srcTwin) srcTwin->Release();
            dstTwin->Release();
            return ok;
        });
        if (copied)
        {
            const uint64_t all = all_bits(ri);
            SurfState ds;
            memset(&ds, 0, sizeof(ds));
            ds.div = ss.div & all;
            ds.sync = all & ~ss.div;
            state_put(dst, ds);
        }
        return;
    }

    /* Shared contents replace whatever the twin held. */
    SurfState ds;
    if (state_get(dst, ds) && (ds.div | ds.sync) != 0)
    {
        ds.stale |= ds.div | ds.sync;
        ds.div = 0;
        ds.sync = 0;
        state_put(dst, ds);
    }
}

void stereo_copy_region(ID3D11DeviceContext* c, ID3D11Resource* dst, UINT dstSub, UINT x,
                        UINT y, UINT z, ID3D11Resource* src, UINT srcSub, const D3D11_BOX* box)
{
    if (!ignored()) group_flush(GW_COPY);   /* TEST 1250; ours (the verify copies) never flush */
    if (!g_active.load(std::memory_order_relaxed) || ignored() || dst == nullptr ||
        src == nullptr || c == nullptr)
        return;

    if (srcSub == 0 && y == 0 && z == 0 && mesh_prev_copy(c, dst, dstSub, x, src, box))
        return;

    SurfState ss;
    SurfState ds;
    const bool srcTracked = state_get(src, ss);
    const bool dstTracked = state_get(dst, ds);
    if (!srcTracked && !dstTracked)
        return;

    ResInfo sri, dri;
    if (!res_info(src, sri) || !res_info(dst, dri))
        return;
    const uint64_t sbit = sub_bit(sri, srcSub);
    const uint64_t dbit = sub_bit(dri, dstSub);

    if ((ss.div & sbit) != 0)
    {
        /* The region becomes per-eye; the rest of that destination subresource
           keeps what it has, so the twin must hold that too before the region
           lands in it. Every view's twin (TEST 1262). */
        const bool copied = each_view([&]() -> bool {
            bool readback = false;
            ID3D11Resource* dstTwin = twin_create(dst, readback);
            if (dstTwin == nullptr)
            {
                if (readback && t_view == 1)
                    g_cReadback.fetch_add(1, std::memory_order_relaxed);
                return false;
            }
            ID3D11Resource* srcTwin = twin_lookup(src);
            const bool ok = srcTwin != nullptr && dbit != 0;
            if (ok)
            {
                if (((ds.div | ds.sync) & dbit) == 0)
                {
                    if (dri.collapsed)
                        copy_raw(c, dstTwin, dst);
                    else
                        copy_sub_raw(c, dstTwin, dstSub, 0, 0, 0, dst, dstSub, nullptr);
                }
                copy_sub_raw(c, dstTwin, dstSub, x, y, z, srcTwin, srcSub, box);
            }
            if (srcTwin) srcTwin->Release();
            dstTwin->Release();
            return ok;
        });
        if (copied)
        {
            ds.div |= dbit;
            ds.sync &= ~dbit;
            ds.stale &= ~dbit;
            state_put(dst, ds);
        }
        return;
    }

    if (((ds.div | ds.sync) & dbit) != 0)
    {
        /* Shared contents into one region: the twin gets the same region, and
           keeps its own everywhere else. */
        each_view([&]() -> bool {
            ID3D11Resource* dstTwin = twin_lookup(dst);
            if (dstTwin == nullptr)
                return false;
            copy_sub_raw(c, dstTwin, dstSub, x, y, z, src, srcSub, box);
            dstTwin->Release();
            return true;
        });
    }
}

void stereo_generate_mips(ID3D11DeviceContext* c, ID3D11ShaderResourceView* v)
{
    if (!ignored()) group_flush(GW_MIPS);   /* TEST 1250; ours (the verify copies) never flush */
    if (!g_active.load(std::memory_order_relaxed) || ignored() || v == nullptr || c == nullptr)
        return;

    ViewInfo vi;
    if (!view_info(v, 3, vi))
        return;
    SurfState s;
    if (!state_get(vi.res, s))
        return;
    ResInfo ri;
    if (!res_info(vi.res, ri))
        return;

    if (ri.collapsed)
    {
        /* One bit for the lot: a twin in step regenerates its own mips too. */
        if ((s.div | s.sync) != 0)
        {
            each_view([&]() -> bool {
                ID3D11ShaderResourceView* twin = twin_srv(v);
                if (twin == nullptr)
                    return false;
                t_inDup = true;
                c->GenerateMips(twin);
                t_inDup = false;
                twin->Release();
                return true;
            });
        }
        return;
    }

    /* Every mip below a slice's most detailed one inherits that level's state -
       DIVERGED and SYNC because the twin regenerates its own, anything else out
       of date. */
    uint64_t lowerAll = 0, newDiv = 0, newSync = 0;
    bool twinNeeded = false;
    uint64_t rest = vi.mask;
    while (rest != 0)
    {
        const int idx = bit_index(rest);
        const uint32_t mip0 = static_cast<uint32_t>(idx) % ri.mips;
        const uint32_t slice = static_cast<uint32_t>(idx) / ri.mips;
        uint64_t sliceBits = 0;
        for (uint32_t k = 0; k < ri.mips; ++k)
            sliceBits |= 1ull << (k + slice * ri.mips);
        const uint64_t inView = vi.mask & sliceBits;
        rest &= ~sliceBits;

        const uint64_t base = 1ull << idx;          /* lowest bit in the slice = most detailed mip */
        const uint64_t lower = inView & ~base;
        (void)mip0;
        lowerAll |= lower;
        if ((s.div & base) != 0)
        {
            newDiv |= lower;
            twinNeeded = true;
        }
        else if ((s.sync & base) != 0)
        {
            newSync |= lower;
            twinNeeded = true;
        }
    }

    if (twinNeeded)
    {
        const bool all = each_view([&]() -> bool {
            ID3D11ShaderResourceView* twin = twin_srv(v);
            if (twin == nullptr)
                return false;
            t_inDup = true;
            c->GenerateMips(twin);
            t_inDup = false;
            twin->Release();
            return true;
        });
        if (!all)
        {
            newDiv = 0;
            newSync = 0;
        }
    }

    const uint64_t trackedLower = (s.div | s.sync | s.stale) & lowerAll;
    s.div = (s.div & ~lowerAll) | newDiv;
    s.sync = (s.sync & ~lowerAll) | newSync;
    s.stale = (s.stale & ~lowerAll) | (trackedLower & ~(newDiv | newSync));
    state_put(vi.res, s);
}

ID3D11Texture2D* stereo_twin_texture(ID3D11Texture2D* original)
{
    group_flush(GW_TWIN);   /* TEST 1250 */
    if (original == nullptr || !g_active.load(std::memory_order_relaxed))
        return nullptr;

    ID3D11Resource* r = static_cast<ID3D11Resource*>(original);
    if (div_of(r) == 0)
        return nullptr;

    ID3D11Resource* twin = twin_lookup(r);
    if (twin == nullptr)
        return nullptr;

    ID3D11Texture2D* tex = nullptr;
    if (FAILED(twin->QueryInterface(__uuidof(ID3D11Texture2D),
                                    reinterpret_cast<void**>(&tex))))
        tex = nullptr;
    twin->Release();
    return tex;     /* AddRef'd */
}

ID3D11Texture2D* stereo_view_texture(int view, ID3D11Texture2D* original)
{
    if (view < 1 || view > g_viewCount)
        return nullptr;
    StereoViewScope vs(view);
    return stereo_twin_texture(original);
}

ID3D11Resource* stereo_twin_for_read(ID3D11Resource* original)
{
    group_flush(GW_TWIN);   /* TEST 1250 */
    if (original == nullptr || !g_active.load(std::memory_order_relaxed))
        return nullptr;
    if (div_of(original) == 0)
        return nullptr;
    return twin_lookup(original);
}

ID3D11Resource* stereo_twin_for_write(ID3D11DeviceContext* c, ID3D11Resource* original)
{
    group_flush(GW_TWIN);   /* TEST 1250 */
    (void)c;
    if (original == nullptr || !g_active.load(std::memory_order_relaxed))
        return nullptr;
    bool readback = false;
    return twin_create(original, readback);
}

void stereo_mark_output(ID3D11Resource* original, bool produced)
{
    group_flush(GW_TWIN);   /* TEST 1250 */
    if (original == nullptr || !g_active.load(std::memory_order_relaxed))
        return;

    SurfState s;
    const bool tracked = state_get(original, s);
    if (produced)
    {
        ResInfo ri;
        if (!res_info(original, ri))
            return;
        /* TEST 1262: only view 1 is evaluated (DLSS) so far - the other views
           take its result, which is exactly theirs while they share its camera. */
        if (g_viewCount > 1 && t_view == 1)
        {
            ID3D11Resource* one = twin_lookup(original);
            if (one != nullptr)
            {
                for (int v = 2; v <= g_viewCount; ++v)
                {
                    if (g_vdef[v].zoom)
                        continue;             /* TEST 1263: a focus view evaluates its own */
                    ViewScope vs(v);
                    bool readback = false;
                    ID3D11Resource* tw = twin_create(original, readback);
                    if (tw == nullptr)
                        continue;
                    copy_raw(engine_context(), tw, one);
                    tw->Release();
                }
                one->Release();
            }
        }
        memset(&s, 0, sizeof(s));
        s.div = all_bits(ri);
        state_put(original, s);
    }
    else if (tracked && (s.div | s.sync) != 0)
    {
        s.stale |= s.div | s.sync;
        s.div = 0;
        s.sync = 0;
        state_put(original, s);
    }
}

void stereo_note_rt_change() { g_rtGen.fetch_add(1, std::memory_order_relaxed); }   /* TEST 1270 */

void stereo_frame_boundary()
{
    stereo_flip_flush(engine_context());   /* TEST 1330: nothing of ours stays bound */
    fast_tallies_flush();                  /* TEST 1330: before the counters are read below */
    group_frame();      /* TEST 1250: the frame's last flush, before g_frame moves */
    ++g_frame;
    rt_cache_drop();    /* TEST 1270: nothing cached outlives a frame */
    terrain_drop();     /* TEST 1352 */
    quad_probe_frame(); /* TEST 1360 */
    cull_probe_frame(g_frame);   /* TEST 1380 */
    vi_cache_drop();    /* TEST 1274a */
    fast_frame_boundary();                          /* TEST 1330 */
    shadow_frame_boundary(engine_context(), g_frame);
    fast_frame_report();
    g_rtGen.fetch_add(1, std::memory_order_relaxed);

    /* TEST 1262: the view count moves only here, between frames, with no batch open. */
    const int want = g_viewPending.load(std::memory_order_relaxed);
    if (want != g_viewCount)
    {
        g_viewCount = want;
        BVR_INFO("Stereo views (TEST 1262): %d extra view(s)%s.", g_viewCount,
                 g_viewCount > 1 ? " - view 1 is the other eye, the rest copies of it for now "
                                   "(stereo_views_check compares views 1 and 2)" : "");
    }

    /* TEST 1266: a new box size from the panel, also only between frames.
       TEST 1280: and where it sits (gaze, inward, down). The frame just finished
       becomes the previous one first. */
    memcpy(g_vdefPrev, g_vdef, sizeof(g_vdefPrev));
    if (g_viewCount >= 3 && g_vdef[2].zoom)
    {
        const float boxWant = g_quadBoxWant.load(std::memory_order_relaxed);
        const float box = boxWant > 0.0f ? boxWant : g_quadBoxApplied;
        const bool moved = place_boxes(box);
        if (box != g_quadBoxApplied || moved)
        {
            if (box != g_quadBoxApplied)
                BVR_INFO("Quad views (TEST 1266): box now %.2f of each axis (zoom %.2f, guard %.2f).", box, g_vdef[2].kx, stereo_quad_guard());
            set_focus_defs(box);
        }
    }

    /* Which frames pay for the per-op timers - see kTimeEvery. */
    static const bool opsTiming = perf_legacy() || config_bool("stereo_perf", true);
    const bool timing = opsTiming && g_active.load(std::memory_order_relaxed) &&
                        (g_frame % kTimeEvery) == 0;
    g_timeOps.store(timing, std::memory_order_relaxed);
    if (timing)
        g_timedFrames.fetch_add(1, std::memory_order_relaxed);

    static uint64_t frames = 0;
    ++frames;

    static bool wasActive = false;
    const bool active = g_active.load(std::memory_order_relaxed);
    if (!active)
    {
        wasActive = false;
        return;
    }

    static uint64_t lastMs = 0;
    static uint64_t lastCensusMs = 0;
    static uint64_t captureAtMs = 0;
    static bool     captureDone = false;   /* survives deactivation on purpose */
    const uint64_t now = GetTickCount64();

    /* Switched on: the first report covers this session, not everything since the
       process started. */
    if (!wasActive)
    {
        wasActive = true;
        frames = 0;
        lastMs = now;
        lastCensusMs = now;
        g_censusRows = 0;
        g_censusOverflow = 0;
        g_syncRowCount = 0;
        g_mainValid = false;
        g_prevMainValid = false;
        g_offsetCosSum = 0.0;
        g_offsetCosMin = 1.0;
        g_offsetCosN = 0;
        g_ipdMidFrames = 0;
        g_ipdMidMaxUm = 0.0;
        g_ipdRawMin = g_ipdRawMax = 0.0f;
        g_ipdRetunes = 0;
        for (auto* a : { &g_cOps, &g_cTainted, &g_cDup, &g_cCbUpload, &g_cCbCamera, &g_cCbLight,
                         &g_cRefused, &g_cSync, &g_cUnknownDecl, &g_cSwapOverflow, &g_cCpuMirror,
                         &g_tExamine, &g_tDup, &g_cReadback, &g_cCbMain1760, &g_cCbMain128,
                         &g_cCbMain224, &g_cCbFar, &g_cOffsetFallback, &g_cLightShared,
                         &g_cReadSync, &g_cVtShared, &g_syncBytes, &g_timedFrames,
                         &g_cMeshApplied, &g_cMeshElems, &g_cMeshNoView, &g_cMeshRefused,
                         &g_cIndirect, &g_cCbMainRel })
            a->store(0, std::memory_order_relaxed);
        captureAtMs = 0;
        const float after = config_float("stereo_capture_after", perf_legacy() ? 15.0f : 0.0f);
        BVR_INFO("Performance paths: legacy=%d, cached shader ranges=%d, lazy sharpen input=%d, "
                 "detailed diagnostics=%d, stereo auto-capture=%.1f s. Restart after config edits.",
                 perf_legacy(), perf_shader_runs(), perf_lazy_sharpen(), perf_diagnostics(), after);
        if (after > 0.0f && !captureDone)
            captureAtMs = now + static_cast<uint64_t>(after * 1000.0f);
        return;
    }

    /* ONE frame map per PROCESS, not per activation.
     *
     * The point of it is to give the next replay native stereo's own frame to
     * work on rather than whichever mode ran 20 s into the mission (TEST 181's
     * capture caught AFR). One capture does that.
     *
     * Per activation was costing far more than one. g_active drops on every
     * scene teardown, so re-entering a mission re-armed this: the 2026-09-17
     * run fired at 20:08:11, 20:08:42 and 20:14:28 in six minutes, and a
     * capture is a stall of a few frames each time.
     *
     * Nothing is lost - a second capture on demand is what the trigger file
     * Logs\BannerlordVR.FrameMap.trigger is for. stereo_capture_after = 0
     * skips the automatic one entirely. */
    if (captureAtMs != 0 && now >= captureAtMs)
    {
        captureAtMs = 0;
        captureDone = true;
        frame_map_request_capture("native stereo has been running for a while");
    }

    if (perf_diagnostics() && now - lastCensusMs >= 10000)
    {
        lastCensusMs = now;
        census_report();
    }

    if (now - lastMs < 5000)
        return;
    lastMs = now;

    const uint64_t nFrames = frames ? frames : 1;
    frames = 0;

    const uint64_t ops = g_cOps.exchange(0, std::memory_order_relaxed);
    const uint64_t tainted = g_cTainted.exchange(0, std::memory_order_relaxed);
    const uint64_t dup = g_cDup.exchange(0, std::memory_order_relaxed);
    const uint64_t cbUp = g_cCbUpload.exchange(0, std::memory_order_relaxed);
    const uint64_t cbCam = g_cCbCamera.exchange(0, std::memory_order_relaxed);
    const uint64_t cbLight = g_cCbLight.exchange(0, std::memory_order_relaxed);
    const uint64_t refused = g_cRefused.exchange(0, std::memory_order_relaxed);
    const uint64_t syncs = g_cSync.exchange(0, std::memory_order_relaxed);
    const uint64_t unknown = g_cUnknownDecl.exchange(0, std::memory_order_relaxed);
    const uint64_t overflow = g_cSwapOverflow.exchange(0, std::memory_order_relaxed);
    const uint64_t mirror = g_cCpuMirror.exchange(0, std::memory_order_relaxed);
    const uint64_t readbacks = g_cReadback.exchange(0, std::memory_order_relaxed);
    const uint64_t tEx = g_tExamine.exchange(0, std::memory_order_relaxed);
    const uint64_t tDup = g_tDup.exchange(0, std::memory_order_relaxed);
    /* tEx and tDup only accumulate on timed frames, so they divide by those. */
    const uint64_t tFrames = g_timedFrames.exchange(0, std::memory_order_relaxed);
    const double tDiv = static_cast<double>(tFrames ? tFrames : 1);
    const uint64_t twinBytes = g_twinBytes.load(std::memory_order_relaxed);
    const uint64_t main1760 = g_cCbMain1760.exchange(0, std::memory_order_relaxed);
    const uint64_t main128 = g_cCbMain128.exchange(0, std::memory_order_relaxed);
    const uint64_t main224 = g_cCbMain224.exchange(0, std::memory_order_relaxed);
    const uint64_t farCams = g_cCbFar.exchange(0, std::memory_order_relaxed);
    const uint64_t mainRel = g_cCbMainRel.exchange(0, std::memory_order_relaxed);
    const uint64_t offsetFallback = g_cOffsetFallback.exchange(0, std::memory_order_relaxed);
    const uint64_t lightShared = g_cLightShared.exchange(0, std::memory_order_relaxed);
    const uint64_t readSyncs = g_cReadSync.exchange(0, std::memory_order_relaxed);
    const uint64_t vtShared = g_cVtShared.exchange(0, std::memory_order_relaxed);
    const uint64_t syncBytes = g_syncBytes.exchange(0, std::memory_order_relaxed);
    const double cosMean = g_offsetCosN ? g_offsetCosSum / static_cast<double>(g_offsetCosN) : 0.0;
    const double cosMin = g_offsetCosN ? g_offsetCosMin : 0.0;
    g_offsetCosSum = 0.0;
    g_offsetCosMin = 1.0;
    g_offsetCosN = 0;

    /* TEST 182: how the main view was recognised. main 1760 should be about one
       or two a frame; a light count near zero while shadows are on, or far
       cameras where there should be none, says the gate is wrong. */
    BVR_INFO("Stereo main view: per-frame buffer %llu (%.1f a frame), per-pass %llu, compute "
             "%llu; %llu light view(s) at the player; %llu camera(s) beyond %.1f m of the head "
             "left alone; %llu of the per-frame buffers camera-relative (TEST 340b); eye "
             "offset along the frame's "
             "right axis, |cos| to the published "
             "eyes mean %.4f / min %.4f (%llu from the published delta instead); %llu "
             "light-space op(s) kept shared; %llu per-eye virtual-texture read(s) given the "
             "original (stereo_vt_shared); %llu read view(s) brought into step; %.1f MB a "
             "frame copied into twins.",
             static_cast<unsigned long long>(main1760),
             static_cast<double>(main1760) / static_cast<double>(nFrames),
             static_cast<unsigned long long>(main128),
             static_cast<unsigned long long>(main224),
             static_cast<unsigned long long>(cbLight),
             static_cast<unsigned long long>(farCams), near_head_m(),
             static_cast<unsigned long long>(mainRel),
             cosMean, cosMin,
             static_cast<unsigned long long>(offsetFallback),
             static_cast<unsigned long long>(lightShared),
             static_cast<unsigned long long>(vtShared),
             static_cast<unsigned long long>(readSyncs),
             static_cast<double>(syncBytes) / (1024.0 * 1024.0) / static_cast<double>(nFrames));

    /* TEST 194: a count of frames near zero means nothing was moving eye 1 between
       passes; hundreds, with stereo_hold_ipd = 0, is the black hair flicker. */
    BVR_INFO("Stereo eye offset: IPD %s %.3f mm (published %.3f - %.3f mm, %llu retune(s)); "
             "in %llu of %llu frame(s) the published IPD changed between two camera uploads "
             "of the same frame, by up to %.0f um - unheld, each of those drew eye 1's "
             "depth-EQUAL passes (hair) with another offset than its depth, leaving black "
             "pixels.",
             hold_ipd_enabled() ? "held at" : "NOT held (stereo_hold_ipd = 0), last held value",
             g_ipdHeld * 1000.0, g_ipdRawMin * 1000.0, g_ipdRawMax * 1000.0,
             static_cast<unsigned long long>(g_ipdRetunes),
             static_cast<unsigned long long>(g_ipdMidFrames),
             static_cast<unsigned long long>(nFrames), g_ipdMidMaxUm);
    g_ipdMidFrames = 0;
    g_ipdMidMaxUm = 0.0;
    g_ipdRawMin = g_ipdRawMax = 0.0f;
    g_ipdRetunes = 0;

    BVR_INFO("Stereo: %llu op(s) examined, %llu view-dependent (%.0f%%), %llu re-issued "
             "for the second eye (%llu of them indirect, TEST 340), %llu refused; %llu of "
             "%llu camera upload(s) were the "
             "main view, %llu a light view carrying our position (left shared); %llu "
             "twin re-sync(s); %llu twin surface(s) ever made, ~%llu MB at their real "
             "formats; %llu twin creation(s) failed; %llu readback(s) of a per-eye "
             "surface left with eye 0's value.",
             static_cast<unsigned long long>(ops),
             static_cast<unsigned long long>(tainted),
             ops ? 100.0 * static_cast<double>(tainted) / static_cast<double>(ops) : 0.0,
             static_cast<unsigned long long>(dup),
             static_cast<unsigned long long>(g_cIndirect.exchange(0, std::memory_order_relaxed)),
             static_cast<unsigned long long>(refused),
             static_cast<unsigned long long>(cbCam),
             static_cast<unsigned long long>(cbUp),
             static_cast<unsigned long long>(cbLight),
             static_cast<unsigned long long>(syncs),
             static_cast<unsigned long long>(g_cTwins.load(std::memory_order_relaxed)),
             static_cast<unsigned long long>(twinBytes >> 20),
             static_cast<unsigned long long>(g_cTwinFail.load(std::memory_order_relaxed)),
             static_cast<unsigned long long>(readbacks));

    BVR_INFO("Stereo cost: %.2f ms/frame deciding, %.2f ms/frame issuing the second eye "
             "(CPU, over %llu frames). Shader declarations: %llu parsed, %llu unreadable, "
             "cross-check %llu agree / %llu differ; %llu op(s) bound a shader with none "
             "(every bound slot counted); %llu swap overflow(s); %llu CPU write(s) "
             "mirrored; constant-buffer table full %llu time(s).",
             qpc_ms(tEx) / tDiv,
             qpc_ms(tDup) / tDiv,
             static_cast<unsigned long long>(nFrames),
             static_cast<unsigned long long>(g_declParsed.load(std::memory_order_relaxed)),
             static_cast<unsigned long long>(g_declFailed.load(std::memory_order_relaxed)),
             static_cast<unsigned long long>(g_declAgree.load(std::memory_order_relaxed)),
             static_cast<unsigned long long>(g_declDiffer.load(std::memory_order_relaxed)),
             static_cast<unsigned long long>(unknown),
             static_cast<unsigned long long>(overflow),
             static_cast<unsigned long long>(mirror),
             static_cast<unsigned long long>(g_cCbFull.load(std::memory_order_relaxed)));
    {
        double p[PH_COUNT];
        for (int i = 0; i < PH_COUNT; ++i)
            p[i] = qpc_ms(g_tPh[i].exchange(0, std::memory_order_relaxed)) / tDiv;
        BVR_INFO("Stereo deciding by phase (TEST 1269), ms a frame: shaders %.2f, constants %.2f, "
                 "textures %.2f, outputs %.2f, pass timer %.2f, not-per-eye exit %.2f, sync %.2f, "
                 "twins view 1 %.2f, twins views 2+ %.2f, tail %.2f, refused %.2f, batch flushes "
                 "inside %.2f | ops a frame: %.0f per-eye, %.0f not | render-target cache (TEST 1270) "
                 "%.0f%% hits, %llu disagreement(s)%s | twins from the view info (TEST 1271) %.0f%%.",
                 p[PH_SHADER], p[PH_CB], p[PH_SRV], p[PH_OUT], p[PH_PASS], p[PH_NOTVD], p[PH_SYNC],
                 p[PH_TWIN1], p[PH_TWINN], p[PH_TAIL], p[PH_REFUSE], p[PH_FLUSH],
                 static_cast<double>(g_cPhVd.exchange(0, std::memory_order_relaxed)) / tDiv,
                 static_cast<double>(g_cPhNotVd.exchange(0, std::memory_order_relaxed)) / tDiv,
                 [] {
                     const double h = static_cast<double>(g_cRtcHit.exchange(0, std::memory_order_relaxed));
                     const double m = static_cast<double>(g_cRtcMiss.exchange(0, std::memory_order_relaxed));
                     return h + m > 0 ? 100.0 * h / (h + m) : 0.0;
                 }(),
                 static_cast<unsigned long long>(g_cRtcBad.load(std::memory_order_relaxed)),
                 g_rtcOff ? " - OFF" : "",
                 [] {
                     const double f = static_cast<double>(g_cTwinFast.exchange(0, std::memory_order_relaxed));
                     const double s = static_cast<double>(g_cTwinSlow.exchange(0, std::memory_order_relaxed));
                     return f + s > 0 ? 100.0 * f / (f + s) : 0.0;
                 }());
    }

    /* TEST 425: healthy is the scene's draws scissored and a cut near 0.74
       (47.4 deg + 10 guard of a 64.7 deg half-frustum). */
    if (mask_enabled())
    {
        const uint64_t masked = g_cMasked.exchange(0, std::memory_order_relaxed);
        const uint64_t own = g_cMaskEngineScissor.exchange(0, std::memory_order_relaxed);
        const uint64_t shape = g_cMaskShape.exchange(0, std::memory_order_relaxed);
        const float cut = mask_cut();
        BVR_INFO("Stereo FOV mask (TEST 425): %.1f draws a frame scissored to the eye's own "
                 "field of view; %.1f left alone (the engine scissors them itself), %.1f not "
                 "shaped like the eye. Drawn: %s eye. Each eye keeps %.1f%% of its width "
                 "(cut at NDC %.3f; >= 1 means nothing is cut).",
                 static_cast<double>(masked) / static_cast<double>(nFrames),
                 static_cast<double>(own) / static_cast<double>(nFrames),
                 static_cast<double>(shape) / static_cast<double>(nFrames),
                 g_drawnSide.load() > 0 ? "the engine draws the LEFT" :
                 g_drawnSide.load() < 0 ? "the engine draws the RIGHT" : "not known which",
                 cut < 1.0f ? 50.0 * (1.0 + cut) : 100.0, cut);
    }

    /* TEST 427/428: healthy is most of the scene's draws (the TEST 425 line's
       count) shaded at a variable rate, and with an eye tracker nearly all of
       them around the gaze. 0 draws with a preset on = no eye-shaped re-issue,
       or the GPU said no (the "NVIDIA VRS" line at the first draw). */
    vrs_report(nFrames);

    /* TEST 188: healthy is one corrected copy a frame and nothing skipped or
       refused. */
    {
        const uint64_t applied = g_cMeshApplied.exchange(0, std::memory_order_relaxed);
        const uint64_t elems = g_cMeshElems.exchange(0, std::memory_order_relaxed);
        const uint64_t noView = g_cMeshNoView.exchange(0, std::memory_order_relaxed);
        const uint64_t meshRefused = g_cMeshRefused.exchange(0, std::memory_order_relaxed);
        BVR_INFO("Stereo motion vectors: %.2f per-mesh previous-transform copies a frame "
                 "corrected for eye 1 on the GPU (%.0f element(s) each); %llu skipped before "
                 "any main view, %llu refused.%s",
                 static_cast<double>(applied) / static_cast<double>(nFrames),
                 applied ? static_cast<double>(elems) / static_cast<double>(applied) : 0.0,
                 static_cast<unsigned long long>(noView),
                 static_cast<unsigned long long>(meshRefused),
                 mesh_prev_enabled() ? "" : " (stereo_prev_transform = 0: off)");

        /* TEST 185: with DLSS on, copies ~1 a frame and nearly all maps fresh;
           "waited" climbing means the GPU is more than three frames behind. */
        const uint64_t rbCopies = g_cRbCopies.exchange(0, std::memory_order_relaxed);
        const uint64_t rbFresh = g_cRbFresh.exchange(0, std::memory_order_relaxed);
        const uint64_t rbWaited = g_cRbWaited.exchange(0, std::memory_order_relaxed);
        if (rbCopies != 0 || rbFresh != 0 || rbWaited != 0)
            BVR_INFO("Stereo readback delay: %llu small staging copies redirected, %llu map(s) "
                     "served without waiting, %llu had to wait for the oldest copy.",
                     static_cast<unsigned long long>(rbCopies),
                     static_cast<unsigned long long>(rbFresh),
                     static_cast<unsigned long long>(rbWaited));
    }

    /* TEST 420: tDiv, not nFrames - the timing only accumulates on sampled
       frames, so dividing by every frame under-read "deciding" ~23x. */
    group_report(nFrames);

    stereo_perf_report(qpc_ms(tEx) / tDiv, qpc_ms(tDup) / tDiv, nFrames, twinBytes);
}

/* TEST 793. */
/* TEST 1261: called once per "Stereo perf" window - names the window just
   measured and moves the view probe to its next phase. */
/* TEST 1360: THE 3-VIEW GO/NO-GO. quad_probe_skip = 1 alternates Stereo perf
   windows between quad as it is (4 renders) and quad without view 1 - the other
   eye's outer: its draws, dispatches, grouped replays and DLSS. That is what a
   3-view quad (one shared outer, warped per eye) would drop, less the warp. The
   other eye's outer shows a frozen image in the skip windows: a measurement only. */
bool quad_probe_skip_view1() { return g_qpSkip; }

void quad_probe_frame()
{
    static const bool on = config_bool("quad_probe_skip", false);
    /* TEST 1370: the warp needs this frame's camera numbers and view 0's depth
       from the frame before; until both exist view 1 is still rendered. */
    const bool fresh = g_warpDepth != nullptr && g_warpDepthFrame + 2 >= g_frame &&
                       g_warpCamFrame + 2 >= g_frame && g_warpP00 > 0.0f && g_warpTx != 0.0f;
    const bool was = g_warpSkip;
    g_warpRendered = was;   /* the frame just finished: afr_capture runs after this, in xr_tick */
    if (g_vdef[3].zoom)     /* the panel toggle, live: the other eye's box's parent follows it */
        g_vdef[3].parent = quad_warp_cfg() ? 0 : 1;
    g_warpSkip = quad_warp_cfg() && quad_live() && fresh && !g_warpBroken;
    if (g_warpSkip != was)
        BVR_INFO("Quad views (TEST 1370): %s.", g_warpSkip
                 ? "three renders - the other eye's outer is warped from the engine eye's"
                 : "four renders - the other eye's outer is rendered (no warp input yet, or off)");
    g_qpSkip = g_warpSkip || (on && quad_live() && g_qpPhase.load(std::memory_order_relaxed) == 1);
}

void quad_warp_note_depth(ID3D11Resource* depth, uint32_t w, uint32_t h)
{
    if (depth == nullptr || !quad_warp_cfg())
        return;
    if (depth != g_warpDepth)
    {
        depth->AddRef();
        if (g_warpDepth) g_warpDepth->Release();
        g_warpDepth = depth;
    }
    g_warpW = w;
    g_warpH = h;
    g_warpDepthFrame = g_frame;
}

void quad_warp_broken(const char* why)
{
    if (!g_warpBroken)
        BVR_ERR("Quad views (TEST 1370): the warp cannot run (%s) - the other eye's outer is "
                "rendered again (four renders) for the rest of the session.", why);
    g_warpBroken = true;
}

bool quad_warp_frame(QuadWarp* out)
{
    if (!g_warpRendered || g_warpDepth == nullptr || out == nullptr)
        return false;
    out->depth = g_warpDepth;
    out->w = g_warpW;
    out->h = g_warpH;
    out->linY = g_warpLinY;
    out->linZ = g_warpLinZ;
    /* uv' = uv - 0.5 P00 tx / z  ->  in depth texels: k / z, toward -sign(tx) */
    out->kPx = 0.5f * g_warpP00 * fabsf(g_warpTx) * static_cast<float>(g_warpW);
    static const float flip = config_bool("quad_warp_flip", false) ? -1.0f : 1.0f;   /* if near things double */
    out->dir = (g_warpTx > 0.0f ? 1.0f : -1.0f) * flip;
    return true;
}

void stereo_view_probe_window()
{
    cull_probe_report();   /* TEST 1380 */
    if (const uint64_t pred = g_cCbPred.exchange(0, std::memory_order_relaxed))   /* TEST 1382 */
        BVR_INFO("Camera gate (TEST 1382): %llu per-frame buffer(s) this window were the main view only "
                 "by the camera's motion (beyond %.1f world units of the published eyes) - the box kept "
                 "its zoom through them.", static_cast<unsigned long long>(pred),
                 near_head_m() * (std::max)(1.0f, g_worldScale.load(std::memory_order_relaxed)));
    if (g_tdSeen != 0 || g_tdArgTwin[1] + g_tdArgOrig[1] != 0)   /* TEST 1381 */
    {
        BVR_INFO("Map terrain (TEST 1381): %llu terrain pass(es) this window, %llu duplicated per view, %llu "
                 "focus-view copies taken (TEST 1352). Indirect draw args per view [1 other eye / 2 / 3 boxes]: "
                 "twin %llu/%llu/%llu, engine's %llu/%llu/%llu (view 0: %llu).",
                 static_cast<unsigned long long>(g_tdSeen), static_cast<unsigned long long>(g_tdDup),
                 static_cast<unsigned long long>(g_tdTake),
                 static_cast<unsigned long long>(g_tdArgTwin[1]), static_cast<unsigned long long>(g_tdArgTwin[2]),
                 static_cast<unsigned long long>(g_tdArgTwin[3]), static_cast<unsigned long long>(g_tdArgOrig[1]),
                 static_cast<unsigned long long>(g_tdArgOrig[2]), static_cast<unsigned long long>(g_tdArgOrig[3]),
                 static_cast<unsigned long long>(g_tdArgOrig[0] + g_tdArgTwin[0]));
        g_tdSeen = g_tdDup = g_tdTake = 0;
        for (int i = 0; i < 4; ++i) g_tdArgTwin[i] = g_tdArgOrig[i] = 0;
    }
    static const bool qp = config_bool("quad_probe_skip", false);
    if (qp && quad_live())
    {
        const int was = g_qpPhase.load(std::memory_order_relaxed);
        g_qpPhase.store(was ^ 1, std::memory_order_relaxed);
        BVR_INFO("Quad probe (TEST 1360): the Stereo perf window above was %s; the next is %s. "
                 "Stand still; quad_probe_skip = 0 turns it off.",
                 was ? "3 RENDERS (other eye's outer skipped)" : "4 RENDERS (quad as it is)",
                 was ? "4 RENDERS (quad as it is)" : "3 RENDERS (other eye's outer skipped)");
    }
    if (!probe_enabled())
        return;
    static const char* const kName[3] = { "OFF", "FULL (one extra view, 1.0)",
                                          "QUARTER (one extra view, 0.5 x 0.5)" };
    const int was = g_probePhase.load(std::memory_order_relaxed);
    const int next = (was + 1) % 3;
    g_probePhase.store(next, std::memory_order_relaxed);
    BVR_INFO("View probe (TEST 1261): the Stereo perf window above was %s; the next is %s. "
             "Stand still for a few windows; stereo_view_probe = 0 turns it off.", kName[was], kName[next]);
}

bool stereo_render_jitter(float* ndcX, float* ndcY)
{
    if (!g_renderJitterValid.load(std::memory_order_relaxed)) return false;
    *ndcX = g_renderJitterX.load(std::memory_order_relaxed);
    *ndcY = g_renderJitterY.load(std::memory_order_relaxed);
    return true;
}

} // namespace bvr
