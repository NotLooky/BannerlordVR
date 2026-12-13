/* =============================================================================
 * stereo_shadow - VR Experimental (perf): what the immediate context has bound,
 *                 kept from the Set* calls instead of asked for with Get* on
 *                 every draw.
 *
 * WHY
 * ---
 * stereo_begin decides, for every draw and dispatch, whether the operation is
 * view-dependent. To do that it used to read the context back: five shaders,
 * their constant buffers, their textures, the render targets, the depth state -
 * around fifteen Get* calls per operation, each one a lock (the device runs
 * with SetMultithreadProtected) plus an AddRef and a Release per object
 * returned. The 2026-11-09 capture puts "deciding" at 5-7 ms of a 28 ms siege
 * frame, on the one thread that limits the frame rate.
 *
 * The engine has just told the context all of those bindings through Set*
 * calls. This module detours those calls and keeps the pointers.
 *
 * WHAT MAKES IT SAFE
 * ------------------
 *   - Shaders, constant buffers and the depth-stencil state only ever change
 *     through calls that are detoured here, so their copies are exact.
 *   - Texture (SRV) bindings can also be dropped by the runtime itself: binding
 *     a resource as an output unbinds it from every input slot, and binding a
 *     view of a current output as an input is refused. So every slot carries
 *     two bits: GET ("an output binding changed since this slot was last known;
 *     ask the context") and CHK ("set since it was last known; refused if its
 *     resource is a current output"). The decision code clears them with a
 *     real Get* of just the slots the shader declares, once per pass rather
 *     than once per draw.
 *   - Render targets, depth target and compute UAVs are never inferred: after
 *     any call that can change them the next decision reads them back once.
 *   - ClearState, ExecuteCommandList, SwapDeviceContextState, a Set* from a
 *     thread other than the render thread, and every frame boundary mark the
 *     whole copy unknown; the next decision re-reads everything.
 *   - The D3D11 runtime swaps a context's method implementations at run time
 *     (the existing draw hooks found three per entry). Every decision compares
 *     the vtable entries this module depends on with the ones it has detoured;
 *     an unknown one is detoured on the spot and the whole copy is re-read.
 *   - perf_shadow_verify compares the copy with the real Get* results on a
 *     sample of operations. Any difference is logged, repaired, and counted;
 *     past a limit the module switches itself off and stereo_begin goes back
 *     to the Get* path for the rest of the session.
 *
 * perf_shadow = 0 in the config turns the whole thing off without a rebuild.
 *
 * TEST 1330 (2026-11-15): ported from the outside perf test build (0.3.0
 * source) into the dev build. Default OFF here (perf_options.h). With grouping
 * or quad views on, the decision stays with begin_op (Get*); the copy then only
 * serves perf_srv_dedup / perf_lazy_stage and is checked the same way. The
 * decision from the copy and ping-pong run with grouping off; with quad views
 * on, for the direct draws ping-pong takes (TEST 1341).
 * ========================================================================== */
#ifndef BVR_STEREO_SHADOW_H
#define BVR_STEREO_SHADOW_H

#include <d3d11.h>
#include <d3d11_1.h>
#include <stdint.h>

namespace bvr {

constexpr int kShadowStages = 6;        /* 0 VS 1 HS 2 DS 3 GS 4 PS 5 CS - as StereoSwap.stage */
constexpr int kShadowCbSlots = D3D11_COMMONSHADER_CONSTANT_BUFFER_API_SLOT_COUNT;   /* 14 */
constexpr int kShadowSrvSlots = D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT;       /* 128 */
constexpr int kShadowOutSlots = D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT;             /* 8 */

struct ShadowState
{
    /* None of these pointers is AddRef'd unless it says so: the context holds a
       reference on everything bound to it. */
    ID3D11DeviceChild*        shader[kShadowStages];
    ID3D11Buffer*             cb[kShadowStages][kShadowCbSlots];
    ID3D11ShaderResourceView* srv[kShadowStages][kShadowSrvSlots];

    /* Per texture slot, one bit each (slot 0..63 in [0], 64..127 in [1]). */
    uint64_t srvGet[kShadowStages][2];   /* unknown: read it back before use */
    uint64_t srvChk[kShadowStages][2];   /* set since last known: may have been refused */

    /* Bumped whenever the stage's shader / any constant slot / any texture slot
       changed value. For callers that memoise per-stage results. */
    uint32_t genShader[kShadowStages];
    uint32_t genCb[kShadowStages];
    uint32_t genSrv[kShadowStages];

    /* Outputs. Read back by shadow_outputs / shadow_cs_uavs when the serial
       moved. THESE ARE AddRef'd, and released the moment an output-changing
       call arrives - never later, so a swap chain resize finds no stray
       reference on its back buffer. */
    uint32_t                   omSerial;        /* bumped by every output-changing call */
    uint32_t                   omHave;          /* the serial rtv/dsv were read at; 0 = none */
    ID3D11RenderTargetView*    rtv[kShadowOutSlots];
    ID3D11DepthStencilView*    dsv;
    ID3D11UnorderedAccessView* omUav[kShadowOutSlots];  /* bound with the render targets */

    uint32_t                   csSerial;
    uint32_t                   csHave;
    ID3D11UnorderedAccessView* csUav[kShadowOutSlots];

    /* Depth-stencil state: exact from its Set call. */
    ID3D11DepthStencilState*   dss;
    uint32_t                   genDss;

    /* First viewport: exact from RSSetViewports (noted by the existing detour). */
    D3D11_VIEWPORT             vp;
    uint32_t                   vpCount;
    bool                       vpKnown;
};

/* Called once the immediate context is known and MinHook is initialised.
   Installs the detours. False when the module is off or could not install. */
bool shadow_install(ID3D11DeviceContext* immediate);

/* True while the copy may be used at all (installed, not switched off). */
bool shadow_usable();

/* The copy for this context, brought up to date, or null when the caller must
   use Get* instead: another context, another thread, module off, or a detour
   could not be put on a new implementation. Call once per operation. */
ShadowState* shadow_for(ID3D11DeviceContext* c);

/* Makes rtv[]/dsv (or csUav[]) current. Cheap when the serial has not moved. */
void shadow_outputs(ID3D11DeviceContext* c, ShadowState& s);
void shadow_cs_uavs(ID3D11DeviceContext* c, ShadowState& s);

/* The first viewport and how many are set, read back once if not known. */
void shadow_viewport(ID3D11DeviceContext* c, ShadowState& s);

/* Defined in vp_patch.cpp: the implementation its VSSetConstantBuffers vtable
   detour forwards to, or null. This module detours that implementation. */
void* shadow_vs_set_cb_impl();

/* Defined in vp_patch.cpp (TEST 1530): detour whatever implementations the
   immediate context's draw/target/viewport slots hold right now, instead of
   waiting for Present's scan. Render thread only. */
void shadow_scan_watched_now();

/* Reads texture slots [lo, hi] of a stage back from the context, repairs the
   copy, and clears their GET and CHK bits. */
void shadow_refresh_srvs(ID3D11DeviceContext* c, ShadowState& s, int stage, int lo, int hi);

/* From detours that live elsewhere (vp_patch.cpp, d3d_hooks.cpp, frame_map.cpp). */
void shadow_note_outputs(ID3D11DeviceContext* c);                     /* OMSetRenderTargets* */
void shadow_note_vs_cbs(ID3D11DeviceContext* c, UINT start, UINT num,
                        ID3D11Buffer* const* buffers);                /* VSSetConstantBuffers */
void shadow_note_viewports(ID3D11DeviceContext* c, UINT n, const D3D11_VIEWPORT* vps);
void shadow_note_wipe(ID3D11DeviceContext* c);                        /* ExecuteCommandList etc. */

/* stereo_bind .. stereo_end, and the twin sync inside stereo_begin, rebind
   outputs and inputs and put every one of them back. While held, the detours
   on this thread leave the copy alone. `csTouched` on release = compute UAV
   slots were rewritten in a way that is not an exact restore (see stereo_end). */
void shadow_hold_begin();
void shadow_hold_end(bool csTouched);
void shadow_hold_reset();       /* after a caught fault: no hold is in force */

/* Per Present, on the render thread: looks for new implementations, marks the
   copy unknown (Present itself unbinds a flip-model back buffer), and logs. */
void shadow_frame_boundary(ID3D11DeviceContext* c, uint64_t frame);

/* A difference found by the caller's own verification. Past a limit the module
   switches itself off. `what` goes to the log for the first few. */
void shadow_report_mismatch(const char* what, int stage, int slot, const void* have,
                            const void* real);
void shadow_count_verified();

/* --- ping-pong (perf_pingpong), implemented in stereo_dup.cpp ---------------
   While g_stereoFlipActive the context is bound for the second eye between two
   draws. The detours here tell it what the engine does meanwhile. */
extern bool g_stereoFlipActive;
void stereo_flip_on_set(int stage, int isSrv, UINT start, UINT num);   /* engine set these slots */
void stereo_flip_flush(ID3D11DeviceContext* c);                        /* back to the engine's bindings */
void stereo_flip_foreign();                                            /* a state call from another thread */
void stereo_note_rt_change();                                          /* TEST 1270 cache: targets changed */
bool stereo_flip_slot_alive(int stage, int isSrv, int slot);           /* that slot holds a twin right now */
/* Stops ping-pong for the session and keeps the state shadow. True when it was
   on until now - false means there was nothing left to stop. */
bool stereo_pp_stop(const char* why);
/* Around a read of slots known not to be swapped: the read is true as it is. */
void shadow_no_flush(bool on);

/* Switches the module off for the rest of the session (the Get* path is used). */
void shadow_disable(const char* why);

/* perf_shadow_verify: 0 = never, N = one operation in N is checked against Get*.
   The first kShadowVerifyAllFrames frames of every session check every op. */
uint32_t shadow_verify_every();

} // namespace bvr

#endif /* BVR_STEREO_SHADOW_H */
