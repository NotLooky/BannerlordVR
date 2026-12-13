/* ===========================================================================
   TEST 1330 (2026-11-15): THE SAME DECISION, FROM THE STATE SHADOW - and
   PING-PONG EYE ORDER. Ported from the outside "render-thread perf test build"
   (0.3.0 source) to the dev begin_op. Included by stereo_dup.cpp just before
   stereo_begin; everything here is render-thread only.

   begin_op asks the context what is bound - shaders, constant buffers, texture
   runs, targets, depth state: about fifteen Get* calls per operation, each one
   through the runtime (and its lock where protection is on). begin_op_fast makes
   the SAME decision, by the SAME rules, in the same order, from stereo_shadow's
   copy of the bindings, and hands back an op that holds exactly the references
   begin_op's would - so stereo_bind, stereo_end and release_all are unchanged.

   It is used only while grouping (stereo_group_draws) is off: the recorder's stash
   is begin_op's alone. With quad views on (TEST 1341) it decides only the direct
   draws ping-pong may take, finding every view's twins as begin_op does. Otherwise
   the copy is still kept in step and checked here (perf_srv_dedup and
   perf_lazy_stage need it current) and begin_op decides.

   Memos that hold while g_surfGen (every surface state write) has not moved:
   "is this texture per-eye / in step", "are these targets per-eye", "do they
   need marking / syncing". Per frame: shader declarations, texture views.
   =========================================================================== */
namespace {

// --- shader declarations, per frame ------------------------------------------

struct DeclCacheEntry
{
    ID3D11DeviceChild* sh;      /* AddRef'd until the frame boundary */
    bool               known;
    ShaderDecl         d;
};
constexpr uint32_t kDeclCacheSize = 1024;
DeclCacheEntry g_declCache[kDeclCacheSize] = {};

void decl_cache_flush()
{
    for (DeclCacheEntry& e : g_declCache)
        if (e.sh != nullptr)
        {
            e.sh->Release();
            e.sh = nullptr;
        }
}

const DeclCacheEntry& decl_cached(ID3D11DeviceChild* sh)
{
    const uintptr_t key = reinterpret_cast<uintptr_t>(sh);
    DeclCacheEntry& e = g_declCache[((key >> 4) ^ (key >> 14)) & (kDeclCacheSize - 1)];
    if (e.sh == sh)
        return e;

    ShaderDecl d;
    const bool known = decl_of(sh, d);
    if (!known)
    {
        /* As begin_op: no declaration means every bound slot counts. */
        d.flags = 0;
        d.cb = (1u << 14) - 1;
        d.uav = 0xFFu;
        d.t[0] = d.t[1] = ~0ull;
        d.shared[0] = d.shared[1] = 0;
        d.srvRuns.count = 1;
        d.srvRuns.runs[0].first = 0;
        d.srvRuns.runs[0].last = 127;
    }
    else if (!perf_shader_runs())
        d.srvRuns = build_srv_runs(d.t);
    sh->AddRef();
    if (e.sh != nullptr)
        e.sh->Release();
    e.sh = sh;
    e.known = known;
    e.d = d;
    return e;
}

// --- texture views, per frame -------------------------------------------------

/* The view held (so its address cannot be reused within the frame), its
   ViewInfo, and - valid while gen == g_surfGen - whether it reads a per-eye
   subresource and whether its twin is in step everywhere it covers. */
struct FastSrvEntry
{
    ID3D11ShaderResourceView* view;
    ViewInfo info;
    uint32_t gen;
    bool     div;
    bool     inStep;
};
constexpr uint32_t kFastSrvSize = 2048;
FastSrvEntry g_fastSrv[kFastSrvSize] = {};
uint64_t g_fastSrvHit = 0, g_fastSrvMiss = 0;

inline FastSrvEntry& fast_srv_slot(ID3D11ShaderResourceView* v)
{
    const uintptr_t key = reinterpret_cast<uintptr_t>(v);
    return g_fastSrv[((key >> 4) ^ (key >> 16)) & (kFastSrvSize - 1)];
}

void fast_srv_flush()
{
    for (FastSrvEntry& e : g_fastSrv)
        if (e.view != nullptr)
        {
            e.view->Release();
            e.view = nullptr;
        }
}

/* The entry for a LIVE view (the caller has it from the context), filled if it
   was not there. Null when the view has no resource. */
FastSrvEntry* fast_srv_fill(ID3D11ShaderResourceView* v)
{
    FastSrvEntry& e = fast_srv_slot(v);
    if (e.view == v)
        return &e;
    ++g_fastSrvMiss;
    ViewInfo vi;
    if (!view_info(v, 3, vi))
        return nullptr;
    v->AddRef();
    if (e.view != nullptr)
        e.view->Release();
    e.view = v;
    e.info = vi;
    e.gen = 0;
    return &e;
}

// --- the outputs, per binding ------------------------------------------------

DsUse depth_use_state(ID3D11DepthStencilState* s)
{
    DsUse u = { false, false };
    if (s == nullptr)
    {
        u.read = u.write = true;        /* the default state - as depth_use */
        return u;
    }
    D3D11_DEPTH_STENCIL_DESC d = {};
    s->GetDesc(&d);
    u.read = d.DepthEnable || d.StencilEnable;
    u.write = (d.DepthEnable && d.DepthWriteMask == D3D11_DEPTH_WRITE_MASK_ALL) ||
              (d.StencilEnable && d.StencilWriteMask != 0);
    return u;
}

inline uint64_t bloom_bit(const void* p)
{
    const uintptr_t k = reinterpret_cast<uintptr_t>(p);
    return 1ull << (((k >> 4) ^ (k >> 12) ^ (k >> 20)) & 63);
}

struct OmCache
{
    uint32_t serial;                    /* ShadowState::omSerial this was built at; 0 = none */
    ViewInfo rtvInfo[kStereoOutSlots];  /* res null: no view there, or no resource */
    ViewInfo dsvInfo;
    ID3D11Resource* first;              /* for stereo_perf_pass */
    int      count;
    uint64_t bloom;                     /* every resource bound for output */

    /* Each of these holds while g_surfGen has not moved. */
    uint32_t divGen;    bool rtvDiv;  uint32_t rtvWhy;  bool dsvDiv;
    uint32_t sharedGen; bool sharedDsv;     /* mark_shared_write has nothing to do */
    uint32_t markGen;   bool markDsv;       /* mark_div has nothing to do */
    uint32_t syncGen;   bool syncDsv;       /* no output needs prepare_write */

    uint32_t dssGen;    bool dssHave;  DsUse ds;
};
OmCache g_om = {};

void om_cache_reset()
{
    memset(&g_om, 0, sizeof(g_om));
}

void om_cache_build(ID3D11DeviceContext* c, ShadowState& S)
{
    om_cache_reset();
    OmCache& oc = g_om;
    for (int i = 0; i < kStereoOutSlots; ++i)
    {
        if (S.rtv[i] == nullptr || !view_info(S.rtv[i], 0, oc.rtvInfo[i]))
            memset(&oc.rtvInfo[i], 0, sizeof(oc.rtvInfo[i]));
        if (oc.rtvInfo[i].res != nullptr)
        {
            if (oc.first == nullptr)
                oc.first = oc.rtvInfo[i].res;
            ++oc.count;
            oc.bloom |= bloom_bit(oc.rtvInfo[i].res);
        }
    }
    if (S.dsv == nullptr || !view_info(S.dsv, 1, oc.dsvInfo))
        memset(&oc.dsvInfo, 0, sizeof(oc.dsvInfo));
    if (oc.dsvInfo.res != nullptr)
        oc.bloom |= bloom_bit(oc.dsvInfo.res);

    /* A resource bound for unordered access - beside the render targets or for
       compute - cannot be bound for input either. */
    shadow_cs_uavs(c, S);
    for (int i = 0; i < kStereoOutSlots; ++i)
    {
        ViewInfo vi;
        if (S.csUav[i] != nullptr && view_info(S.csUav[i], 2, vi))
            oc.bloom |= bloom_bit(vi.res);
        if (S.omUav[i] != nullptr && view_info(S.omUav[i], 2, vi))
            oc.bloom |= bloom_bit(vi.res);
    }
    oc.serial = S.omSerial;
}

// --- counters ------------------------------------------------------------------

uint64_t g_fastOps = 0, g_fastDup = 0, g_fastFallback = 0, g_fastGetPath = 0;

/* The stock counters are std::atomic; the shadow path runs on the render thread
   only, so it tallies here and adds the totals once a frame. */
uint64_t f_ops = 0, f_tainted = 0, f_vtShared = 0, f_lightShared = 0;

void fast_tallies_flush()
{
    if (f_ops)         { g_cOps.fetch_add(f_ops, std::memory_order_relaxed); f_ops = 0; }
    if (f_tainted)     { g_cTainted.fetch_add(f_tainted, std::memory_order_relaxed); f_tainted = 0; }
    if (f_vtShared)    { g_cVtShared.fetch_add(f_vtShared, std::memory_order_relaxed); f_vtShared = 0; }
    if (f_lightShared) { g_cLightShared.fetch_add(f_lightShared, std::memory_order_relaxed); f_lightShared = 0; }
}
uint64_t g_fastVerifyAllUntil = 0;       /* frame number: verify densely until then */
bool     g_fastFaultLogged = false;

// --- checking the copy against the context -----------------------------------

/* Compares everything a decision reads with what the context says. True when it
   all agrees. Never dereferences a pointer from the copy. */
bool shadow_verify(ID3D11DeviceContext* c, ShadowState& S, bool compute)
{
    bool ok = true;
    static const int kDrawStages[5] = { 0, 1, 2, 3, 4 };
    static const int kCsStage[1] = { 5 };
    const int* stages = compute ? kCsStage : kDrawStages;
    const int nStages = compute ? 1 : 5;

    for (int si = 0; si < nStages; ++si)
    {
        const int st = stages[si];
        ID3D11DeviceChild* sh = get_stage_shader(c, st);
        if (sh != S.shader[st])
        {
            shadow_report_mismatch("shader", st, 0, S.shader[st], sh);
            ok = false;
        }
        if (sh == nullptr)
            continue;

        ShaderDecl d;
        const bool known = decl_of(sh, d);
        sh->Release();
        if (!known)
        {
            d.cb = (1u << 14) - 1;
            d.t[0] = d.t[1] = ~0ull;
        }

        if (d.cb != 0)
        {
            ID3D11Buffer* b[14] = {};
            get_stage_cbs(c, st, 0, 14, b);
            for (int slot = 0; slot < 14; ++slot)
            {
                if (((d.cb >> slot) & 1u) != 0 && b[slot] != S.cb[st][slot])
                {
                    shadow_report_mismatch("constant buffer", st, slot, S.cb[st][slot], b[slot]);
                    ok = false;
                }
                if (b[slot]) b[slot]->Release();
            }
        }

        if ((d.t[0] | d.t[1]) != 0)
        {
            const SrvRuns runs = build_srv_runs(d.t);
            for (int r = 0; r < runs.count; ++r)
            {
                const int lo = runs.runs[r].first, hi = runs.runs[r].last;
                ID3D11ShaderResourceView* v[D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT] = {};
                get_stage_srvs(c, st, static_cast<UINT>(lo), static_cast<UINT>(hi - lo + 1), v);
                for (int slot = lo; slot <= hi; ++slot)
                {
                    ID3D11ShaderResourceView* real = v[slot - lo];
                    const uint64_t bit = 1ull << (slot & 63);
                    /* A slot still marked GET or CHK is one the decision will ask
                       the context about itself; only settled slots are claims. */
                    const bool settled =
                        ((S.srvGet[st][slot >> 6] | S.srvChk[st][slot >> 6]) & bit) == 0;
                    if (settled && slot_declared(d, slot) && real != S.srv[st][slot])
                    {
                        shadow_report_mismatch("texture", st, slot, S.srv[st][slot], real);
                        ok = false;
                    }
                    if (real) real->Release();
                }
            }
        }
    }

    if (!compute)
    {
        if (S.omHave == S.omSerial)
        {
            ID3D11RenderTargetView* rtv[kStereoOutSlots] = {};
            ID3D11DepthStencilView* dsv = nullptr;
            c->OMGetRenderTargets(kStereoOutSlots, rtv, &dsv);
            for (int i = 0; i < kStereoOutSlots; ++i)
            {
                if (rtv[i] != S.rtv[i])
                {
                    shadow_report_mismatch("render target", 4, i, S.rtv[i], rtv[i]);
                    ok = false;
                }
                if (rtv[i]) rtv[i]->Release();
            }
            if (dsv != S.dsv)
            {
                shadow_report_mismatch("depth target", 4, 0, S.dsv, dsv);
                ok = false;
            }
            if (dsv) dsv->Release();
        }
        ID3D11DepthStencilState* dss = nullptr;
        UINT ref = 0;
        c->OMGetDepthStencilState(&dss, &ref);
        if (dss != S.dss)
        {
            shadow_report_mismatch("depth-stencil state", 4, 0, S.dss, dss);
            ok = false;
        }
        if (dss) dss->Release();

        if (S.vpKnown)
        {
            D3D11_VIEWPORT vp = {};
            UINT n = 1;
            c->RSGetViewports(&n, &vp);
            if (n != (S.vpCount != 0 ? 1u : 0u) || (n != 0 && memcmp(&vp, &S.vp, sizeof(vp)) != 0))
            {
                shadow_report_mismatch("viewport", 4, 0, nullptr, nullptr);
                ok = false;
            }
        }
    }
    else if (S.csHave == S.csSerial)
    {
        ID3D11UnorderedAccessView* uav[kStereoOutSlots] = {};
        c->CSGetUnorderedAccessViews(0, kStereoOutSlots, uav);
        for (int i = 0; i < kStereoOutSlots; ++i)
        {
            if (uav[i] != S.csUav[i])
            {
                shadow_report_mismatch("compute output", 5, i, S.csUav[i], uav[i]);
                ok = false;
            }
            if (uav[i]) uav[i]->Release();
        }
    }
    shadow_count_verified();
    return ok;
}

} // namespace

/* ===========================================================================
   PING-PONG EYE ORDER (perf_pingpong).

   A duplicated draw costs two render-target switches: to the twins for the
   second eye, and back. After a duplicated draw the context is LEFT bound for
   the second eye ("flipped"). If the next thing the engine does is another
   duplicated draw into the same targets, that draw issues its second eye FIRST
   and then switches back for the engine's eye. One switch per draw instead of
   two. The two eyes of one draw write different surfaces and read nothing the
   other writes, so their order does not matter.

   Between the two draws the engine goes on setting state as if nothing were
   different. What keeps that right:
     - the state shadow is the engine's view of the bindings and is unaffected;
     - a Set of a slot the flip swapped overrides the swap: that slot is the
       engine's again and is not "restored" later (stereo_flip_on_set);
     - anything else that depends on the bindings puts the engine's back first
       (stereo_flip_flush): a change of outputs, ClearState, a command list, a
       draw that is not duplicated, an indirect draw, a dispatch, any draw this
       mod issues itself, any Get* of the draw stages or the outputs by anybody,
       DLSS, Present, the frame boundary.
   Only with grouping off (begin_op_any), and never with the eye mask
   (stereo_fov_mask) on.

   TEST 1341, QUAD VIEWS: views 0..N, N = 3. A forward draw runs 0, 1 .. N and
   leaves N bound; the next matching draw runs N, N-1 .. 0 and ends on the
   engine's own. N switches a draw instead of N + 1 (3 instead of 4); plain
   stereo is the N = 1 case (1 instead of 2). Not for sun-shaft or 1x1 exposure
   passes (focus views skip or copy those) nor with VRS on the outer views.
   =========================================================================== */
bool g_stereoFlipActive = false;
std::atomic<uint64_t> g_cDrawNested{ 0 };

namespace {

constexpr int kFlipSwapMax = 16;        /* more swaps than this: not worth the bookkeeping */

struct Flip
{
    bool     active;
    bool     omFlipped;                 /* the twin targets are bound (false after a twin sync) */
    uint32_t omSerial;                  /* the output binding it belongs to */
    ID3D11RenderTargetView* rtv[kStereoOutSlots];      /* the engine's - AddRef'd */
    ID3D11DepthStencilView* dsv;
    ID3D11RenderTargetView* trtv[kStereoOutSlots];     /* compared, never used */
    ID3D11DepthStencilView* tdsv;
    int        nSwap;
    StereoSwap swap[kFlipSwapMax];      /* orig AddRef'd here; twin borrowed (its view owns it) */
    bool       alive[kFlipSwapMax];     /* false once the engine has set that slot itself */
};
Flip g_flip = {};

thread_local bool t_ppCall = false;
bool g_ppOff = false;                    /* stopped for the session */
std::atomic<bool> g_flipForeign{ false };
std::atomic<void*> g_flipForeignWho{ nullptr };
std::atomic<DWORD> g_flipForeignTid{ 0 };
uint64_t g_ppForeign = 0;
uint64_t g_ppFlips = 0, g_ppEye1First = 0, g_ppFlush = 0;

bool pp_enabled()
{
    static const bool on = perf_pingpong() && !mask_enabled();
    return on && !g_ppOff;
}

void flip_set_one(ID3D11DeviceContext* c, const StereoSwap& s, void* p)
{
    if (s.isSrv)
        set_stage_srvs(c, s.stage, s.slot, 1, reinterpret_cast<ID3D11ShaderResourceView**>(&p));
    else
        set_stage_cbs(c, s.stage, s.slot, 1, reinterpret_cast<ID3D11Buffer**>(&p));
}

void flip_release()
{
    for (auto& v : g_flip.rtv)
        if (v) { v->Release(); v = nullptr; }
    if (g_flip.dsv) { g_flip.dsv->Release(); g_flip.dsv = nullptr; }
    for (int i = 0; i < g_flip.nSwap; ++i)
        if (g_flip.swap[i].orig)
            static_cast<IUnknown*>(g_flip.swap[i].orig)->Release();
    g_flip.nSwap = 0;
    g_flip.active = false;
    g_stereoFlipActive = false;
}

/* TEST 1341: the LAST view - what a forward draw leaves bound and a reversed one
   draws first. View 1 in plain stereo, view N with quad views. */
ID3D11RenderTargetView* const* last_trtv(const StereoOp& op)
{
    return op.nMore != 0 ? op.more[op.nMore - 1].trtv : op.trtv;
}
ID3D11DepthStencilView* last_tdsv(const StereoOp& op)
{
    return op.nMore != 0 ? op.more[op.nMore - 1].tdsv : op.tdsv;
}
void* last_twin(const StereoOp& op, int i)
{
    return op.nMore != 0 ? op.more[op.nMore - 1].twin[i] : op.swap[i].twin;
}

bool flip_alive(int stage, int isSrv, int slot)
{
    for (int i = 0; i < g_flip.nSwap; ++i)
        if (g_flip.alive[i] && g_flip.swap[i].stage == stage && g_flip.swap[i].isSrv == isSrv &&
            g_flip.swap[i].slot == slot)
            return true;
    return false;
}

/* From stereo_end instead of restoring: the op's second-eye bindings stay, and
   this remembers how to undo them. The op keeps (and later releases) its own
   references; the flip takes its own on what it must put back. */
void flip_capture(const StereoOp& op)
{
    g_flip.omFlipped = true;
    g_flip.omSerial = op.ppSerial;
    for (int i = 0; i < kStereoOutSlots; ++i)
    {
        g_flip.rtv[i] = op.rtv[i];
        if (g_flip.rtv[i]) g_flip.rtv[i]->AddRef();
        g_flip.trtv[i] = last_trtv(op)[i];
    }
    g_flip.dsv = op.dsv;
    if (g_flip.dsv) g_flip.dsv->AddRef();
    g_flip.tdsv = last_tdsv(op);
    g_flip.nSwap = op.nSwap;
    for (int i = 0; i < op.nSwap; ++i)
    {
        g_flip.swap[i] = op.swap[i];
        g_flip.swap[i].twin = last_twin(op, i);     /* TEST 1341: the view left bound */
        if (g_flip.swap[i].orig)
            static_cast<IUnknown*>(g_flip.swap[i].orig)->AddRef();
        g_flip.alive[i] = true;
    }
    g_flip.active = true;
    g_stereoFlipActive = true;
    ++g_ppFlips;
}

/* Would this op's second eye use exactly the targets that are bound? */
bool flip_matches(const StereoOp& op)
{
    if (!g_flip.active || g_flip.omSerial != op.ppSerial || g_flip.tdsv != last_tdsv(op) ||
        op.nSwap > kFlipSwapMax)
        return false;
    return memcmp(g_flip.trtv, last_trtv(op), sizeof(g_flip.trtv)) == 0;
}

/* From "second eye of the previous draw" to "second eye of this one": usually
   nothing to do at all. The flip ends here - stereo_bind puts the engine's
   bindings back from the op itself. */
void flip_to_eye1(ID3D11DeviceContext* c, StereoOp& op)
{
    t_inDup = true;
    shadow_hold_begin();

    if (!g_flip.omFlipped)
        c->OMSetRenderTargets(kStereoOutSlots, last_trtv(op), last_tdsv(op));

    bool bound[kStereoSwapMax] = {};
    for (int i = 0; i < g_flip.nSwap; ++i)
    {
        if (!g_flip.alive[i])
            continue;
        const StereoSwap& f = g_flip.swap[i];
        int j = -1;
        for (int k = 0; k < op.nSwap && j < 0; ++k)
            if (op.swap[k].stage == f.stage && op.swap[k].isSrv == f.isSrv && op.swap[k].slot == f.slot)
                j = k;
        if (j >= 0 && last_twin(op, j) == f.twin)
            bound[j] = true;                    /* already what this op wants */
        else if (j < 0)
            flip_set_one(c, f, f.orig);         /* this op does not swap it: the engine's back */
    }
    for (int k = 0; k < op.nSwap; ++k)
        if (!bound[k])
            flip_set_one(c, op.swap[k], last_twin(op, k));

    shadow_hold_end(false);
    t_inDup = false;
    flip_release();
    ++g_ppEye1First;
}

/* A request for the engine's bindings arrived from another thread while the
   second eye was bound: put them back here, on the render thread. */
void pp_foreign_recover(ID3D11DeviceContext* c)
{
    ++g_ppForeign;
    static int logged = 0;
    if (logged < 10)
    {
        ++logged;
        BVR_WARN("Alternating eye order (TEST 1330): another thread (id %lu) asked for the engine's bindings "
                 "while the second eye was bound (from %p). Put back on the render thread; "
                 "alternating eye order stays on.",
                 static_cast<unsigned long>(g_flipForeignTid.load(std::memory_order_relaxed)),
                 g_flipForeignWho.load(std::memory_order_relaxed));
    }
    stereo_flip_flush(c);
    g_flipForeign.store(false, std::memory_order_relaxed);
}

} // namespace

void stereo_flip_flush(ID3D11DeviceContext* c)
{
    if (!g_flip.active)
        return;
    if (GetCurrentThreadId() != present_thread_id())
    {
        g_flipForeignWho.store(_ReturnAddress(), std::memory_order_relaxed);
        g_flipForeignTid.store(GetCurrentThreadId(), std::memory_order_relaxed);
        g_flipForeign.store(true, std::memory_order_relaxed);
        return;
    }
    if (c == nullptr)
        c = engine_context();
    if (c == nullptr)
        return;

    const bool was = t_inDup;
    t_inDup = true;
    shadow_hold_begin();
    if (g_flip.omFlipped)
        c->OMSetRenderTargets(kStereoOutSlots, g_flip.rtv, g_flip.dsv);
    for (int i = 0; i < g_flip.nSwap; ++i)
        if (g_flip.alive[i])
            flip_set_one(c, g_flip.swap[i], g_flip.swap[i].orig);
    shadow_hold_end(false);
    t_inDup = was;

    flip_release();
    ++g_ppFlush;
}

void stereo_flip_on_set(int stage, int isSrv, UINT start, UINT num)
{
    for (int i = 0; i < g_flip.nSwap; ++i)
    {
        const StereoSwap& f = g_flip.swap[i];
        if (g_flip.alive[i] && f.stage == stage && f.isSrv == isSrv && f.slot >= start &&
            f.slot - start < num)
            g_flip.alive[i] = false;
    }
}

bool stereo_flip_slot_alive(int stage, int isSrv, int slot)
{
    return g_flip.active && flip_alive(stage, isSrv, slot);
}

void stereo_flip_foreign()
{
    g_flipForeignWho.store(_ReturnAddress(), std::memory_order_relaxed);
    g_flipForeignTid.store(GetCurrentThreadId(), std::memory_order_relaxed);
    g_flipForeign.store(true, std::memory_order_relaxed);
}

/* The copy and the context disagreed too often while ping-pong was on. It is the
   newer and riskier half, so it goes first. */
bool stereo_pp_stop(const char* why)
{
    if (!pp_enabled())
        return false;
    g_ppOff = true;
    BVR_WARN("Alternating eye order (TEST 1330) stopped for this session: %s. The state shadow and the "
             "texture-bind savings stay on; the ordinary two-switch eye order is used from here on.",
             why ? why : "no reason given");
    return true;
}

namespace {

/* What a swapped texture needs later, kept beside op.swap[] - the cache entry
   itself can be evicted by a later lookup in the same operation. */
struct FastSrv
{
    FastSrvEntry* e;
    ViewInfo      info;
    bool          inStep;
};

} // namespace

__declspec(noinline)
static bool begin_op_fast(ID3D11DeviceContext* c, StereoOp& op, bool compute, ShadowState& S)
{
    const int64_t t0 = g_timeOps.load(std::memory_order_relaxed) ? qpc_now() : 0;
    ++f_ops;
    ++g_fastOps;

    static const int kDrawStages[5] = { 0, 1, 2, 3, 4 };
    static const int kCsStage[1] = { 5 };
    const int* stages = compute ? kCsStage : kDrawStages;
    const int nStages = compute ? 1 : 5;

    bool vd = false;
    bool refuse = false;
    bool mainCb = false;
    bool lightCb = false;
    uint32_t csUav = 0xFFu;
    uint32_t why = 0;

    /* The outputs first: the texture loop needs to know what is bound for
       output, because the runtime refuses to bind those for input. */
    shadow_outputs(c, S);
    OmCache& oc = g_om;
    if (oc.serial != S.omSerial)
        om_cache_build(c, S);

    const uint32_t gen = g_surfGen.load(std::memory_order_relaxed);
    FastSrv side[kStereoSwapMax];

    for (int si = 0; si < nStages; ++si)
    {
        const int st = stages[si];
        ID3D11DeviceChild* sh = S.shader[st];
        if (sh == nullptr)
            continue;

        const DeclCacheEntry& de = decl_cached(sh);
        const bool known = de.known;
        const ShaderDecl d = de.d;       /* a copy: a later stage may evict the entry */
        if (!known)
            g_cUnknownDecl.fetch_add(1, std::memory_order_relaxed);

        if (st == 5)
            csUav = d.uav;
        else if (st == 4 && known && d.uav != 0)
            refuse = true;        /* pixel-shader UAVs: measured absent; not handled */
        if ((d.flags & DECL_UAV_HIGH) != 0)
            refuse = true;

        /* constants: the declared slots (begin_op's range fetch looks at nothing else) */
        uint32_t cbm = d.cb;
        while (cbm != 0)
        {
            unsigned long slot;
            _BitScanForward(&slot, cbm);
            cbm &= cbm - 1;
            ID3D11Buffer* b = S.cb[st][slot];
            if (b == nullptr)
                continue;
            ID3D11Buffer* shadow = cb_shadow_live(b);
            if (shadow != nullptr && op.nSwap < kStereoSwapMax)
            {
                side[op.nSwap].e = nullptr;
                StereoSwap& s = op.swap[op.nSwap++];
                s.stage = static_cast<uint8_t>(st);
                s.isSrv = 0;
                s.slot = static_cast<uint8_t>(slot);
                s.pad = 0;
                b->AddRef();            /* as begin_op's Get: released by release_all */
                s.orig = b;
                s.twin = shadow;
                if (why == 0)
                    why = why_code(WHY_CB, st, static_cast<int>(slot));
                vd = true;
                mainCb = true;
                continue;
            }
            /* TEST 1341 (as begin_op, TEST 1263): postfxf with focus-view copies - a
               rider. View 1 keeps the engine's, focus views get theirs; it never
               makes the operation per-view by itself. */
            if (shadow == nullptr && quad_live() && cb_rider_live(b) && op.nSwap < kStereoSwapMax)
            {
                side[op.nSwap].e = nullptr;
                StereoSwap& s = op.swap[op.nSwap++];
                s.stage = static_cast<uint8_t>(st);
                s.isSrv = 0;
                s.slot = static_cast<uint8_t>(slot);
                s.pad = 1;
                b->AddRef();
                s.orig = b;
                s.twin = b;
                continue;
            }
            if (shadow != nullptr)
            {
                g_cSwapOverflow.fetch_add(1, std::memory_order_relaxed);
                refuse = true;
            }
            else if (cb_light_live(b))
                lightCb = true;
        }

        /* textures: the declared slots whose subresources differ between the eyes */
        if ((d.t[0] | d.t[1]) == 0)
            continue;

        /* Slots not known since an output binding changed: asked for now, in the
           shader's own fetch runs, once - not again until the next change. */
        if (((S.srvGet[st][0] & d.t[0]) | (S.srvGet[st][1] & d.t[1])) != 0)
        {
            for (int r = 0; r < d.srvRuns.count; ++r)
            {
                const int lo = d.srvRuns.runs[r].first, hi = d.srvRuns.runs[r].last;
                bool need = false;
                for (int slot = lo; slot <= hi && !need; ++slot)
                    need = slot_declared(d, slot) &&
                           ((S.srvGet[st][slot >> 6] >> (slot & 63)) & 1ull) != 0;
                if (need)
                    shadow_refresh_srvs(c, S, st, lo, hi);
            }
        }

        for (int w = 0; w < 2; ++w)
        {
            uint64_t bits = d.t[w];
            while (bits != 0)
            {
                unsigned long bi;
                _BitScanForward64(&bi, bits);
                bits &= bits - 1;
                const int slot = w * 64 + static_cast<int>(bi);
                const uint64_t bit = 1ull << bi;

                ID3D11ShaderResourceView* v = S.srv[st][slot];
                if (v == nullptr)
                {
                    S.srvChk[st][w] &= ~bit;        /* binding nothing is never refused */
                    continue;
                }

                FastSrvEntry* e = &fast_srv_slot(v);
                if (e->view != v)
                {
                    /* Not in the cache, so nothing of ours holds it. Ask the
                       context for this slot before touching the object: if the
                       copy were wrong here, this is where it gets put right. */
                    if (!g_flip.active)
                        shadow_refresh_srvs(c, S, st, slot, slot);
                    else if (flip_alive(st, 1, slot))
                    {
                        /* Swapped by the flip: the original is held there. */
                    }
                    else if ((S.srvChk[st][w] & bit) == 0 || !g_flip.omFlipped)
                    {
                        /* Not a swapped slot, and nothing about it depends on which
                           targets are bound: the context's answer is the engine's. */
                        shadow_no_flush(true);
                        shadow_refresh_srvs(c, S, st, slot, slot);
                        shadow_no_flush(false);
                    }
                    /* else: set by the engine while the TWIN targets were bound, so
                       the runtime accepted it and holds it - the pointer is live.
                       Whether the engine's own targets would refuse it is below. */
                    v = S.srv[st][slot];
                    if (v == nullptr)
                        continue;
                    e = fast_srv_fill(v);
                    if (e == nullptr)
                        continue;
                }
                else
                    ++g_fastSrvHit;

                if ((S.srvChk[st][w] & bit) != 0)
                {
                    /* Set since it was last known. The runtime refuses a view
                       whose resource is bound for output. */
                    if ((oc.bloom & bloom_bit(e->info.res)) != 0)
                    {
                        shadow_refresh_srvs(c, S, st, slot, slot);   /* undoes the flip first */
                        ID3D11ShaderResourceView* now = S.srv[st][slot];
                        if (now == nullptr)
                            continue;
                        if (now != v)
                        {
                            v = now;
                            e = fast_srv_fill(v);
                            if (e == nullptr)
                                continue;
                        }
                    }
                    S.srvChk[st][w] &= ~bit;
                }

                if (e->gen != gen)
                {
                    SurfState ss;
                    state_get_p(st_of(e->info), ss);
                    e->div = (ss.div & e->info.mask) != 0;
                    e->inStep = (e->info.mask & ~(ss.div | ss.sync)) == 0;
                    e->gen = gen;
                }
                if (!e->div)
                    continue;

                if (((d.shared[w] >> bi) & 1ull) != 0 && vt_reads_shared())
                {
                    ++f_vtShared;
                    continue;
                }
                if (op.nSwap < kStereoSwapMax)
                {
                    side[op.nSwap].e = e;
                    side[op.nSwap].info = e->info;
                    side[op.nSwap].inStep = e->inStep;
                    StereoSwap& s = op.swap[op.nSwap++];
                    s.stage = static_cast<uint8_t>(st);
                    s.isSrv = 1;
                    s.slot = static_cast<uint8_t>(slot);
                    s.pad = 0;
                    v->AddRef();            /* as begin_op's Get: released by release_all */
                    s.orig = v;
                    s.twin = nullptr;       /* found below, only if duplicating */
                    if (why == 0)
                        why = why_code(WHY_SRV, st, slot);
                    vd = true;
                }
                else
                {
                    g_cSwapOverflow.fetch_add(1, std::memory_order_relaxed);
                    refuse = true;
                }
            }
        }
    }

    /* outputs - held by the op, as begin_op's OMGet/CSGet would have */
    DsUse ds = { false, false };
    ViewInfo uavInfo[kStereoOutSlots] = {};
    if (compute)
    {
        shadow_cs_uavs(c, S);
        for (int i = 0; i < kStereoOutSlots; ++i)
        {
            ID3D11UnorderedAccessView* u = S.csUav[i];
            if (u != nullptr && ((csUav >> i) & 1u) == 0)
                u = nullptr;                /* bound but not declared: untouched */
            op.uav[i] = u;
            if (u == nullptr)
                continue;
            u->AddRef();
            if (view_info(u, 2, uavInfo[i]) && (div_vi(uavInfo[i]) & uavInfo[i].mask) != 0)
            {
                vd = true;                  /* read-write: reads the other eye's data */
                if (why == 0)
                    why = why_code(WHY_UAV, 5, i);
            }
        }
    }
    else
    {
        for (int i = 0; i < kStereoOutSlots; ++i)
            if ((op.rtv[i] = S.rtv[i]) != nullptr)
                op.rtv[i]->AddRef();
        if ((op.dsv = S.dsv) != nullptr)
            op.dsv->AddRef();

        if (oc.divGen != gen)
        {
            oc.rtvDiv = false;
            oc.rtvWhy = 0;
            for (int i = 0; i < kStereoOutSlots; ++i)
            {
                if (oc.rtvInfo[i].res != nullptr &&
                    (div_vi(oc.rtvInfo[i]) & oc.rtvInfo[i].mask) != 0)
                {
                    if (!oc.rtvDiv)
                        oc.rtvWhy = why_code(WHY_RTV, 4, i);
                    oc.rtvDiv = true;
                }
            }
            oc.dsvDiv = oc.dsvInfo.res != nullptr &&
                        (div_vi(oc.dsvInfo) & oc.dsvInfo.mask) != 0;
            oc.divGen = gen;
        }
        if (oc.rtvDiv)
        {
            vd = true;                      /* blending into, or partly over, a per-eye image */
            if (why == 0)
                why = oc.rtvWhy;
        }
        if (op.dsv != nullptr)
        {
            if (!oc.dssHave || oc.dssGen != S.genDss)
            {
                oc.ds = depth_use_state(S.dss);
                oc.dssGen = S.genDss;
                oc.dssHave = true;
            }
            ds = oc.ds;
            if (oc.dsvInfo.res != nullptr && (ds.read || ds.write) && oc.dsvDiv)
            {
                vd = true;                  /* depth-tested against a per-eye depth */
                if (why == 0)
                    why = why_code(WHY_DSV, 4, 0);
            }
        }
    }

    /* TEST 196: the GPU time of each pass, on a sampled frame (stereo_perf). */
    if (compute)
    {
        ID3D11Resource* first = nullptr;
        int count = 0;
        for (int i = 0; i < kStereoOutSlots; ++i)
        {
            if (uavInfo[i].res == nullptr)
                continue;
            if (first == nullptr)
                first = uavInfo[i].res;
            ++count;
        }
        stereo_perf_pass(c, first, 2, count);
    }
    else if (oc.first == nullptr && oc.dsvInfo.res != nullptr)
        stereo_perf_pass(c, oc.dsvInfo.res, 1, 0);
    else
        stereo_perf_pass(c, oc.first, 0, oc.count);

    const bool dsvOut = op.dsv != nullptr && ds.write;
    const bool dsvRes = !compute && op.dsv != nullptr && oc.dsvInfo.res != nullptr;

    /* A light-space pass is shared, whatever it samples (TEST 182) - see begin_op. */
    if (vd && lightCb && !mainCb && light_passes_shared())
    {
        ++f_lightShared;
        vd = false;
    }

    if (!vd)
    {
        if (compute)
        {
            for (int i = 0; i < kStereoOutSlots; ++i)
                if (uavInfo[i].res != nullptr)
                    mark_shared_write_p(st_of(uavInfo[i]), uavInfo[i].mask);
        }
        else if (oc.sharedGen != g_surfGen.load(std::memory_order_relaxed) ||
                 (dsvOut && dsvRes && !oc.sharedDsv))
        {
            for (int i = 0; i < kStereoOutSlots; ++i)
                if (oc.rtvInfo[i].res != nullptr)
                    mark_shared_write_p(st_of(oc.rtvInfo[i]), oc.rtvInfo[i].mask);
            if (dsvOut && dsvRes)
                mark_shared_write_p(st_of(oc.dsvInfo), oc.dsvInfo.mask);
            /* Whatever that moved, a second pass over the same targets moves
               nothing - until some surface state changes again. */
            oc.sharedGen = g_surfGen.load(std::memory_order_relaxed);
            oc.sharedDsv = dsvOut && dsvRes;
        }
        release_all(op);
        if (t0) g_tExamine.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
        return false;
    }

    ++f_tainted;
    {
        ID3D11Resource* key = nullptr;
        for (int i = 0; i < kStereoOutSlots && key == nullptr; ++i)
            key = compute ? uavInfo[i].res : oc.rtvInfo[i].res;
        if (key == nullptr && !compute)
            key = oc.dsvInfo.res;
        census_note(key, why);
    }

    /* What this operation writes, subresource by subresource. */
    struct Out { ID3D11Resource* r; uint64_t mask; SurfState* st; };
    Out outs[kStereoOutSlots * 2 + 1];
    int nOut = 0;
    for (int i = 0; i < kStereoOutSlots; ++i)
    {
        if (!compute && oc.rtvInfo[i].res != nullptr)
            outs[nOut++] = { oc.rtvInfo[i].res, oc.rtvInfo[i].mask, st_of(oc.rtvInfo[i]) };
        if (uavInfo[i].res != nullptr)
            outs[nOut++] = { uavInfo[i].res, uavInfo[i].mask, st_of(uavInfo[i]) };
    }
    if (dsvOut && dsvRes)
        outs[nOut++] = { oc.dsvInfo.res, oc.dsvInfo.mask, st_of(oc.dsvInfo) };

    if (refuse)
    {
        for (int i = 0; i < nOut; ++i)
            mark_shared_write_p(outs[i].st, outs[i].mask);
        g_cRefused.fetch_add(1, std::memory_order_relaxed);
        release_all(op);
        if (t0) g_tExamine.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
        return false;
    }

    /* Every subresource this writes must hold the right pixels before it runs. */
    bool needSync = false;
    if (compute || oc.syncGen != g_surfGen.load(std::memory_order_relaxed) ||
        (dsvOut && dsvRes && !oc.syncDsv))
    {
        for (int i = 0; i < nOut && !needSync; ++i)
        {
            SurfState s;
            state_get_p(outs[i].st, s);
            if ((outs[i].mask & ~(s.div | s.sync)) != 0)
                needSync = true;
        }
        if (!compute && !needSync)
        {
            oc.syncGen = g_surfGen.load(std::memory_order_relaxed);
            oc.syncDsv = dsvOut && dsvRes;
        }
    }

    /* A twin that is read must be whole (TEST 182). */
    struct Read { ID3D11Resource* r; uint64_t mask; };
    Read reads[kStereoSwapMax];
    int nRead = 0;
    for (int i = 0; i < op.nSwap; ++i)
    {
        if (!op.swap[i].isSrv || side[i].inStep)
            continue;
        reads[nRead++] = { side[i].info.res, side[i].info.mask };
        needSync = true;
    }

    if (needSync)
    {
        stereo_flip_flush(c);           /* the copies below rebind the engine's targets */
        t_inDup = true;
        shadow_hold_begin();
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
        /* A dispatch's restore rebinds only the declared UAV slots, so the
           compute outputs are read back next time. */
        shadow_hold_end(compute);
        t_inDup = false;
    }

    /* Twin views for everything the second pass binds - AddRef'd, as begin_op's.
       Any one missing means the second pass would write into the ORIGINAL, so
       the whole operation is refused rather than half done. The twin comes from
       a fresh view_info (begin_op's own per-frame cache, which remember_twin
       keeps current) - never from the copies held here. */
    auto twin_of = [](ID3D11View* v, int kind) -> ID3D11View* {
        ViewInfo cur;
        if (!view_info(v, kind, cur))
            memset(&cur, 0, sizeof(cur));
        return twin_from(cur, v, kind);
    };
    bool ok = true;
    for (int i = 0; i < kStereoOutSlots && ok; ++i)
    {
        if (op.rtv[i] != nullptr)
            ok = (op.trtv[i] = static_cast<ID3D11RenderTargetView*>(twin_of(op.rtv[i], 0))) != nullptr;
        if (ok && op.uav[i] != nullptr)
            ok = (op.tuav[i] = static_cast<ID3D11UnorderedAccessView*>(twin_of(op.uav[i], 2))) != nullptr;
    }
    if (ok && op.dsv != nullptr)
    {
        const bool dsvDiv = oc.dsvInfo.res != nullptr && (div_vi(oc.dsvInfo) & oc.dsvInfo.mask) != 0;
        if (dsvOut || dsvDiv)
            ok = (op.tdsv = static_cast<ID3D11DepthStencilView*>(twin_of(op.dsv, 1))) != nullptr;
        else
        {
            op.tdsv = op.dsv;           /* read-only and shared: the original serves */
            op.tdsv->AddRef();
        }
    }
    for (int i = 0; i < op.nSwap && ok; ++i)
    {
        StereoSwap& s = op.swap[i];
        if (s.isSrv)
            ok = (s.twin = twin_of(static_cast<ID3D11View*>(s.orig), 3)) != nullptr;
    }

    /* TEST 1341: views 2..N (quad views), each into its own twins - begin_op's
       TEST 1262 block. One missing refuses the whole operation. */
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
                ok = (m.trtv[i] = static_cast<ID3D11RenderTargetView*>(twin_of(op.rtv[i], 0))) != nullptr;
            if (ok && op.uav[i] != nullptr)
                ok = (m.tuav[i] = static_cast<ID3D11UnorderedAccessView*>(twin_of(op.uav[i], 2))) != nullptr;
        }
        if (ok && op.dsv != nullptr)
        {
            if (op.tdsv == op.dsv)
            {
                m.tdsv = op.dsv;
                m.tdsv->AddRef();
            }
            else
                ok = (m.tdsv = static_cast<ID3D11DepthStencilView*>(twin_of(op.dsv, 1))) != nullptr;
        }
        for (int i = 0; i < op.nSwap && ok; ++i)
        {
            StereoSwap& s = op.swap[i];
            if (s.isSrv)
                ok = (m.twin[i] = twin_of(static_cast<ID3D11View*>(s.orig), 3)) != nullptr;
            else if (s.pad & 1)
                ok = (m.twin[i] = g_vdef[v].zoom ? cb_rider_shadow(static_cast<ID3D11Buffer*>(s.orig))
                                                 : s.orig) != nullptr;
            else
                ok = (m.twin[i] = cb_shadow_live(static_cast<ID3D11Buffer*>(s.orig))) != nullptr;
        }
    }

    if (!ok)
    {
        for (int i = 0; i < nOut; ++i)
            mark_shared_write_p(outs[i].st, outs[i].mask);
        g_cRefused.fetch_add(1, std::memory_order_relaxed);
        release_all(op);
        if (t0) g_tExamine.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
        return false;
    }

    if (compute || oc.markGen != g_surfGen.load(std::memory_order_relaxed) ||
        (dsvOut && dsvRes && !oc.markDsv))
    {
        for (int i = 0; i < nOut; ++i)
            mark_div_p(outs[i].st != nullptr ? outs[i].st : surf_of(outs[i].r, true), outs[i].mask);
        if (!compute)
        {
            oc.markGen = g_surfGen.load(std::memory_order_relaxed);
            oc.markDsv = dsvOut && dsvRes;
        }
    }

    op.duplicate = true;
    ++g_fastDup;
    /* TEST 1341: begin_op's quad flags - from the copy, not the context. */
    op.tiny = quad_live() && op.dsv == nullptr &&
              (compute ? all_tiny(reinterpret_cast<ID3D11View* const*>(op.uav), kStereoOutSlots)
                       : all_tiny(reinterpret_cast<ID3D11View* const*>(op.rtv), kStereoOutSlots));
    op.shaft = quad_live() && !compute ? shaft_of_ps(S.shader[4]) : 0;
    if (!compute && mask_enabled())
        mask_apply(c, op);
    if (t0) g_tExamine.fetch_add(static_cast<uint64_t>(qpc_now() - t0), std::memory_order_relaxed);
    return true;
}

/* An access violation inside the shadow path means its copy pointed at an object
   that is gone. That must never take the game down: the module is switched off
   and this operation is decided again by begin_op. */
static int fast_fault_filter(unsigned long code)
{
    return code == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH;
}

__declspec(noinline)
static bool begin_op_fast_guarded(ID3D11DeviceContext* c, StereoOp& op, bool compute,
                                  ShadowState& S, bool* faulted)
{
    __try
    {
        return begin_op_fast(c, op, compute, S);
    }
    __except (fast_fault_filter(GetExceptionCode()))
    {
        *faulted = true;
        return false;
    }
}

static void fast_frame_report()
{
    if (g_frame % 1200 != 0 || !perf_shadow())
        return;
    BVR_INFO("Perf port (TEST 1330): in the last 1200 frames %llu op(s) decided from the state "
             "shadow (%llu re-issued), %llu by begin_op with the shadow kept in step (grouping or "
             "quad views on), %llu fallback(s); texture views %llu hit / %llu miss. Alternating eye order %s: "
             "%llu draw(s) left the second eye bound, %llu drew the second eye first, %llu time(s) "
             "the engine's bindings were put back for something else, %llu recovery(ies) after a "
             "request from another thread. Draw detours entered nested and passed straight on: %llu.",
             static_cast<unsigned long long>(g_fastOps),
             static_cast<unsigned long long>(g_fastDup),
             static_cast<unsigned long long>(g_fastGetPath),
             static_cast<unsigned long long>(g_fastFallback),
             static_cast<unsigned long long>(g_fastSrvHit),
             static_cast<unsigned long long>(g_fastSrvMiss),
             !perf_pingpong() ? "off (stereo_alternate_eyes = 0)"
                              : mask_enabled() ? "off (stereo_fov_mask is on)"
                              : (pp_enabled() ? "on" : "stopped"),
             static_cast<unsigned long long>(g_ppFlips),
             static_cast<unsigned long long>(g_ppEye1First),
             static_cast<unsigned long long>(g_ppFlush),
             static_cast<unsigned long long>(g_ppForeign),
             static_cast<unsigned long long>(g_cDrawNested.exchange(0, std::memory_order_relaxed)));
    g_fastOps = g_fastDup = g_fastFallback = g_fastGetPath = 0;
    g_fastSrvHit = g_fastSrvMiss = 0;
    g_ppFlips = g_ppEye1First = g_ppFlush = g_ppForeign = 0;
}

/* Per frame, from stereo_frame_boundary: everything held for one frame goes. */
static void fast_frame_boundary()
{
    decl_cache_flush();
    fast_srv_flush();
    om_cache_reset();
    g_surfGen.fetch_add(1, std::memory_order_relaxed);
}

static bool eye_viewport_shadow(ID3D11DeviceContext* c, ShadowState& S, D3D11_VIEWPORT& vp)
{
    shadow_viewport(c, S);
    vp = S.vp;
    const float aspect = g_maskEyeAspect.load(std::memory_order_relaxed);
    if (S.vpCount == 0 || vp.Width < 256.0f || vp.Height < 64.0f || !(aspect > 0.0f) ||
        fabsf(vp.Width / vp.Height - aspect) > 0.02f * aspect)
        return false;
    auto is = [&](uint32_t w, uint32_t h) {
        return w != 0 && fabsf(vp.Width - w) <= 2.0f && fabsf(vp.Height - h) <= 2.0f;
    };
    return is(g_maskRenderW.load(std::memory_order_relaxed), g_maskRenderH.load(std::memory_order_relaxed)) ||
           is(g_maskOutW.load(std::memory_order_relaxed), g_maskOutH.load(std::memory_order_relaxed));
}

/* Picks the path. *shadowOut is the copy when the shadow path decided. */
static bool begin_op_any(ID3D11DeviceContext* c, StereoOp& op, bool compute, ShadowState** shadowOut)
{
    *shadowOut = nullptr;
    if (g_flipForeign.load(std::memory_order_relaxed))
        pp_foreign_recover(c);

    /* The copy decides only where begin_op has nothing of its own to do: no
       grouping recorder to stash for. TEST 1341: with extra views (quad) only the
       direct draws ping-pong may take - dispatches (the AO and exposure variants)
       and indirect draws stay begin_op's. VRS on quad's outer views (quad_vrs)
       is per view, which a reversed draw would get wrong: no ping-pong then. */
    const bool fastOk = !group_live() &&
                        (g_viewCount == 1 ||
                         (t_ppCall && !compute && pp_enabled() && !(vrs_preset() > 0 && quad_vrs())));
    const bool wantPp = t_ppCall && !compute && c != nullptr && fastOk && pp_enabled() &&
                        g_active.load(std::memory_order_relaxed) && !ignored() && shadow_usable() &&
                        !frame_map_capturing();
    if (g_flip.active && !wantPp)
        stereo_flip_flush(c);
    if (!g_active.load(std::memory_order_relaxed) || c == nullptr || ignored() || !shadow_usable())
        return begin_op(c, op, compute);

    ShadowState* S = shadow_for(c);
    if (S == nullptr)
    {
        ++g_fastFallback;
        stereo_flip_flush(c);
        return begin_op(c, op, compute);
    }

    /* Checked against the context: densely for the first seconds of a session,
       one in perf_shadow_verify after that. */
    const uint32_t every = shadow_verify_every();
    if (every != 0)
    {
        static uint32_t tick = 0;
        if (g_fastVerifyAllUntil == 0)
            g_fastVerifyAllUntil = g_frame + 240;
        const uint32_t n = g_frame < g_fastVerifyAllUntil ? (every < 16 ? every : 16) : every;
        if (++tick >= n)
        {
            tick = 0;
            /* The check compares the copy with the ENGINE's bindings: a flip goes
               back first, here and plainly. */
            const bool flipWas = g_flip.active;
            const bool ppWas = pp_enabled();
            if (flipWas)
                stereo_flip_flush(c);
            if (!shadow_verify(c, *S, compute))
            {
                static int logged = 0;
                if (logged < 10)
                {
                    ++logged;
                    BVR_WARN("State shadow (TEST 1330) check failed on a %s in frame %llu: "
                             "alternating eye order %s, the second eye %s before the check.",
                             compute ? "dispatch" : "draw",
                             static_cast<unsigned long long>(g_frame),
                             ppWas ? "on" : "off",
                             flipWas ? "was left bound and was put back first"
                                     : "was not left bound");
                }
                ++g_fastFallback;
                stereo_flip_flush(c);
                return begin_op(c, op, compute);    /* the copy is re-read before its next use */
            }
        }
    }

    if (!fastOk)
    {
        ++g_fastGetPath;
        return begin_op(c, op, compute);
    }

    op.masked = false;
    op.maskRs = nullptr;
    op.duplicate = false;
    op.tiny = false;
    op.shaft = 0;
    op.terrain = 0;   /* TEST 1352: compute is begin_op's */
    op.fast = true;
    op.compute = compute;
    op.nSwap = 0;
    op.nMore = 0;
    memset(op.rtv, 0, sizeof(op.rtv));
    op.dsv = nullptr;
    memset(op.uav, 0, sizeof(op.uav));
    memset(op.trtv, 0, sizeof(op.trtv));
    op.tdsv = nullptr;
    memset(op.tuav, 0, sizeof(op.tuav));

    bool faulted = false;
    const bool dup = begin_op_fast_guarded(c, op, compute, *S, &faulted);
    if (faulted)
    {
        if (!g_fastFaultLogged)
        {
            g_fastFaultLogged = true;
            BVR_ERR("State shadow (TEST 1330): access violation while deciding an operation - "
                    "the copy pointed at an object that no longer exists. Caught; the module is "
                    "off for the rest of the session and begin_op takes over.");
        }
        shadow_disable("an access violation inside the shadow path was caught");
        /* Whatever was half done is abandoned: references held by this op are
           leaked rather than risk releasing something that is gone. */
        t_inDup = false;
        shadow_hold_reset();
        g_ppOff = true;
        stereo_flip_flush(c);
        ++g_fastFallback;
        op.fast = false;
        return begin_op(c, op, compute);
    }
    *shadowOut = S;

    if (!dup || !wantPp || op.tiny || op.shaft != 0)   /* TEST 1341: focus views copy or skip those */
    {
        stereo_flip_flush(c);       /* the engine's draw needs the engine's bindings */
        return dup;
    }

    op.pp = true;
    op.ppSerial = S->omSerial;
    if (g_flip.active)
    {
        if (flip_matches(op))
        {
            flip_to_eye1(c, op);
            op.eye1First = true;
        }
        else
            stereo_flip_flush(c);
    }
    return dup;
}
