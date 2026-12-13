/* =============================================================================
 * stereo_dup - both eyes from ONE engine frame, by running every view-dependent
 *              GPU operation twice.
 *
 * WHAT THE FRAME MAP ESTABLISHED (TEST 163, capture 20260913_174929)
 * -----------------------------------------------------------------
 * The engine renders one frame on ONE thread: a depth prepass, a six-target
 * G-buffer, four shadow cascades, light culling, lighting into an HDR target, a
 * post chain, and a final composite into the eye texture. Three constant buffers
 * carry the camera, at sites recovered from the buffers themselves:
 *
 *     1760 B  camera position (+0,+16), view (+112), view-projection (+240),
 *             previous view-projection (+304), an inverse/ray basis (+688,
 *             holding the position at +720), camera-to-world (+928, position
 *             at +976)
 *      128 B  view-projection (+0)          - re-uploaded per pass
 *      224 B  view (+64), inverse (+128, position at +176)  - the compute passes
 *
 * Everything else the engine uploads is WORLD space: object matrices, bones,
 * instances, lights. The projection matrices consume world positions - verified
 * numerically, the camera maps to w = 0 - so moving the eye moves only the
 * camera matrices. That is the whole of the constant work.
 *
 * THE SECOND EYE IS A TRANSLATION. The runtime hands out two eye poses with
 * IDENTICAL orientation and identical symmetric fov, 65 mm apart. So for an eye
 * offset d, in row-vector convention:
 *
 *     world->clip, world->view      M' = T(-d) * M      (row 3 only)
 *     clip->world, camera->world    M' = M * T(+d)
 *     camera position               v' = v + d
 *
 * WHICH OPERATIONS RUN TWICE (TEST 165 - the rule as the first run corrected it)
 * ---------------------------------------------------------------------------
 * An operation is view-dependent when the shader bound to it DECLARES a
 * constant buffer whose current contents are the MAIN VIEW, or DECLARES a
 * texture whose contents differ between the eyes, or tests against / writes
 * into a surface whose contents differ between the eyes.
 *
 * TEST 164 duplicated 98.6% of the frame, and the offline replay of its capture
 * (scratchpad taint_sim.py) named both causes:
 *
 *   - "Main view" meant "any camera site verified". The shadow cascades upload
 *     the 1760-byte buffer with the LIGHT's view-projection but the PLAYER's
 *     position still in it (for LOD), so every cascade draw counted as the main
 *     view and all 877 of them ran twice. Only a verified world->clip or
 *     world->view site makes an upload the main view now: 38% of the frame's
 *     draws go back to running once, and the shadow atlas is shared again.
 *   - A surface, once twinned, tainted every reader forever; and every BOUND
 *     slot counted, including textures the engine had left bound and the shader
 *     never reads. Now only the slots the shader's bytecode declares count
 *     (parsed at creation), and a surface carries a state:
 *
 *       NONE     never differed; no twin
 *       SYNC     twin holds exactly what the original holds
 *       STALE    twin is out of date; the original's contents are shared
 *       DIVERGED twin holds the OTHER eye's version - reading it is per-eye
 *
 *     A clear of the whole surface returns it to SYNC; a write by an operation
 *     that is NOT view-dependent makes a SYNC twin STALE; a view-dependent write
 *     re-syncs a STALE twin BEFORE the original runs, then marks it DIVERGED.
 *
 * PER SUBRESOURCE (TEST 181). The state is kept per mip level and array slice,
 * not per resource. The shadow atlas is a four-slice array cleared one slice at
 * a time; tracked as one surface, a single diverged write left it DIVERGED for
 * the rest of the mission - no whole-resource clear ever comes - so every
 * cascade draw ran twice. Measured: 93-97% of the frame re-issued live, 57.7%
 * when the same rule replays the same capture from clean states.
 *
 * DLSS WRITES OUTSIDE ALL OF THIS (TEST 181). NGX produces its output with no
 * draw or dispatch these hooks see, so the eye-1 copy of it never existed and
 * the second eye was composited from the FIRST eye's resolved image. ngx_hook
 * now evaluates DLSS a second time for eye 1 through the calls below.
 *
 * OUR OWN WORK IS NOT THE ENGINE'S. Everything issued inside our Present tick
 * (staging copies, the mirror, the warp) is ignored here: copying a diverged
 * eye image into a staging texture of ours must not twin that texture.
 *
 * TWINS BELONG TO THE RESOURCE. A twin is attached to its original with
 * SetPrivateDataInterface, so the runtime frees it when the original dies and a
 * recycled pointer can never hand back a stale twin. That is the failure this
 * project has hit repeatedly with pointer-keyed tables.
 * ========================================================================== */
#ifndef BVR_STEREO_DUP_H
#define BVR_STEREO_DUP_H

#include <d3d11.h>
#include <d3d11_1.h>
#include <stddef.h>
#include <stdint.h>
#include <atomic>

namespace bvr {

/* Published from managed: true only while single-frame native stereo is the
   selected mode. Everything below is inert otherwise. */
void stereo_set_active(bool active);
bool stereo_active();

/* World units per metre of the published eyes (1 in a battle; the table's scale on
   the campaign map, TEST 287). The IPD plausibility bounds and the IPD-hold
   hysteresis are in metres and scale with it. */
void stereo_set_world_scale(float scale);

/* A constant-buffer upload, with the bytes the GPU will see. Builds the second
   eye's copy when the upload is the main view, and records whether it is -
   which is what makes the operations that bind it view-dependent. */
void stereo_on_cb_upload(ID3D11Resource* resource, const void* data, uint32_t bytes);

/* TEST 1480: whose scene a per_framef upload (1760 bytes) is, by the same gates
   as stereo_on_cb_upload: 0 another scene or undecidable, 1 the player's, 2 the
   player's in camera-relative coordinates. unitsPerMetre (optional) gets the
   world scale the gate used. */
int stereo_cb_scene(const uint8_t* src, float* unitsPerMetre);

/* A CPU write into a non-constant resource. Mirrored onto the twin when the
   surface has one, so the CPU's part of it stays the same in both eyes. */
void stereo_on_update(ID3D11DeviceContext* c, ID3D11Resource* r, UINT sub,
                      const D3D11_BOX* box, const void* data, UINT rowPitch,
                      UINT depthPitch);

/* DELAYED TINY READBACKS (TEST 185). A copy into a small CPU-read staging texture
   is redirected into one of three of ours (stereo_readback_copy_dst returns the
   destination to use, not AddRef'd); a Map(READ) of that staging texture is
   served from the newest one the GPU has finished, without waiting
   (stereo_readback_map returns the texture actually mapped - Unmap that one -
   or null to map normally). Native stereo only. */
typedef HRESULT (STDMETHODCALLTYPE* StereoMapFn)(ID3D11DeviceContext*, ID3D11Resource*, UINT,
                                                 D3D11_MAP, UINT, D3D11_MAPPED_SUBRESOURCE*);
ID3D11Resource* stereo_readback_copy_dst(ID3D11Resource* dst);
ID3D11Resource* stereo_readback_map(ID3D11DeviceContext* c, ID3D11Resource* r, UINT sub,
                                    D3D11_MAP type, UINT flags, D3D11_MAPPED_SUBRESOURCE* m,
                                    StereoMapFn origMap, HRESULT* hr);

/* Called from shader creation with the bytecode: records which constant
   buffer, texture and UAV slots the shader actually declares. */
void stereo_note_shader(ID3D11DeviceChild* shader, const void* code, size_t len);

constexpr int kStereoSwapMax = 96;
constexpr int kStereoOutSlots = D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT;   /* 8 */

/* QUAD VIEWS 2.1 (TEST 1262): the engine draws one view; native stereo re-issues
   view-dependent work for up to kStereoMaxViews more. View 1 is today's second
   eye and keeps every field and private-data GUID it had; views 2..N have their
   own twins and camera copies, kept in lockstep with view 1 (one surface state
   serves all). stereo_views = N in the cfg (default 1). */
constexpr int kStereoMaxViews = 3;
int stereo_views();

/* --- quad views 2.2 (TEST 1263, quad_views = 1) ------------------------------
   Views 2 and 3 are FOCUS views: view 2 the engine's eye, view 3 the other,
   each zoomed so its box fills the frame (NDC' = k NDC + o). */
/* TEST 1270: every OMSetRenderTargets(+UAVs) - the render-target cache's clock. */
void stereo_note_rt_change();

bool stereo_quad_on();
/* TEST 1284: quad views mode, live (0 off, 1 four full renders, 2 reduced views);
   set only from a rescale, which resizes the eyes with it. */
int  stereo_quad_mode();
void stereo_set_quad_mode(int mode);
/* TEST 1266: the focus box (fraction of each eye axis), applied at the next frame boundary. */
void stereo_set_quad_box(float box);
/* View `view`'s zoom; false when it is not a focus view. shown = the frame that
   just finished (for compose, which runs after the frame boundary). */
bool stereo_view_zoom(int view, float* kx, float* ky, float* ox, float* oy, bool shown = false);
/* TEST 1330: the focus frame's margin past the box, a fraction of the box on each side. */
float stereo_quad_guard();
/* TEST 1280: box follows the gaze (follow), + toward the nose (inward), down -
   NDC of the half-axis; applied at the next frame boundary. */
void stereo_set_quad_place(int follow, float inward, float down);
/* That view's version of a texture the engine rendered (its twin), AddRef'd, or
   null. View 1 = stereo_twin_texture. */
ID3D11Texture2D* stereo_view_texture(int view, ID3D11Texture2D* original);

/* Sets the view the twin calls below resolve to (stereo_twin_for_read/write,
   stereo_mark_output) for its lifetime - ngx_hook's per-view DLSS. */
struct StereoViewScope
{
    explicit StereoViewScope(int view);
    ~StereoViewScope();
    StereoViewScope(const StereoViewScope&) = delete;
    StereoViewScope& operator=(const StereoViewScope&) = delete;
    int was;
};

struct StereoSwap
{
    uint8_t stage;      /* 0 VS 1 HS 2 DS 3 GS 4 PS 5 CS */
    uint8_t isSrv;
    uint8_t slot;
    uint8_t pad;
    void*   orig;       /* held: released by stereo_end */
    void*   twin;       /* SRV: held; constant buffer: owned by the table */
};

/* State carried between the halves of one duplicated operation. POD; lives on
   the caller's stack inside a draw hook. */
struct StereoOp
{
    bool duplicate;
    bool compute;
    bool skip;          /* TEST 548: the water cost probe says do not issue it */
    bool tiny;          /* TEST 1263: writes only 1x1 targets (exposure) - focus views copy it */
    uint8_t shaft;      /* TEST 1267: sun shaft pass - focus views 1 skip it, 2 crop the parent's */
    uint8_t terrain;    /* TEST 1352: map terrain pass - focus views 1 skip it, 2 (last) take the eye's buffers */
    ID3D11ComputeShader* sao;   /* TEST 1290: the engine's AO shader, held while views get their own */
    uint8_t saoSrc;             /* TEST 1295: 0 small-radius AO, 1 large */
    uint8_t aoShare;            /* TEST 1320: 1 an AO pass focus views skip, 2 the upsample they resample */
    bool contact;               /* TEST 1312: the sun shadow mask pass, its outer copy bound */
    bool fast;          /* TEST 1330: decided from the state shadow (same references as begin_op) */
    bool pp;            /* TEST 1330: ping-pong allowed for this op (a direct draw) */
    bool eye1First;     /* TEST 1330: the second eye was already bound - the caller's first
                           draw is eye 1, stereo_bind switches to the engine's eye */
    uint32_t ppSerial;  /* TEST 1330: the output binding this op was decided under */
    bool held;          /* TEST 1330: stereo_bind took a shadow hold that stereo_end gives back */

    ID3D11RenderTargetView*    rtv[kStereoOutSlots];
    ID3D11DepthStencilView*    dsv;
    ID3D11UnorderedAccessView* uav[kStereoOutSlots];

    ID3D11RenderTargetView*    trtv[kStereoOutSlots];
    ID3D11DepthStencilView*    tdsv;
    ID3D11UnorderedAccessView* tuav[kStereoOutSlots];

    int        nSwap;
    StereoSwap swap[kStereoSwapMax];

    /* TEST 1262: views 2..N - the same targets and swaps, that view's twins.
       more[v - 2]; filled by stereo_begin only when stereo_views() > 1. */
    struct MoreView
    {
        ID3D11RenderTargetView*    trtv[kStereoOutSlots];
        ID3D11DepthStencilView*    tdsv;
        ID3D11UnorderedAccessView* tuav[kStereoOutSlots];
        void*                      twin[kStereoSwapMax];   /* per swap; SRVs held */
    };
    int        nMore;
    MoreView   more[kStereoMaxViews - 1];

    int64_t    t0;

    /* TEST 425: the scissor that keeps each eye out of the strip its lens
       never shows. [0] the engine's eye, [1] the re-issued one; the engine's
       rasterizer state and scissor rects are held to be put back. */
    bool                   masked;
    ID3D11RasterizerState* maskRs;
    D3D11_RECT             maskRect[2];
    UINT                   maskSaved;
    D3D11_RECT             maskSavedRects[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE];

    /* TEST 1252: the draw itself, set by the hook BEFORE stereo_begin so a
       grouped batch can replay it - the trampoline to call and its arguments.
       drawKind 0 = not recordable. deferred (set by stereo_begin) = the second
       eye is recorded for the batch replay: the hook must NOT re-issue it, only
       call stereo_end. */
    uint8_t                drawKind = 0;
    bool                   deferred = false;
    void*                  drawFn = nullptr;
    UINT                   drawArgs[5] = {};
    ID3D11Buffer*          drawArgBuf = nullptr;   /* indirect: not held */
};

enum StereoDrawKind : uint8_t
{
    SDK_NONE = 0, SDK_DRAW_INDEXED, SDK_DRAW_INDEXED_INSTANCED, SDK_DRAW, SDK_DRAW_INSTANCED,
    SDK_DRAW_INDEXED_INSTANCED_INDIRECT, SDK_DRAW_INSTANCED_INDIRECT
};

/* TEST 425: the runtime's eye field of view, from the frame's located views -
   the tangent of the eye's NASAL half-angle (the side facing the other eye)
   and the eye image's width / height. */
void stereo_set_eye_fov(float nasalTan, float eyeAspect, uint32_t renderW, uint32_t renderH, uint32_t outW, uint32_t outH);


/* Reads the bindings, decides whether this operation is view-dependent, and -
   if it is - makes sure every surface it is about to write has a twin holding
   the right contents. Call BEFORE the operation runs.

   Returns false when the operation is not view-dependent; nothing is held and
   the caller issues it once, as normal. */
bool stereo_begin(ID3D11DeviceContext* c, StereoOp& op, bool compute);

/* TEST 1330 (perf_pingpong): stereo_begin for a DIRECT draw whose two issues are
   identical calls - the only kind that may run its second eye first. With
   perf_pingpong off this is stereo_begin. */
bool stereo_begin_draw(ID3D11DeviceContext* c, StereoOp& op);

/* TEST 1330: puts the engine's own bindings back if a ping-pong left the context
   bound for the second eye. A load and a return otherwise. */
void stereo_flip_flush(ID3D11DeviceContext* c);

/* Swaps in extra view `view`'s (1..stereo_views()) targets, twins and
   constants. The caller then re-issues the identical draw or dispatch, once per
   view: for (v = 1; v <= stereo_views(); ++v) if (stereo_bind(c, op, v)) draw;
   False = that view already has its result (a focus view's exposure, copied). */
bool stereo_bind(ID3D11DeviceContext* c, StereoOp& op, int view = 1);

/* Puts the engine's own bindings back and releases everything held. */
void stereo_end(ID3D11DeviceContext* c, StereoOp& op);

/* The argument buffer an INDIRECT re-issue reads (TEST 340): the twin of the view
   being bound when a duplicated pass wrote that view's own counts, otherwise the original.
   Not AddRef'd - the original owns its twin. Call between stereo_bind and
   stereo_end. */
ID3D11Buffer* stereo_eye1_args(ID3D11Buffer* b);

/* The operations that are not draws but still write surfaces. Each keeps the
   twin and the surface state right. All are called BEFORE the original runs. */
void stereo_clear_rtv(ID3D11DeviceContext* c, ID3D11RenderTargetView* v, const FLOAT col[4]);
void stereo_clear_dsv(ID3D11DeviceContext* c, ID3D11DepthStencilView* v, UINT flags,
                      FLOAT depth, UINT8 stencil);
void stereo_clear_uav_f(ID3D11DeviceContext* c, ID3D11UnorderedAccessView* v, const FLOAT v4[4]);
void stereo_clear_uav_u(ID3D11DeviceContext* c, ID3D11UnorderedAccessView* v, const UINT v4[4]);
void stereo_copy_resource(ID3D11DeviceContext* c, ID3D11Resource* dst, ID3D11Resource* src);
void stereo_copy_region(ID3D11DeviceContext* c, ID3D11Resource* dst, UINT dstSub, UINT x,
                        UINT y, UINT z, ID3D11Resource* src, UINT srcSub, const D3D11_BOX* box);
void stereo_generate_mips(ID3D11DeviceContext* c, ID3D11ShaderResourceView* v);

/* ClearView (D3D11.1). A clear of the whole view when rects is null or n is 0. */
void stereo_clear_view(ID3D11DeviceContext1* c, ID3D11View* v, const FLOAT col[4],
                       const D3D11_RECT* rects, UINT n);

/* The other eye's version of a texture the engine rendered this frame - its
   twin - or null when that texture does not differ between the eyes. AddRef'd.
   The eye image and the eye's scene depth are both read through this. */
ID3D11Texture2D* stereo_twin_texture(ID3D11Texture2D* original);

/* --- for work that writes outside the hooked calls (DLSS) -------------------

   The twin holding eye 1's contents, AddRef'd, or null when no part of the
   resource differs between the eyes. */
ID3D11Resource* stereo_twin_for_read(ID3D11Resource* original);

/* The twin to write eye 1's result into, created when missing (not filled).
   AddRef'd, or null when the resource cannot have one. */
ID3D11Resource* stereo_twin_for_write(ID3D11DeviceContext* c, ID3D11Resource* original);

/* After an external write of the whole resource: `produced` = its twin now holds
   eye 1's version (DIVERGED); otherwise the twin is out of date (STALE) and eye 1
   reads the original. */
void stereo_mark_output(ID3D11Resource* original, bool produced);

/* Suppresses all tracking and duplication on this thread while alive. */
struct StereoIgnore
{
    StereoIgnore();
    ~StereoIgnore();
    StereoIgnore(const StereoIgnore&) = delete;
    StereoIgnore& operator=(const StereoIgnore&) = delete;
};

/* True only while this thread is inside a re-issue, a twin sync or a twin
   write of ours. The render-target hooks skip their bookkeeping then: those
   binds are transient and are undone before the engine draws again. Never true
   outside native stereo. */
bool stereo_in_dup();

/* Per-Present: rolls counters and reports. */
void stereo_frame_boundary();

/* --- grouped second-eye draws (TEST 1250, stereo_group_draws) ---------------
   Immediate context, render thread. Each is a load and a return while off. */

/* Before the real Map / UpdateSubresource: flushes the open batch when the
   write could change what a recorded draw reads, and versions constant buffers. */
void stereo_group_on_write(ID3D11DeviceContext* c, ID3D11Resource* r, D3D11_MAP type, bool update);

/* The persistent block a WRITE_DISCARD map of this constant buffer should hand
   the engine instead of a shadow slot - or null (grouping off). */
uint8_t* stereo_group_cb_block(ID3D11Resource* cb, uint32_t bytes);

/* Before the game's DLSS evaluation; at the very top of Present. */
void stereo_group_flush_ngx();
void stereo_group_flush_present();

/* TEST 1340: one line on what stereo was doing, for the GPU LOST report. */
void stereo_describe_for_crash(char* out, size_t n);
/* TEST 1390: GPU trail mark after our Present work (compose/submit). */
void stereo_trail_submitted();
/* TEST 1500: a GPU trail mark after one pass of our Present work. `step` must be
   a string literal - the mark keeps the pointer. */
void stereo_trail_step(const char* step);

/* TEST 1261 view probe: once per perf window (stereo_perf). */
void stereo_view_probe_window();
bool quad_probe_skip_view1();   /* TEST 1360: this frame skips the other eye's outer */
void quad_probe_frame();        /* TEST 1360: at the frame boundary */

/* TEST 1370: three-render quad - the other eye's outer warped from the engine
   eye's finished image with view 0's depth. */
struct QuadWarp
{
    ID3D11Resource* depth;      /* not held */
    uint32_t w, h;              /* its render size (DLSS subrect) */
    float linY, linZ;           /* z = linZ / (d + linY) */
    float kPx;                  /* shift in depth texels = kPx / z */
    float dir;                  /* the shift goes toward -dir */
};
void quad_warp_note_depth(ID3D11Resource* depth, uint32_t w, uint32_t h);   /* ngx, view 0's evaluate */
bool quad_warp_frame(QuadWarp* out);   /* true: this frame did not render view 1 - warp it */
void quad_warp_broken(const char* why);   /* the warp cannot run: view 1 rendered again */
/* TEST 793: this frame's rendered jitter in NDC (main view, from per_framef). */
bool stereo_render_jitter(float* ndcX, float* ndcY);

/* TEST 1330: draw detours entered while another draw detour was already running
   on that thread (the runtime's amortized draw calling the plain one). Counted
   in vp_patch.cpp, reported with the perf line. */
extern std::atomic<uint64_t> g_cDrawNested;

} // namespace bvr

#endif /* BVR_STEREO_DUP_H */
