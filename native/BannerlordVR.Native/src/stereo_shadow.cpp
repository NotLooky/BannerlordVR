/* VR Experimental (perf): see stereo_shadow.h for what this is and why it is safe. */
#include "stereo_shadow.h"

#include <windows.h>
#include <intrin.h>

#include "MinHook.h"
#include "bvr_config.h"
#include "bvr_log.h"
#include "perf_options.h"

#include <atomic>
#include <stdio.h>
#include <string.h>

namespace bvr {
namespace {

constexpr int kVariants = 4;            /* implementations of one method the runtime may rotate through */
constexpr int kMismatchLimit = 48;      /* verified differences before the module gives up */

ShadowState          g_s = {};
ID3D11DeviceContext* g_ctx = nullptr;
void**               g_vt = nullptr;    /* the immediate context's method table */
std::atomic<bool>    g_installed{ false };
std::atomic<bool>    g_disabled{ false };
std::atomic<bool>    g_foreign{ false };    /* a tracked Set* arrived on another thread */
bool                 g_allDirty = true;     /* owner thread only */
DWORD                g_thread = 0;          /* the thread that runs the frame boundary */
uint64_t             g_frame = 0;
uint64_t             g_untrustedFrame = ~0ull;   /* a watched slot showed an unknown implementation */
thread_local int     t_hold = 0;
thread_local bool    t_noFlush = false;
bool                 g_lazyStop = false;         /* lazy binds: a state call came from another thread */

/* For the log. Owner thread only, except where atomic. */
uint64_t g_nOps = 0, g_nResync = 0, g_nSrvRefresh = 0, g_nOutRead = 0, g_nNewImpl = 0;
uint64_t g_nVerified = 0;
std::atomic<uint64_t> g_nForeign{ 0 };
std::atomic<int>      g_nMismatch{ 0 };     /* in the current burst - see shadow_report_mismatch */
int      g_nMismatchTotal = 0;              /* this session, for the log */
int      g_mismatchLogMore = 0;             /* extra lines after ping-pong was stopped */
uint64_t g_mismatchFrame = 0;

/* The calling thread's id straight from the thread block (x64: gs:[48h]) -
   GetCurrentThreadId() is a call through an import, and this runs in every
   detour. */
inline bool owner() { return __readgsdword(0x48) == g_thread; }

/* The config switches, read once at install: a function-local static costs a
   guard check on every call, and the detours make tens of thousands a frame. */
bool g_cfgLazy = false, g_cfgDedup = false;


inline bool tracked(ID3D11DeviceContext* c)
{
    return c == g_ctx && t_hold == 0 && !g_disabled.load(std::memory_order_relaxed);
}

inline void foreign()
{
    g_nForeign.fetch_add(1, std::memory_order_relaxed);
    g_foreign.store(true, std::memory_order_release);
    if (g_stereoFlipActive)
        stereo_flip_foreign();
    g_lazyStop = true;              /* nothing more is held back; what is, goes on at the next call */
}

void release_om()
{
    for (auto& v : g_s.rtv)
        if (v) { v->Release(); v = nullptr; }
    if (g_s.dsv) { g_s.dsv->Release(); g_s.dsv = nullptr; }
    for (auto& v : g_s.omUav)
        if (v) { v->Release(); v = nullptr; }
    g_s.omHave = 0;
}

void release_cs()
{
    for (auto& v : g_s.csUav)
        if (v) { v->Release(); v = nullptr; }
    g_s.csHave = 0;
}

/* Any call that can change what is bound for output. The runtime unbinds the
   resources involved from input slots as part of the same call, so no texture
   slot is known afterwards. */
void outputs_changed()
{
    ++g_s.omSerial;
    ++g_s.csSerial;
    release_om();
    release_cs();
    for (int st = 0; st < kShadowStages; ++st)
    {
        g_s.srvGet[st][0] = ~0ull;
        g_s.srvGet[st][1] = ~0ull;
    }
}

void wipe()
{
    /* The references go now, not at the next decision: this is what runs when
       the engine clears state before resizing its swap chain. */
    release_om();
    release_cs();
    g_allDirty = true;
}

// --- what the detours do ----------------------------------------------------

/* ---------------------------------------------------------------------------
   LAZY TEXTURE BINDS FOR A STAGE WITHOUT A SHADER (perf_lazy_stage).

   Capture 2026-11-09_05-52-07, a siege: the engine spends 17.5% of the render
   thread in SetShaderResources, from one function that binds each texture to
   the vertex, domain and pixel stages in turn - and across three frame maps
   (19,000 draws) no domain, hull or geometry shader is ever bound. A third of
   that time binds textures nothing can read.

   While a hull/domain/geometry stage has no shader, a texture bind to it is
   not passed on. The shadow copy takes the new values (it is the engine's view
   of the bindings either way), each held with a reference - the engine may
   drop its own the moment the call returns, trusting the context's - and the
   slots are marked pending. They are applied, in one call per run of slots:

     - before a shader is bound to that stage;
     - before any change of outputs, so the runtime's rule "a resource bound
       for writing cannot be bound for reading" is applied to exactly the
       bindings it would have seen;
     - before ClearState, a command list, a context-state swap;
     - before anybody reads that stage's textures back (Get*), which covers
       this module's own read-backs and checks;
     - at every frame boundary, and if the module is switched off.

   So at every point where the bindings can be observed or can matter, the
   context holds what it would have held.
   --------------------------------------------------------------------------- */
uint64_t g_pend[kShadowStages][2] = {};      /* stages 1..3 only; owner thread */
uint64_t g_nSrvCalls[kShadowStages] = {}, g_nSrvSlots[kShadowStages] = {};
uint64_t g_nSrvDropped[kShadowStages] = {}, g_nSrvTrimmed[kShadowStages] = {};
uint64_t g_nLazyHeld = 0, g_nLazySync = 0, g_nLazySyncSlots = 0;

inline bool lazy_stage(int st) { return st >= 1 && st <= 3; }

void real_set_srvs(ID3D11DeviceContext* c, int st, UINT start, UINT num,
                   ID3D11ShaderResourceView* const* v)
{
    switch (st)
    {
    case 1: c->HSSetShaderResources(start, num, v); break;
    case 2: c->DSSetShaderResources(start, num, v); break;
    default: c->GSSetShaderResources(start, num, v); break;
    }
}

/* Applies everything held back for one stage. */
void lazy_sync(ID3D11DeviceContext* c, int st)
{
    if (!lazy_stage(st) || (g_pend[st][0] | g_pend[st][1]) == 0 || c == nullptr)
        return;

    ++t_hold;                       /* our own calls: the detours just pass them on */
    int slot = 0;
    while (slot < kShadowSrvSlots)
    {
        if (((g_pend[st][slot >> 6] >> (slot & 63)) & 1ull) == 0) { ++slot; continue; }
        int end = slot;
        while (end + 1 < kShadowSrvSlots && ((g_pend[st][(end + 1) >> 6] >> ((end + 1) & 63)) & 1ull) != 0)
            ++end;
        real_set_srvs(c, st, static_cast<UINT>(slot), static_cast<UINT>(end - slot + 1), &g_s.srv[st][slot]);
        ++g_nLazySync;
        for (int i = slot; i <= end; ++i)
        {
            /* The context holds it now (or refused it - the CHK bit says "ask"). */
            if (g_s.srv[st][i] != nullptr)
                g_s.srv[st][i]->Release();
            g_s.srvChk[st][i >> 6] |= 1ull << (i & 63);
            ++g_nLazySyncSlots;
        }
        slot = end + 1;
    }
    --t_hold;
    g_pend[st][0] = g_pend[st][1] = 0;
}

void lazy_sync_all(ID3D11DeviceContext* c)
{
    lazy_sync(c, 1);
    lazy_sync(c, 2);
    lazy_sync(c, 3);
}

void on_shader(ID3D11DeviceContext* c, int st, ID3D11DeviceChild* sh)
{
    if (!tracked(c))
        return;
    if (!owner()) { foreign(); return; }
    if (sh != nullptr)
        lazy_sync(c, st);           /* before the stage can read anything */
    if (g_s.shader[st] != sh)
    {
        g_s.shader[st] = sh;
        ++g_s.genShader[st];
    }
}

void on_cbs(ID3D11DeviceContext* c, int st, UINT start, UINT num, ID3D11Buffer* const* b)
{
    if (!tracked(c))
        return;
    if (!owner()) { foreign(); return; }
    if (num == 0)
        return;
    if (b == nullptr || start >= static_cast<UINT>(kShadowCbSlots) ||
        num > static_cast<UINT>(kShadowCbSlots) - start)
    {
        if (g_stereoFlipActive)
            stereo_flip_flush(c);
        g_allDirty = true;          /* not a call the runtime accepts as is: ask it */
        return;
    }
    if (g_stereoFlipActive)
        stereo_flip_on_set(st, 0, start, num);
    bool changed = false;
    for (UINT i = 0; i < num; ++i)
    {
        if (g_s.cb[st][start + i] != b[i])
        {
            g_s.cb[st][start + i] = b[i];
            changed = true;
        }
    }
    if (changed)
        ++g_s.genCb[st];
}

/* True when the call must still be passed on - as *ps / *pn / *pv, which may
   be a part of what was asked for. */
bool on_srvs(ID3D11DeviceContext* c, int st, UINT start, UINT num,
             ID3D11ShaderResourceView* const* v, UINT* ps, UINT* pn,
             ID3D11ShaderResourceView* const** pv)
{
    if (!tracked(c))
        return true;
    if (!owner()) { foreign(); return true; }
    if (num == 0)
        return true;
    if (v == nullptr || start >= static_cast<UINT>(kShadowSrvSlots) ||
        num > static_cast<UINT>(kShadowSrvSlots) - start)
    {
        if (g_stereoFlipActive)
            stereo_flip_flush(c);
        lazy_sync(c, st);
        g_allDirty = true;
        return true;
    }

    ++g_nSrvCalls[st];
    g_nSrvSlots[st] += num;

    /* One slot, a stage with a shader, the copy current: by far the commonest
       call. Either it changes nothing and is dropped, or it is noted and
       passed on. Everything else takes the general path below. */
    if (num == 1 && !g_allDirty && !lazy_stage(st))
    {
        const uint64_t bit = 1ull << (start & 63);
        uint64_t& get = g_s.srvGet[st][start >> 6];
        ID3D11ShaderResourceView*& cur = g_s.srv[st][start];
        if (cur == v[0])
        {
            if (g_cfgDedup && (get & bit) == 0 &&
                !(g_stereoFlipActive && stereo_flip_slot_alive(st, 1, static_cast<int>(start))))
            {
                ++g_nSrvDropped[st];
                return false;
            }
        }
        else
        {
            cur = v[0];
            ++g_s.genSrv[st];
        }
        if (g_stereoFlipActive)
            stereo_flip_on_set(st, 1, start, 1);
        g_s.srvChk[st][start >> 6] |= bit;
        get &= ~bit;
        return true;
    }

    if (lazy_stage(st) && g_cfgLazy && !g_lazyStop && !g_allDirty &&
        g_s.shader[st] == nullptr)
    {
        bool changed = false;
        for (UINT i = 0; i < num; ++i)
        {
            const UINT slot = start + i;
            const uint64_t bit = 1ull << (slot & 63);
            uint64_t& pend = g_pend[st][slot >> 6];
            ID3D11ShaderResourceView* old = g_s.srv[st][slot];
            const bool known = (g_s.srvGet[st][slot >> 6] & bit) == 0;
            if (known && old == v[i])
                continue;                       /* held back or bound: already this */
            if ((pend & bit) != 0 && old != nullptr)
                old->Release();                 /* a held-back value replaced before it was applied */
            g_s.srv[st][slot] = v[i];
            if (v[i] != nullptr)
                v[i]->AddRef();
            pend |= bit;
            g_s.srvGet[st][slot >> 6] &= ~bit;
            g_s.srvChk[st][slot >> 6] |= bit;
            changed = true;
        }
        if (changed)
            ++g_s.genSrv[st];
        ++g_nLazyHeld;
        return false;
    }
    lazy_sync(c, st);       /* nothing may stay held back once binds go straight through */

    /* Slots at either end that already hold what is being set need no call. A
       slot counts only when the copy is known to be current and no twin sits
       in it. Setting a slot to what it holds changes nothing in Direct3D. */
    UINT lo = 0, hi = num;
    if (g_cfgDedup && !g_allDirty)
    {
        auto same = [&](UINT i) {
            const UINT slot = start + i;
            return g_s.srv[st][slot] == v[i] &&
                   ((g_s.srvGet[st][slot >> 6] >> (slot & 63)) & 1ull) == 0 &&
                   !(g_stereoFlipActive && stereo_flip_slot_alive(st, 1, static_cast<int>(slot)));
        };
        while (lo < num && same(lo))
            ++lo;
        while (hi > lo && same(hi - 1))
            --hi;
    }

    if (lo == hi)
    {
        ++g_nSrvDropped[st];
        return false;
    }
    if (g_stereoFlipActive)
        stereo_flip_on_set(st, 1, start + lo, hi - lo);
    bool changed = false;
    for (UINT i = lo; i < hi; ++i)
    {
        const UINT slot = start + i;
        if (g_s.srv[st][slot] != v[i])
        {
            g_s.srv[st][slot] = v[i];
            changed = true;
        }
        const uint64_t bit = 1ull << (slot & 63);
        g_s.srvChk[st][slot >> 6] |= bit;
        g_s.srvGet[st][slot >> 6] &= ~bit;
    }
    if (changed)
        ++g_s.genSrv[st];
    if (lo != 0 || hi != num)
        g_nSrvTrimmed[st] += num - (hi - lo);
    *ps = start + lo;
    *pn = hi - lo;
    *pv = v + lo;
    return true;
}

void on_output_call(ID3D11DeviceContext* c)
{
    if (!tracked(c))
        return;
    if (!owner()) { foreign(); return; }
    if (g_stereoFlipActive)
        stereo_flip_flush(c);       /* before the call: the engine's own targets go back first */
    lazy_sync_all(c);               /* and the runtime judges the bindings it would have seen */
    outputs_changed();
}

void on_dss(ID3D11DeviceContext* c, ID3D11DepthStencilState* state)
{
    if (!tracked(c))
        return;
    if (!owner()) { foreign(); return; }
    if (g_s.dss != state)
    {
        g_s.dss = state;
        ++g_s.genDss;
    }
}

void on_wipe(ID3D11DeviceContext* c)
{
    /* TEST 1510: ClearState, a context-state swap or a command list changes the
       bound targets without an OMSet* the TEST 1270 cache sees ("a bind the hooks
       did not see" - only ever in the crash tester's logs). */
    stereo_note_rt_change();
    if (c != g_ctx || g_disabled.load(std::memory_order_relaxed))
        return;
    if (!owner()) { foreign(); return; }
    if (g_stereoFlipActive)
        stereo_flip_flush(c);
    lazy_sync_all(c);
    wipe();
}

// --- the detours ------------------------------------------------------------

enum Family { F_SHADER, F_CB, F_CB1, F_SRV, F_CSUAV, F_DSS, F_CLEAR, F_SWAP, F_SO, F_WATCH, F_GET };

/* perf_pingpong only: anything that READS the bindings of the draw stages or
   the outputs must see the engine's, not the second eye's. Whoever asks - the
   engine, this mod, the shadow's own read-backs - the flip is undone first. */
void on_get(ID3D11DeviceContext* c, int lazyStage)
{
    if (c != g_ctx || t_hold != 0 || !owner())
        return;
    if (lazyStage != 0)
        lazy_sync(c, lazyStage);    /* a read of that stage's textures sees them applied */
    if (g_stereoFlipActive && !t_noFlush)
        stereo_flip_flush(c);
}

/* HS/DS/GS GetShaderResources, by vtable index. */
inline int lazy_stage_of_get(int vtSlot)
{
    return vtSlot == 97 ? 1 : vtSlot == 101 ? 2 : vtSlot == 87 ? 3 : 0;
}

struct Hook
{
    int         slot;       /* vtable index */
    Family      fam;
    int         stage;
    const char* name;
    void*       detour[kVariants];
    void*       target[kVariants];
    void*       tramp[kVariants];
    void*       alias;      /* another module's vtable detour sitting in the slot */
    void*       last;       /* the entry as last seen: the per-op check's fast path */
    void*       seen[8];    /* F_WATCH: implementations another module has detoured */
    int         nSeen;
};

/* Declared before the templates, defined after them. */
extern Hook g_hooks[];

using PFN_SetShader = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11DeviceChild*,
                                                ID3D11ClassInstance* const*, UINT);
using PFN_SetCbs = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, ID3D11Buffer* const*);
using PFN_SetCbs1 = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, ID3D11Buffer* const*,
                                              const UINT*, const UINT*);
using PFN_SetSrvs = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT,
                                              ID3D11ShaderResourceView* const*);
using PFN_SetCsUavs = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT,
                                                ID3D11UnorderedAccessView* const*, const UINT*);
using PFN_SetDss = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11DepthStencilState*, UINT);
using PFN_ClearState = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*);
using PFN_SwapState = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, void*, void**);
using PFN_SoTargets = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, ID3D11Buffer* const*,
                                                const UINT*);

template <int ID, int V>
void STDMETHODCALLTYPE d_shader(ID3D11DeviceContext* c, ID3D11DeviceChild* sh,
                                ID3D11ClassInstance* const* ci, UINT n)
{
    on_shader(c, g_hooks[ID].stage, sh);
    reinterpret_cast<PFN_SetShader>(g_hooks[ID].tramp[V])(c, sh, ci, n);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_cbs(ID3D11DeviceContext* c, UINT start, UINT num, ID3D11Buffer* const* b)
{
    on_cbs(c, g_hooks[ID].stage, start, num, b);
    reinterpret_cast<PFN_SetCbs>(g_hooks[ID].tramp[V])(c, start, num, b);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_cbs1(ID3D11DeviceContext* c, UINT start, UINT num, ID3D11Buffer* const* b,
                              const UINT* first, const UINT* count)
{
    on_cbs(c, g_hooks[ID].stage, start, num, b);
    reinterpret_cast<PFN_SetCbs1>(g_hooks[ID].tramp[V])(c, start, num, b, first, count);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_srvs(ID3D11DeviceContext* c, UINT start, UINT num,
                              ID3D11ShaderResourceView* const* v)
{
    /* THE COMMONEST CALL OF ALL, AND IT CHANGES NOTHING. Frame map
       20261016_051451: from one draw to the next 0.3 vertex-stage and 0.9
       pixel-stage texture slots change, yet SetShaderResources is 17.5% of the
       render thread in a siege - the engine re-binds what is already bound,
       one slot at a time, to three stages. That call is recognised here in a
       handful of instructions and not passed on: the copy says the slot holds
       exactly this view, the copy is current for that slot, and no twin sits
       in it. (For a stage whose binds are held back the same test means "this
       is already the value held or bound".) */
    constexpr int ST = ID - 18;         /* the six SetShaderResources hooks are IDs 18..23, in stage order */
    if (num == 1 && c == g_ctx && g_cfgDedup && !g_allDirty && !g_stereoFlipActive && t_hold == 0 &&
        owner() && start < kShadowSrvSlots &&
        v != nullptr && g_s.srv[ST][start] == v[0] &&
        ((g_s.srvGet[ST][start >> 6] >> (start & 63)) & 1ull) == 0)
    {
        ++g_nSrvCalls[ST];
        ++g_nSrvDropped[ST];
        return;
    }
    UINT s2 = start, n2 = num;
    ID3D11ShaderResourceView* const* v2 = v;
    if (on_srvs(c, g_hooks[ID].stage, start, num, v, &s2, &n2, &v2))
        reinterpret_cast<PFN_SetSrvs>(g_hooks[ID].tramp[V])(c, s2, n2, v2);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_csuavs(ID3D11DeviceContext* c, UINT start, UINT num,
                                ID3D11UnorderedAccessView* const* v, const UINT* counts)
{
    on_output_call(c);
    reinterpret_cast<PFN_SetCsUavs>(g_hooks[ID].tramp[V])(c, start, num, v, counts);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_dss(ID3D11DeviceContext* c, ID3D11DepthStencilState* s, UINT ref)
{
    on_dss(c, s);
    reinterpret_cast<PFN_SetDss>(g_hooks[ID].tramp[V])(c, s, ref);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_clear(ID3D11DeviceContext* c)
{
    on_wipe(c);
    reinterpret_cast<PFN_ClearState>(g_hooks[ID].tramp[V])(c);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_swap(ID3D11DeviceContext* c, void* state, void** previous)
{
    on_wipe(c);
    reinterpret_cast<PFN_SwapState>(g_hooks[ID].tramp[V])(c, state, previous);
    on_wipe(c);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_so(ID3D11DeviceContext* c, UINT n, ID3D11Buffer* const* b, const UINT* off)
{
    on_output_call(c);
    reinterpret_cast<PFN_SoTargets>(g_hooks[ID].tramp[V])(c, n, b, off);
}

using PFN_GetArr = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, void**);
using PFN_GetArr1 = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, void**, UINT*, UINT*);
using PFN_OMGet = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, ID3D11RenderTargetView**,
                                            ID3D11DepthStencilView**);
using PFN_OMGetUav = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, ID3D11RenderTargetView**,
                                               ID3D11DepthStencilView**, UINT, UINT,
                                               ID3D11UnorderedAccessView**);

template <int ID, int V>
void STDMETHODCALLTYPE d_get(ID3D11DeviceContext* c, UINT start, UINT num, void** out)
{
    on_get(c, lazy_stage_of_get(g_hooks[ID].slot));
    reinterpret_cast<PFN_GetArr>(g_hooks[ID].tramp[V])(c, start, num, out);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_get1(ID3D11DeviceContext* c, UINT start, UINT num, void** out, UINT* first,
                              UINT* count)
{
    on_get(c, 0);
    reinterpret_cast<PFN_GetArr1>(g_hooks[ID].tramp[V])(c, start, num, out, first, count);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_omget(ID3D11DeviceContext* c, UINT n, ID3D11RenderTargetView** r,
                               ID3D11DepthStencilView** d)
{
    on_get(c, 0);
    reinterpret_cast<PFN_OMGet>(g_hooks[ID].tramp[V])(c, n, r, d);
}

template <int ID, int V>
void STDMETHODCALLTYPE d_omgetuav(ID3D11DeviceContext* c, UINT n, ID3D11RenderTargetView** r,
                                  ID3D11DepthStencilView** d, UINT us, UINT un,
                                  ID3D11UnorderedAccessView** u)
{
    on_get(c, 0);
    reinterpret_cast<PFN_OMGetUav>(g_hooks[ID].tramp[V])(c, n, r, d, us, un, u);
}

#define BVR_SH_D(fn, id) { reinterpret_cast<void*>(&fn<id, 0>), reinterpret_cast<void*>(&fn<id, 1>), \
                           reinterpret_cast<void*>(&fn<id, 2>), reinterpret_cast<void*>(&fn<id, 3>) }
#define BVR_SH_NONE { nullptr, nullptr, nullptr, nullptr }

/* ID3D11DeviceContext: 0-2 IUnknown, 3-6 ID3D11DeviceChild, the context's own
   methods from 7; ID3D11DeviceContext1's from 115. The index of each entry in
   this table is the ID its detours were instantiated with. */
Hook g_hooks[] = {
    /*  0 */ { 11,  F_SHADER, 0, "VSSetShader",            BVR_SH_D(d_shader, 0) },
    /*  1 */ { 60,  F_SHADER, 1, "HSSetShader",            BVR_SH_D(d_shader, 1) },
    /*  2 */ { 64,  F_SHADER, 2, "DSSetShader",            BVR_SH_D(d_shader, 2) },
    /*  3 */ { 23,  F_SHADER, 3, "GSSetShader",            BVR_SH_D(d_shader, 3) },
    /*  4 */ { 9,   F_SHADER, 4, "PSSetShader",            BVR_SH_D(d_shader, 4) },
    /*  5 */ { 69,  F_SHADER, 5, "CSSetShader",            BVR_SH_D(d_shader, 5) },
    /*  6 */ { 7,   F_CB,     0, "VSSetConstantBuffers",   BVR_SH_D(d_cbs, 6) },
    /*  7 */ { 62,  F_CB,     1, "HSSetConstantBuffers",   BVR_SH_D(d_cbs, 7) },
    /*  8 */ { 66,  F_CB,     2, "DSSetConstantBuffers",   BVR_SH_D(d_cbs, 8) },
    /*  9 */ { 22,  F_CB,     3, "GSSetConstantBuffers",   BVR_SH_D(d_cbs, 9) },
    /* 10 */ { 16,  F_CB,     4, "PSSetConstantBuffers",   BVR_SH_D(d_cbs, 10) },
    /* 11 */ { 71,  F_CB,     5, "CSSetConstantBuffers",   BVR_SH_D(d_cbs, 11) },
    /* 12 */ { 119, F_CB1,    0, "VSSetConstantBuffers1",  BVR_SH_D(d_cbs1, 12) },
    /* 13 */ { 120, F_CB1,    1, "HSSetConstantBuffers1",  BVR_SH_D(d_cbs1, 13) },
    /* 14 */ { 121, F_CB1,    2, "DSSetConstantBuffers1",  BVR_SH_D(d_cbs1, 14) },
    /* 15 */ { 122, F_CB1,    3, "GSSetConstantBuffers1",  BVR_SH_D(d_cbs1, 15) },
    /* 16 */ { 123, F_CB1,    4, "PSSetConstantBuffers1",  BVR_SH_D(d_cbs1, 16) },
    /* 17 */ { 124, F_CB1,    5, "CSSetConstantBuffers1",  BVR_SH_D(d_cbs1, 17) },
    /* 18 */ { 25,  F_SRV,    0, "VSSetShaderResources",   BVR_SH_D(d_srvs, 18) },
    /* 19 */ { 59,  F_SRV,    1, "HSSetShaderResources",   BVR_SH_D(d_srvs, 19) },
    /* 20 */ { 63,  F_SRV,    2, "DSSetShaderResources",   BVR_SH_D(d_srvs, 20) },
    /* 21 */ { 31,  F_SRV,    3, "GSSetShaderResources",   BVR_SH_D(d_srvs, 21) },
    /* 22 */ { 8,   F_SRV,    4, "PSSetShaderResources",   BVR_SH_D(d_srvs, 22) },
    /* 23 */ { 67,  F_SRV,    5, "CSSetShaderResources",   BVR_SH_D(d_srvs, 23) },
    /* 24 */ { 68,  F_CSUAV,  5, "CSSetUnorderedAccessViews", BVR_SH_D(d_csuavs, 24) },
    /* 25 */ { 36,  F_DSS,    0, "OMSetDepthStencilState", BVR_SH_D(d_dss, 25) },
    /* 26 */ { 110, F_CLEAR,  0, "ClearState",             BVR_SH_D(d_clear, 26) },
    /* 27 */ { 131, F_SWAP,   0, "SwapDeviceContextState", BVR_SH_D(d_swap, 27) },
    /* 28 */ { 37,  F_SO,     0, "SOSetTargets",           BVR_SH_D(d_so, 28) },
    /* Detoured by vp_patch.cpp / frame_map.cpp, which call shadow_note_*. Only
       watched here: an implementation they have not detoured yet makes the rest
       of that frame use the Get* path. */
    /* 29 */ { 33,  F_WATCH,  0, "OMSetRenderTargets",     BVR_SH_NONE },
    /* 30 */ { 34,  F_WATCH,  0, "OMSetRenderTargetsAndUnorderedAccessViews", BVR_SH_NONE },
    /* 31 */ { 58,  F_WATCH,  0, "ExecuteCommandList",     BVR_SH_NONE },
    /* 32 */ { 44,  F_WATCH,  0, "RSSetViewports",         BVR_SH_NONE },
    /* perf_pingpong only - see on_get. The draw stages and the outputs. */
    /* 33 */ { 72,  F_GET,    0, "VSGetConstantBuffers",   BVR_SH_D(d_get, 33) },
    /* 34 */ { 100, F_GET,    1, "HSGetConstantBuffers",   BVR_SH_D(d_get, 34) },
    /* 35 */ { 104, F_GET,    2, "DSGetConstantBuffers",   BVR_SH_D(d_get, 35) },
    /* 36 */ { 81,  F_GET,    3, "GSGetConstantBuffers",   BVR_SH_D(d_get, 36) },
    /* 37 */ { 77,  F_GET,    4, "PSGetConstantBuffers",   BVR_SH_D(d_get, 37) },
    /* 38 */ { 84,  F_GET,    0, "VSGetShaderResources",   BVR_SH_D(d_get, 38) },
    /* 39 */ { 97,  F_GET,    1, "HSGetShaderResources",   BVR_SH_D(d_get, 39) },
    /* 40 */ { 101, F_GET,    2, "DSGetShaderResources",   BVR_SH_D(d_get, 40) },
    /* 41 */ { 87,  F_GET,    3, "GSGetShaderResources",   BVR_SH_D(d_get, 41) },
    /* 42 */ { 73,  F_GET,    4, "PSGetShaderResources",   BVR_SH_D(d_get, 42) },
    /* 43 */ { 89,  F_GET,    0, "OMGetRenderTargets",     BVR_SH_D(d_omget, 43) },
    /* 44 */ { 90,  F_GET,    0, "OMGetRenderTargetsAndUnorderedAccessViews", BVR_SH_D(d_omgetuav, 44) },
    /* 45 */ { 125, F_GET,    0, "VSGetConstantBuffers1",  BVR_SH_D(d_get1, 45) },
    /* 46 */ { 126, F_GET,    1, "HSGetConstantBuffers1",  BVR_SH_D(d_get1, 46) },
    /* 47 */ { 127, F_GET,    2, "DSGetConstantBuffers1",  BVR_SH_D(d_get1, 47) },
    /* 48 */ { 128, F_GET,    3, "GSGetConstantBuffers1",  BVR_SH_D(d_get1, 48) },
    /* 49 */ { 129, F_GET,    4, "PSGetConstantBuffers1",  BVR_SH_D(d_get1, 49) },
};
constexpr int kHooks = static_cast<int>(sizeof(g_hooks) / sizeof(g_hooks[0]));

bool has11_1 = false;

inline bool slot_exists(const Hook& h)
{
    return (h.slot < 115 || has11_1) &&
           (h.fam != F_GET || perf_pingpong() ||
            (perf_lazy_stage() && lazy_stage_of_get(h.slot) != 0));
}

/* Detours one implementation. `queue` batches the enable (one thread freeze for
   the whole install instead of one per method). */
bool hook_impl(Hook& h, void* target, bool queue)
{
    for (int v = 0; v < kVariants; ++v)
        if (h.target[v] == target)
            return true;

    for (int v = 0; v < kVariants; ++v)
    {
        if (h.target[v] != nullptr)
            continue;
        void* tramp = nullptr;
        MH_STATUS st = MH_CreateHook(target, h.detour[v], &tramp);
        if (st != MH_OK)
        {
            BVR_WARN("State shadow: MinHook refused %s at %p (status %d).", h.name, target,
                     static_cast<int>(st));
            return false;
        }
        h.tramp[v] = tramp;         /* before it can be entered */
        h.target[v] = target;
        st = queue ? MH_QueueEnableHook(target) : MH_EnableHook(target);
        if (st != MH_OK)
        {
            BVR_WARN("State shadow: could not enable the detour on %s at %p (status %d).",
                     h.name, target, static_cast<int>(st));
            return false;
        }
        if (!queue)
            BVR_INFO("State shadow: %s implementation %d detoured at %p.", h.name, v, target);
        return true;
    }
    BVR_WARN("State shadow: %s has shown more than %d implementations.", h.name, kVariants);
    return false;
}

bool known_impl(const Hook& h, void* p)
{
    if (p == h.alias)
        return true;
    for (int v = 0; v < kVariants; ++v)
        if (h.target[v] == p)
            return true;
    for (int i = 0; i < h.nSeen; ++i)
        if (h.seen[i] == p)
            return true;
    return false;
}

/* The entry differs from the last one seen. Usually the runtime rotating
   between implementations already detoured; otherwise a new one. */
bool slot_moved(Hook& h, void* p)
{
    h.last = p;
    if (known_impl(h, p))
        return true;

    ++g_nNewImpl;
    if (h.fam == F_WATCH)
    {
        /* Not ours to detour. Its owner scanned only at Present, and a slot that
           holds this implementation only mid-frame was never seen there (TEST 1530):
           have it hooked now, and drop the cached targets bound through it. */
        shadow_scan_watched_now();
        stereo_note_rt_change();
        g_untrustedFrame = g_frame;
        g_allDirty = true;
        release_om();
        release_cs();
        return true;
    }

    /* The runtime swaps a whole family of methods at once, and enabling one
       detour freezes every thread for tens of milliseconds. So every entry that
       shows an unknown implementation right now is taken in one go. */
    bool ok = true;
    int made = 0;
    for (int i = 0; i < kHooks && ok; ++i)
    {
        Hook& o = g_hooks[i];
        if (o.fam == F_WATCH || !slot_exists(o))
            continue;
        void* q = g_vt[o.slot];
        if (known_impl(o, q))
            continue;
        ok = hook_impl(o, q, true);
        if (ok)
            ++made;
    }
    if (ok)
        ok = MH_ApplyQueued() == MH_OK;
    BVR_INFO("State shadow: %d new method implementation(s) detoured in one pass (first: %s)%s.",
             made, h.name, ok ? "" : " - FAILED");
    if (!ok)
        return false;
    g_allDirty = true;      /* calls made through them before now were not seen */
    return true;
}

void resync_all(ID3D11DeviceContext* c)
{
    ++g_nResync;
    lazy_sync_all(c);       /* what was held back is the newest word on those slots */

    ID3D11VertexShader* vs = nullptr;   c->VSGetShader(&vs, nullptr, nullptr);
    ID3D11HullShader* hs = nullptr;     c->HSGetShader(&hs, nullptr, nullptr);
    ID3D11DomainShader* ds = nullptr;   c->DSGetShader(&ds, nullptr, nullptr);
    ID3D11GeometryShader* gs = nullptr; c->GSGetShader(&gs, nullptr, nullptr);
    ID3D11PixelShader* ps = nullptr;    c->PSGetShader(&ps, nullptr, nullptr);
    ID3D11ComputeShader* cs = nullptr;  c->CSGetShader(&cs, nullptr, nullptr);
    ID3D11DeviceChild* sh[kShadowStages] = { vs, hs, ds, gs, ps, cs };

    for (int st = 0; st < kShadowStages; ++st)
    {
        g_s.shader[st] = sh[st];
        if (sh[st]) sh[st]->Release();      /* the context keeps it */

        ID3D11Buffer* b[kShadowCbSlots] = {};
        switch (st)
        {
        case 0: c->VSGetConstantBuffers(0, kShadowCbSlots, b); break;
        case 1: c->HSGetConstantBuffers(0, kShadowCbSlots, b); break;
        case 2: c->DSGetConstantBuffers(0, kShadowCbSlots, b); break;
        case 3: c->GSGetConstantBuffers(0, kShadowCbSlots, b); break;
        case 4: c->PSGetConstantBuffers(0, kShadowCbSlots, b); break;
        default: c->CSGetConstantBuffers(0, kShadowCbSlots, b); break;
        }
        for (int i = 0; i < kShadowCbSlots; ++i)
        {
            g_s.cb[st][i] = b[i];
            if (b[i]) b[i]->Release();
        }

        /* Textures lazily: only the slots a shader declares are ever read. */
        g_s.srvGet[st][0] = g_s.srvGet[st][1] = ~0ull;
        ++g_s.genShader[st];
        ++g_s.genCb[st];
        ++g_s.genSrv[st];
    }

    ID3D11DepthStencilState* dss = nullptr;
    UINT ref = 0;
    c->OMGetDepthStencilState(&dss, &ref);
    g_s.dss = dss;
    if (dss) dss->Release();
    ++g_s.genDss;

    ++g_s.omSerial;
    ++g_s.csSerial;
    release_om();
    release_cs();
    g_s.vpKnown = false;

    g_allDirty = false;
}

} // namespace

// ---------------------------------------------------------------------------
// public surface
// ---------------------------------------------------------------------------

uint32_t shadow_verify_every()
{
    static const uint32_t n = [] {
        const float v = config_float("perf_shadow_verify", 256.0f);
        return v <= 0.0f ? 0u : static_cast<uint32_t>(v);
    }();
    return n;
}

bool shadow_usable()
{
    return g_installed.load(std::memory_order_relaxed) && !g_disabled.load(std::memory_order_relaxed);
}

void shadow_disable(const char* why)
{
    if (g_disabled.exchange(true, std::memory_order_acq_rel))
        return;
    BVR_WARN("State shadow switched OFF for this session: %s. stereo_begin reads the context "
             "with Get* again, as the stock build does. Nothing else changes.",
             why ? why : "no reason given");
    g_cfgDedup = false;         /* nothing is dropped once the copy is no longer kept */
    if (g_ctx != nullptr && owner())
        lazy_sync_all(g_ctx);   /* the detours pass everything on from here: nothing may stay held back */
}

bool shadow_install(ID3D11DeviceContext* immediate)
{
    if (!perf_shadow())
    {
        BVR_INFO("State shadow: off (perf_shadow = 0).");
        return false;
    }
    if (g_installed.load(std::memory_order_acquire))
        return true;
    if (immediate == nullptr || immediate->GetType() != D3D11_DEVICE_CONTEXT_IMMEDIATE)
        return false;

    ID3D11DeviceContext1* c1 = nullptr;
    has11_1 = SUCCEEDED(immediate->QueryInterface(__uuidof(ID3D11DeviceContext1),
                                                  reinterpret_cast<void**>(&c1))) && c1 != nullptr;
    void** vt = *reinterpret_cast<void***>(immediate);
    if (has11_1)
    {
        /* One object, one table: the 11.1 methods follow the 11.0 ones. If this
           runtime ever handed out a different table, leave the module off. */
        const bool same = *reinterpret_cast<void***>(c1) == vt &&
                          static_cast<void*>(c1) == static_cast<void*>(immediate);
        c1->Release();
        if (!same)
        {
            BVR_WARN("State shadow: ID3D11DeviceContext1 is not the same object/table as the "
                     "immediate context; not installing.");
            return false;
        }
    }

    g_cfgLazy = perf_lazy_stage();
    g_cfgDedup = perf_srv_dedup();
    g_ctx = immediate;
    g_vt = vt;
    memset(&g_s, 0, sizeof(g_s));
    g_s.omSerial = 1;
    g_s.csSerial = 1;
    g_allDirty = true;

    /* No two entries may share an implementation: the detour would not know
       which stage it is standing in. */
    for (int i = 0; i < kHooks; ++i)
        for (int k = i + 1; k < kHooks; ++k)
            if (slot_exists(g_hooks[i]) && slot_exists(g_hooks[k]) &&
                g_hooks[i].fam != F_WATCH && g_hooks[k].fam != F_WATCH &&
                vt[g_hooks[i].slot] == vt[g_hooks[k].slot])
            {
                BVR_WARN("State shadow: %s and %s share one implementation in this runtime; "
                         "not installing.", g_hooks[i].name, g_hooks[k].name);
                return false;
            }

    bool ok = true;
    int made = 0;
    for (int i = 0; i < kHooks && ok; ++i)
    {
        Hook& h = g_hooks[i];
        if (!slot_exists(h))
            continue;
        void* cur = vt[h.slot];
        h.last = cur;
        if (h.fam == F_WATCH)
        {
            h.seen[h.nSeen++] = cur;
            continue;
        }
        if (h.slot == 7)
        {
            /* vp_patch.cpp has put its own detour in this ENTRY and forwards to
               the implementation; ours goes on the implementation itself. */
            void* impl = shadow_vs_set_cb_impl();
            if (impl != nullptr && impl != cur)
            {
                h.alias = cur;
                cur = impl;
            }
        }
        ok = hook_impl(h, cur, true);
        if (ok)
            ++made;
    }
    if (ok)
        ok = MH_ApplyQueued() == MH_OK;

    if (!ok)
    {
        BVR_WARN("State shadow: could not detour every state-setting method; leaving the "
                 "module off. stereo_begin uses Get* as before.");
        g_disabled.store(true, std::memory_order_release);
        /* The detours that did go on stay: they only forward once disabled. */
        g_installed.store(true, std::memory_order_release);
        return false;
    }

    g_installed.store(true, std::memory_order_release);
    BVR_INFO("State shadow ON: %d state-setting methods of the immediate context detoured "
             "(11.1 methods %s). stereo_begin reads its own copy of the bindings instead of "
             "calling Get* per draw; perf_shadow_verify = %u (one operation in that many is "
             "checked against the context). perf_shadow = 0 turns this off.",
             made, has11_1 ? "included" : "absent", shadow_verify_every());
#if BVR_PP_DEFAULT
    static const char* const kVariant = "ON-PP-BUILD";
#else
    static const char* const kVariant = "off-plain-build";
#endif
    BVR_INFO("Alternating eye order: %s (this build's default: %s; stereo_alternate_eyes = 0 / 1 "
             "overrides).", perf_pingpong() ? "ON" : "off", kVariant);
    return true;
}

ShadowState* shadow_for(ID3D11DeviceContext* c)
{
    if (c != g_ctx || !shadow_usable() || !owner() || t_hold != 0)
        return nullptr;

    /* Has the runtime rotated an implementation we have not detoured? */
    void** vt = *reinterpret_cast<void***>(c);
    if (vt != g_vt)
    {
        shadow_disable("the immediate context's method table pointer changed");
        return nullptr;
    }
    for (int i = 0; i < kHooks; ++i)
    {
        Hook& h = g_hooks[i];
        if (!slot_exists(h))
            continue;
        void* p = vt[h.slot];
        if (p != h.last && !slot_moved(h, p))
        {
            shadow_disable("a new implementation of a state-setting method could not be detoured");
            return nullptr;
        }
    }
    /* vp_patch.cpp keeps its own detour in the VSSetConstantBuffers ENTRY and
       forwards to whichever implementation the runtime last put there. That
       implementation must be one of ours. */
    {
        Hook& h = g_hooks[6];
        void* impl = shadow_vs_set_cb_impl();
        if (impl != nullptr && impl != h.detour[0] && impl != h.detour[1] &&
            impl != h.detour[2] && impl != h.detour[3] && impl != h.alias && !known_impl(h, impl))
        {
            ++g_nNewImpl;
            if (!hook_impl(h, impl, false))
            {
                shadow_disable("a new VSSetConstantBuffers implementation could not be detoured");
                return nullptr;
            }
            g_allDirty = true;
        }
    }
    if (g_untrustedFrame == g_frame)
        return nullptr;

    if (g_foreign.load(std::memory_order_acquire) && g_foreign.exchange(false, std::memory_order_acq_rel))
        g_allDirty = true;
    if (g_allDirty)
        resync_all(c);

    ++g_nOps;
    return &g_s;
}

void shadow_outputs(ID3D11DeviceContext* c, ShadowState& s)
{
    if (s.omHave == s.omSerial)
        return;
    release_om();
    c->OMGetRenderTargets(kShadowOutSlots, s.rtv, &s.dsv);   /* references kept - see header */
    /* Unordered-access views bound alongside them count as outputs too: the
       runtime refuses to bind their resources as textures (seen in the harness). */
    c->OMGetRenderTargetsAndUnorderedAccessViews(0, nullptr, nullptr, 0, kShadowOutSlots, s.omUav);
    s.omHave = s.omSerial;
    ++g_nOutRead;
}

void shadow_cs_uavs(ID3D11DeviceContext* c, ShadowState& s)
{
    if (s.csHave == s.csSerial)
        return;
    release_cs();
    c->CSGetUnorderedAccessViews(0, kShadowOutSlots, s.csUav);
    s.csHave = s.csSerial;
    ++g_nOutRead;
}

void shadow_viewport(ID3D11DeviceContext* c, ShadowState& s)
{
    if (s.vpKnown)
        return;
    UINT n = 1;
    memset(&s.vp, 0, sizeof(s.vp));
    c->RSGetViewports(&n, &s.vp);
    s.vpCount = n;
    s.vpKnown = true;
}

void shadow_refresh_srvs(ID3D11DeviceContext* c, ShadowState& s, int stage, int lo, int hi)
{
    if (lo < 0) lo = 0;
    if (hi >= kShadowSrvSlots) hi = kShadowSrvSlots - 1;
    if (hi < lo)
        return;

    ID3D11ShaderResourceView* v[kShadowSrvSlots];
    const UINT n = static_cast<UINT>(hi - lo + 1);
    switch (stage)
    {
    case 0: c->VSGetShaderResources(static_cast<UINT>(lo), n, v); break;
    case 1: c->HSGetShaderResources(static_cast<UINT>(lo), n, v); break;
    case 2: c->DSGetShaderResources(static_cast<UINT>(lo), n, v); break;
    case 3: c->GSGetShaderResources(static_cast<UINT>(lo), n, v); break;
    case 4: c->PSGetShaderResources(static_cast<UINT>(lo), n, v); break;
    default: c->CSGetShaderResources(static_cast<UINT>(lo), n, v); break;
    }

    bool changed = false;
    for (UINT i = 0; i < n; ++i)
    {
        const int slot = lo + static_cast<int>(i);
        if (s.srv[stage][slot] != v[i])
        {
            s.srv[stage][slot] = v[i];
            changed = true;
        }
        if (v[i]) v[i]->Release();          /* the context keeps it */
        const uint64_t bit = 1ull << (slot & 63);
        s.srvGet[stage][slot >> 6] &= ~bit;
        s.srvChk[stage][slot >> 6] &= ~bit;
    }
    if (changed)
        ++s.genSrv[stage];
    ++g_nSrvRefresh;
}

void shadow_note_outputs(ID3D11DeviceContext* c)
{
    if (g_installed.load(std::memory_order_relaxed))
        on_output_call(c);
}

void shadow_note_vs_cbs(ID3D11DeviceContext* c, UINT start, UINT num, ID3D11Buffer* const* buffers)
{
    if (g_installed.load(std::memory_order_relaxed))
        on_cbs(c, 0, start, num, buffers);
}

void shadow_note_viewports(ID3D11DeviceContext* c, UINT n, const D3D11_VIEWPORT* vps)
{
    if (!g_installed.load(std::memory_order_relaxed) || !tracked(c))
        return;
    if (!owner()) { foreign(); return; }
    g_s.vpCount = n;
    if (n != 0 && vps != nullptr)
        g_s.vp = vps[0];
    else
        memset(&g_s.vp, 0, sizeof(g_s.vp));
    g_s.vpKnown = (n == 0) || vps != nullptr;
}

void shadow_note_wipe(ID3D11DeviceContext* c)
{
    if (g_installed.load(std::memory_order_relaxed))
        on_wipe(c);
}

void shadow_hold_begin() { ++t_hold; }

void shadow_hold_end(bool csTouched)
{
    --t_hold;
    if (csTouched && t_hold == 0 && g_installed.load(std::memory_order_relaxed) && owner())
    {
        ++g_s.csSerial;
        release_cs();
    }
}

void shadow_hold_reset() { t_hold = 0; }

void shadow_no_flush(bool on) { t_noFlush = on; }

void shadow_count_verified() { ++g_nVerified; }

void shadow_report_mismatch(const char* what, int stage, int slot, const void* have,
                            const void* real)
{
    /* A burst long ago (a scene load) does not count against this one. */
    if (g_frame - g_mismatchFrame > 3600)
        g_nMismatch.store(0, std::memory_order_relaxed);
    g_mismatchFrame = g_frame;

    const int total = ++g_nMismatchTotal;
    const int n = g_nMismatch.fetch_add(1, std::memory_order_relaxed) + 1;
    if (total <= 12 || g_mismatchLogMore > 0)
    {
        if (total > 12)
            --g_mismatchLogMore;
        BVR_WARN("State shadow: copy differs from the context - %s, stage %d slot %d: copy %p, "
                 "context %p (difference %d). Repaired from the context.",
                 what ? what : "?", stage, slot, have, real, total);
    }
    g_allDirty = true;
    if (n >= kMismatchLimit)
    {
        /* Ping-pong goes first: it is the part that leaves other bindings in
           the context. Only if the copy still drifts without it does the
           shadow itself go. */
        if (stereo_pp_stop("the state shadow's copy differed from the context too many times "
                           "while it was on"))
        {
            g_nMismatch.store(0, std::memory_order_relaxed);
            g_mismatchLogMore = 12;
        }
        else
            shadow_disable("the copy differed from the context too many times");
    }
}

void shadow_frame_boundary(ID3D11DeviceContext* c, uint64_t frame)
{
    if (!g_installed.load(std::memory_order_relaxed))
        return;

    g_thread = GetCurrentThreadId();
    g_frame = frame;

    if (c == g_ctx && c != nullptr)
        lazy_sync_all(c);

    /* Present unbinds a flip-model back buffer, the tick before this did its
       own rendering, and the next frame starts from whatever that left. */
    release_om();
    release_cs();
    g_allDirty = true;

    /* Whatever the owners of the watched slots have detoured by now. */
    if (c == g_ctx && c != nullptr)
    {
        void** vt = *reinterpret_cast<void***>(c);
        for (int i = 0; i < kHooks; ++i)
        {
            Hook& h = g_hooks[i];
            if (h.fam != F_WATCH || !slot_exists(h))
                continue;
            void* p = vt[h.slot];
            if (!known_impl(h, p) && h.nSeen < 8)
                h.seen[h.nSeen++] = p;
            h.last = p;
        }
    }

    if (frame % 1200 == 0)
    {
        BVR_INFO("State shadow (%s): in the last 1200 frames %llu op(s) decided from the copy, "
                 "%llu full re-read(s), %llu texture range(s) and %llu output set(s) read back, "
                 "%llu op(s) verified against the context with %d difference(s) so far, %llu new "
                 "method implementation(s) seen, %llu state call(s) from other threads.",
                 g_disabled.load(std::memory_order_relaxed) ? "OFF - Get* path in use" : "on",
                 static_cast<unsigned long long>(g_nOps),
                 static_cast<unsigned long long>(g_nResync),
                 static_cast<unsigned long long>(g_nSrvRefresh),
                 static_cast<unsigned long long>(g_nOutRead),
                 static_cast<unsigned long long>(g_nVerified),
                 g_nMismatchTotal,
                 static_cast<unsigned long long>(g_nNewImpl),
                 static_cast<unsigned long long>(g_nForeign.exchange(0, std::memory_order_relaxed)));
        g_nOps = g_nResync = g_nSrvRefresh = g_nOutRead = g_nVerified = g_nNewImpl = 0;

        static const char* const kStage[kShadowStages] = { "VS", "HS", "DS", "GS", "PS", "CS" };
        char line[640] = {};
        int at = 0;
        for (int st = 0; st < kShadowStages; ++st)
        {
            if (g_nSrvCalls[st] == 0)
                continue;
            at += _snprintf_s(line + at, sizeof(line) - at, _TRUNCATE,
                              "%s %.0f call(s) / %.0f slot(s), %.0f dropped whole, %.0f slot(s) trimmed; ",
                              kStage[st], g_nSrvCalls[st] / 1200.0, g_nSrvSlots[st] / 1200.0,
                              g_nSrvDropped[st] / 1200.0, g_nSrvTrimmed[st] / 1200.0);
            if (at < 0 || at >= static_cast<int>(sizeof(line)) - 1)
                break;
        }
        BVR_INFO("Engine texture binds per frame (last 1200 frames): %sto stages without a shader "
                 "%.0f call(s) held back and applied in %.1f call(s) / %.0f slot(s) (perf_lazy_stage "
                 "%s%s, perf_srv_dedup %s).",
                 line, g_nLazyHeld / 1200.0, g_nLazySync / 1200.0, g_nLazySyncSlots / 1200.0,
                 g_cfgLazy ? "on" : "off", g_lazyStop ? " - STOPPED, another thread set state" : "",
                 g_cfgDedup ? "on" : "off");
        for (int st = 0; st < kShadowStages; ++st)
            g_nSrvCalls[st] = g_nSrvSlots[st] = g_nSrvDropped[st] = g_nSrvTrimmed[st] = 0;
        g_nLazyHeld = g_nLazySync = g_nLazySyncSlots = 0;
    }
}

} // namespace bvr
