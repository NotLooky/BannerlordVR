#include "quad_compose.h"

#include "bvr_config.h"
#include "bvr_log.h"
#include "ngx_hook.h"
#include "stereo_dup.h"

#include <d3dcompiler.h>
#include <cstring>
#include <initializer_list>

namespace bvr {
namespace {

/* One quad over the box (in the eye image's NDC), sampling the focus image
   across it; alpha falls to 0 over the feather at the box edge. */
const char kComposeHlsl[] = R"HLSL(
cbuffer P : register(b0) { float4 box; float4 misc; float4 inset; float4 warp; float4 fill; };   /* box: x0 y0 x1 y1 NDC; misc.x feather, .y outline px, .zw 1/size; inset.x = uv margin left unshown (TEST 1330); warp: map w h, dir (TEST 1370); fill: gap search, blend max, run reach (TEST 1372) */
Texture2D    Focus : register(t0);
Texture2D<uint> Map : register(t1);   /* TEST 1372: per source-colour pixel column of the other eye, the nearest claim: (16 x shift + 1) << 12 | source column; 0 none */
SamplerState Lin   : register(s0);
struct VO { float4 pos : SV_Position; float2 uv : TEXCOORD0; float2 r : TEXCOORD1; };
VO vs(uint id : SV_VertexID)
{
    /* triangle strip, clockwise: TL TR BL BR */
    float2 c = float2((id & 1) ? 1 : 0, (id & 2) ? 1 : 0);
    VO o;
    o.pos = float4(lerp(box.x, box.z, c.x), lerp(box.w, box.y, c.y), 0, 1);
    o.uv = inset.x + c * (1 - 2 * inset.x);
    o.r = c;
    return o;
}
float4 ps(VO i) : SV_Target
{
    float4 col = Focus.Sample(Lin, i.uv);
    float2 e = min(i.r, 1 - i.r);
    /* TEST 1331: smoothstep per axis, multiplied - no kink where the fade starts
       (a linear ramp's corner shows as a line) and rounded corners, not diagonals. */
    float2 f = saturate(e / max(misc.x, 1e-4));
    f = f * f * (3 - 2 * f);
    float a = f.x * f.y;
    if (misc.y > 0)
    {
        float2 px = e / misc.zw;
        if (min(px.x, px.y) < misc.y) return float4(1, 0.1, 0.1, 1);
    }
    return float4(col.rgb, a);
}
/* TEST 1311: the outer stretch, Catmull-Rom in 5 bilinear taps (misc.zw = 1/src
   size). Bilinear over 2.5x smeared grass flat; this keeps it crisp. */
float3 cubic(float2 uv)
{
    float2 p = uv / misc.zw;
    float2 t1 = floor(p - 0.5) + 0.5;
    float2 f = p - t1;
    float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    float2 w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2;
    float2 t0 = (t1 - 1) * misc.zw;
    float2 t3 = (t1 + 2) * misc.zw;
    float2 t12 = (t1 + w2 / w12) * misc.zw;
    float3 c = Focus.SampleLevel(Lin, float2(t12.x, t0.y), 0).rgb * (w12.x * w0.y)
             + Focus.SampleLevel(Lin, float2(t0.x, t12.y), 0).rgb * (w0.x * w12.y)
             + Focus.SampleLevel(Lin, t12, 0).rgb * (w12.x * w12.y)
             + Focus.SampleLevel(Lin, float2(t3.x, t12.y), 0).rgb * (w3.x * w12.y)
             + Focus.SampleLevel(Lin, float2(t12.x, t3.y), 0).rgb * (w12.x * w3.y);
    float w = w12.x * w0.y + w0.x * w12.y + w12.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return max(c / w, 0);
}
float4 ps_cubic(VO i) : SV_Target
{
    return float4(cubic(i.uv), 1);
}
/* TEST 1370/1372: the other eye's outer from the engine eye's image - DR's warp
   (depth_reproject.cpp gather, its no-previous-frame path) at the source
   colour's resolution. Positions are continuous: column i spans [i, i+1).
   A claimed column samples where its claim says (sub-pixel, held within a
   column of the claimer). A hole - what the engine eye never saw - searches
   each side on its own: a narrow one (a crack, or the gap a far edge opens) is
   interpolated between both sides; a wide one takes the BACKGROUND side
   (smaller shift) and lays the band of background beyond it across the hole
   in its own order (DR's dr_fill_invert 1): never the object in front, no
   mirror image, no repeated column. */
float  unpack_d(uint v) { return (float)((v >> 12) - 1u) / 16.0; }
int    unpack_s(uint v) { return (int)(v & 4095u); }
float4 ps_warp(VO i) : SV_Target
{
    const int2 n = int2(warp.xy);
    const float fx = i.uv.x * warp.x;
    const int2 t = clamp(int2(i.uv * warp.xy), int2(0, 0), n - 1);
    const uint v = Map.Load(int3(t, 0));
    float src;
    if (v != 0)
    {
        const float c = unpack_s(v) + 0.5;
        src = clamp(fx + warp.z * unpack_d(v), c - 1.0, c + 1.0);
    }
    else
    {
        uint L = 0, R = 0;
        int kl = 0, kr = 0;
        bool doneL = false, doneR = false;
        [loop] for (int k = 1; k <= (int)fill.x && !(doneL && doneR); ++k)
        {
            if (!doneR)
            {
                if (t.x + k >= n.x) doneR = true;
                else { const uint a = Map.Load(int3(t.x + k, t.y, 0)); if (a != 0) { R = a; kr = k; doneR = true; } }
            }
            if (!doneL)
            {
                if (t.x - k < 0) doneL = true;
                else { const uint b = Map.Load(int3(t.x - k, t.y, 0)); if (b != 0) { L = b; kl = k; doneL = true; } }
            }
        }
        /* a neighbour's true source, sub-pixel, held to its claim */
        const float sl = L ? clamp((t.x - kl) + 0.5 + warp.z * unpack_d(L), unpack_s(L) - 0.5, unpack_s(L) + 1.5) : 0;
        const float sr = R ? clamp((t.x + kr) + 0.5 + warp.z * unpack_d(R), unpack_s(R) - 0.5, unpack_s(R) + 1.5) : 0;
        if (L && R && kl + kr - 1 <= (int)fill.y)
        {
            const float w = (float)kl / (float)(kl + kr);
            return float4(lerp(cubic(float2(sl / warp.x, i.uv.y)), cubic(float2(sr / warp.x, i.uv.y)), w), 1);
        }
        if (!L && !R)
            src = fx;
        else
        {
            const bool useR = R && (!L || unpack_d(R) <= unpack_d(L));   /* the background side */
            const int k = useR ? kr : kl;
            int run = (L && R) ? kl + kr - 1 : (int)fill.z;
            run = max(run, 1);
            const int off = run - 1 - ((k - 1) % run);
            src = useR ? sr + off : sl - off;
        }
    }
    return float4(cubic(float2(src / warp.x, i.uv.y)), 1);
}
)HLSL";

/* TEST 1372: DR's scatter (depth_reproject.cpp) for the other eye. Per source
   colour column: its shift from depth - interpolated between the two depth
   texels on a surface, the colour choosing between them across a silhouette,
   the depth de-jittered by DLSS's own offset - and the span to where the next
   column lands claimed (a stretched surface), or one column when that span is
   a depth step (a hole opens there). The nearest claim wins. */
const char kSplatHlsl[] = R"HLSL(
cbuffer W : register(b0) { float4 a; float4 b; float4 c; float4 e; };
/* a: colour w h, shift at 1 unit (colour px), dir   b: linY linZ, depth w h
   c: max span, span fraction, span free, depth edge   e: jitter x (depth texels), colour pick, max shift */
Texture2D<float>  Z   : register(t0);
Texture2D<float4> Col : register(t1);
RWTexture2D<uint> M   : register(u0);

float shift_at(int x, int y)
{
    const float d = Z.Load(int3(clamp(x, 0, (int)b.z - 1), y, 0));
    const float z = b.y / (d + b.x);
    return (z > 1e-4 && z < 1e30) ? min(a.z / z, e.z) : 0.0;
}

float shift(float px, int y)   /* px: a colour column, continuous */
{
    const float dxf = px * (b.z / a.x) - 0.5 + e.x;
    const int dy = clamp((int)((y + 0.5) * (b.w / a.y)), 0, (int)b.w - 1);
    const float base = floor(dxf);
    const float t = saturate(dxf - base);
    const float da = shift_at((int)base, dy), db = shift_at((int)base + 1, dy);
    const float edge = max(c.w, c.y * max(0.0, max(da, db) - c.z));
    if (abs(da - db) <= edge)
        return lerp(da, db, t);
    if (e.y > 0.5)
    {
        const int xi = clamp((int)px, 0, (int)a.x - 1);
        const int xa = clamp((int)((base + 0.5) * (a.x / b.z)), 0, (int)a.x - 1);
        const int xb = clamp((int)((base + 1.5) * (a.x / b.z)), 0, (int)a.x - 1);
        const float3 me = Col.Load(int3(xi, y, 0)).rgb;
        const float na = dot(abs(me - Col.Load(int3(xa, y, 0)).rgb), 1.0);
        const float nb = dot(abs(me - Col.Load(int3(xb, y, 0)).rgb), 1.0);
        if (abs(na - nb) > 0.03)
            return na < nb ? da : db;
    }
    return t < 0.5 ? da : db;
}

[numthreads(8, 8, 1)]
void cs(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)a.x || id.y >= (uint)a.y) return;
    const int sx = (int)id.x, y = (int)id.y;
    const float d0 = shift(sx + 0.5, y);
    const float d1 = shift(sx + 1.5, y);
    const float f0 = sx + 0.5 - a.w * d0;
    const float f1 = sx + 1.5 - a.w * d1;
    float lo = min(f0, f1), hi = max(f0, f1);
    const float limit = max(c.x, c.y * max(0.0, d0 - c.z));
    if (hi - lo > limit) { lo = f0; hi = f0; }
    const uint key = (((uint)(d0 * 16.0) + 1u) << 12) | (uint)sx;
    const int x0 = (int)floor(lo);
    const int x1 = min((int)floor(hi), x0 + (int)limit);
    for (int x = x0; x <= x1; ++x)
        if (x >= 0 && x < (int)a.x)
            InterlockedMax(M[int2(x, y)], key);
}
)HLSL";

struct Params { float box[4]; float misc[4]; float inset[4]; float warp[4]; float fill[4]; };

ID3D11VertexShader* g_vs = nullptr;
ID3D11PixelShader*  g_ps = nullptr;
ID3D11PixelShader*  g_psCubic = nullptr;   /* TEST 1311 */
ID3D11PixelShader*  g_psWarp = nullptr;    /* TEST 1370 */
ID3D11Buffer*       g_cb = nullptr;
ID3D11SamplerState* g_smp = nullptr;
ID3D11BlendState*   g_blend = nullptr;
ID3D11RasterizerState* g_rs = nullptr;
bool                g_failed = false;
bool                g_logged = false;

/* Views made on first use and kept on the texture, so they die with it. */
const GUID kComposeSrv = { 0x5a61b2c4, 0x7d38, 0x4e19, { 0x9f, 0x0a, 0x3b, 0x6c, 0x8d, 0x21, 0xe4, 0x57 } };
const GUID kComposeRtv = { 0x5a61b2c5, 0x7d38, 0x4e19, { 0x9f, 0x0a, 0x3b, 0x6c, 0x8d, 0x21, 0xe4, 0x57 } };

bool ensure(ID3D11Device* dev)
{
    if (g_vs != nullptr)
        return true;
    if (g_failed)
        return false;
    ID3DBlob* vsb = nullptr;
    ID3DBlob* psb = nullptr;
    ID3DBlob* err = nullptr;
    bool ok = SUCCEEDED(D3DCompile(kComposeHlsl, strlen(kComposeHlsl), "bvr_quad_compose", nullptr,
                                   nullptr, "vs", "vs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &vsb, &err));
    if (err) { if (!ok) BVR_ERR("Quad compose: VS: %s", static_cast<const char*>(err->GetBufferPointer())); err->Release(); err = nullptr; }
    ok = ok && SUCCEEDED(D3DCompile(kComposeHlsl, strlen(kComposeHlsl), "bvr_quad_compose", nullptr,
                                    nullptr, "ps", "ps_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &psb, &err));
    if (err) { if (!ok) BVR_ERR("Quad compose: PS: %s", static_cast<const char*>(err->GetBufferPointer())); err->Release(); err = nullptr; }
    ok = ok && SUCCEEDED(dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), nullptr, &g_vs));
    ok = ok && SUCCEEDED(dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), nullptr, &g_ps));
    if (vsb) vsb->Release();
    if (psb) psb->Release();
    psb = nullptr;
    /* TEST 1311: optional - without it the stretch stays bilinear */
    if (ok && SUCCEEDED(D3DCompile(kComposeHlsl, strlen(kComposeHlsl), "bvr_quad_compose", nullptr,
                                   nullptr, "ps_cubic", "ps_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &psb, &err)))
        dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), nullptr, &g_psCubic);
    else if (ok && err)
        BVR_WARN("Quad compose: cubic PS: %s", static_cast<const char*>(err->GetBufferPointer()));
    if (err) err->Release();
    if (psb) psb->Release();
    psb = nullptr;
    err = nullptr;
    /* TEST 1370: optional - without it the other eye's outer is rendered */
    if (ok && SUCCEEDED(D3DCompile(kComposeHlsl, strlen(kComposeHlsl), "bvr_quad_compose", nullptr,
                                   nullptr, "ps_warp", "ps_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &psb, &err)))
        dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), nullptr, &g_psWarp);
    else if (ok && err)
        BVR_WARN("Quad views (TEST 1370): warp PS: %s", static_cast<const char*>(err->GetBufferPointer()));
    if (err) err->Release();
    if (psb) psb->Release();

    D3D11_BUFFER_DESC bd = {};
    bd.ByteWidth = sizeof(Params);
    bd.Usage = D3D11_USAGE_DYNAMIC;
    bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    ok = ok && SUCCEEDED(dev->CreateBuffer(&bd, nullptr, &g_cb));

    D3D11_SAMPLER_DESC sd = {};
    sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sd.MaxLOD = D3D11_FLOAT32_MAX;
    ok = ok && SUCCEEDED(dev->CreateSamplerState(&sd, &g_smp));

    D3D11_BLEND_DESC bl = {};
    bl.RenderTarget[0].BlendEnable = TRUE;
    bl.RenderTarget[0].SrcBlend = D3D11_BLEND_SRC_ALPHA;
    bl.RenderTarget[0].DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
    bl.RenderTarget[0].BlendOp = D3D11_BLEND_OP_ADD;
    bl.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ZERO;
    bl.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_ONE;
    bl.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD;
    bl.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    ok = ok && SUCCEEDED(dev->CreateBlendState(&bl, &g_blend));

    D3D11_RASTERIZER_DESC rd = {};
    rd.FillMode = D3D11_FILL_SOLID;
    rd.CullMode = D3D11_CULL_NONE;
    rd.DepthClipEnable = TRUE;
    ok = ok && SUCCEEDED(dev->CreateRasterizerState(&rd, &g_rs));

    if (!ok)
    {
        g_failed = true;
        quad_compose_release();
        BVR_ERR("Quad compose: could not build its shaders or states - the focus views are "
                "rendered but not shown.");
    }
    return ok;
}

bool typeless(DXGI_FORMAT f)
{
    switch (f)
    {
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: case DXGI_FORMAT_B8G8R8A8_TYPELESS:
    case DXGI_FORMAT_B8G8R8X8_TYPELESS: case DXGI_FORMAT_R10G10B10A2_TYPELESS:
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: case DXGI_FORMAT_R32G32B32A32_TYPELESS:
        return true;
    default:
        return false;
    }
}

template <typename V>
V* cached_view(ID3D11Texture2D* t, const GUID& g)
{
    IUnknown* u = nullptr;
    UINT size = sizeof(u);
    if (SUCCEEDED(t->GetPrivateData(g, &size, &u)) && u != nullptr)
    {
        u->Release();          /* the texture keeps it */
        return reinterpret_cast<V*>(u);
    }
    return nullptr;
}

/* The views of a texture this file draws from and into, made once and kept on
   the texture. A typeless stage takes the other side's format. */
bool views_for(ID3D11Device* dev, ID3D11Texture2D* src, ID3D11Texture2D* dst,
               ID3D11ShaderResourceView** srvOut, ID3D11RenderTargetView** rtvOut)
{
    D3D11_TEXTURE2D_DESC sd = {}, dd = {};
    src->GetDesc(&sd);
    dst->GetDesc(&dd);
    ID3D11ShaderResourceView* srv = cached_view<ID3D11ShaderResourceView>(src, kComposeSrv);
    if (srv == nullptr && SUCCEEDED(dev->CreateShaderResourceView(src, nullptr, &srv)) && srv)
    {
        src->SetPrivateDataInterface(kComposeSrv, srv);
        srv->Release();
    }
    ID3D11RenderTargetView* rtv = cached_view<ID3D11RenderTargetView>(dst, kComposeRtv);
    if (rtv == nullptr)
    {
        D3D11_RENDER_TARGET_VIEW_DESC rd = {};
        rd.Format = typeless(dd.Format) ? sd.Format : dd.Format;
        rd.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
        if (SUCCEEDED(dev->CreateRenderTargetView(dst, &rd, &rtv)) && rtv)
        {
            dst->SetPrivateDataInterface(kComposeRtv, rtv);
            rtv->Release();
        }
    }
    *srvOut = srv;
    *rtvOut = rtv;
    if (srv == nullptr || rtv == nullptr)
    {
        if (!g_logged)
        {
            g_logged = true;
            BVR_WARN("Quad compose: no view of the source (format %d) or of the destination "
                     "(format %d) - nothing drawn.", static_cast<int>(sd.Format),
                     static_cast<int>(dd.Format));
        }
        return false;
    }
    return true;
}

/* One quad over p.box of dst, sampling src across it; blend = feathered. */
void draw_into(ID3D11DeviceContext* ctx, ID3D11ShaderResourceView* srv, ID3D11RenderTargetView* rtv,
               const D3D11_TEXTURE2D_DESC& dd, const Params& p, bool blend,
               ID3D11PixelShader* ps = nullptr, ID3D11ShaderResourceView* srv1 = nullptr)
{
    D3D11_MAPPED_SUBRESOURCE m = {};
    if (FAILED(ctx->Map(g_cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &m)))
        return;
    memcpy(m.pData, &p, sizeof(p));
    ctx->Unmap(g_cb, 0);

    /* Saved and put back: this is the engine's immediate context. */
    ID3D11RenderTargetView* oRtv[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT] = {};
    ID3D11DepthStencilView* oDsv = nullptr;
    ctx->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, oRtv, &oDsv);
    ID3D11BlendState* oBs = nullptr;
    FLOAT oBf[4] = {};
    UINT oMask = 0;
    ctx->OMGetBlendState(&oBs, oBf, &oMask);
    ID3D11DepthStencilState* oDss = nullptr;
    UINT oRef = 0;
    ctx->OMGetDepthStencilState(&oDss, &oRef);
    ID3D11RasterizerState* oRs = nullptr;
    ctx->RSGetState(&oRs);
    UINT nVp = D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;
    D3D11_VIEWPORT oVp[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE] = {};
    ctx->RSGetViewports(&nVp, oVp);
    ID3D11InputLayout* oIl = nullptr;
    ctx->IAGetInputLayout(&oIl);
    D3D11_PRIMITIVE_TOPOLOGY oTopo = D3D11_PRIMITIVE_TOPOLOGY_UNDEFINED;
    ctx->IAGetPrimitiveTopology(&oTopo);
    ID3D11VertexShader* oVs = nullptr;
    ID3D11PixelShader* oPs = nullptr;
    ID3D11GeometryShader* oGs = nullptr;
    ID3D11HullShader* oHs = nullptr;
    ID3D11DomainShader* oDs = nullptr;
    ctx->VSGetShader(&oVs, nullptr, nullptr);
    ctx->PSGetShader(&oPs, nullptr, nullptr);
    ctx->GSGetShader(&oGs, nullptr, nullptr);
    ctx->HSGetShader(&oHs, nullptr, nullptr);
    ctx->DSGetShader(&oDs, nullptr, nullptr);
    ID3D11ShaderResourceView* oSrv = nullptr;
    ID3D11ShaderResourceView* oSrv1 = nullptr;
    ctx->PSGetShaderResources(0, 1, &oSrv);
    if (srv1) ctx->PSGetShaderResources(1, 1, &oSrv1);
    ID3D11SamplerState* oSmp = nullptr;
    ctx->PSGetSamplers(0, 1, &oSmp);
    ID3D11Buffer* oVsCb = nullptr;
    ID3D11Buffer* oPsCb = nullptr;
    ctx->VSGetConstantBuffers(0, 1, &oVsCb);
    ctx->PSGetConstantBuffers(0, 1, &oPsCb);

    {
        StereoIgnore ignore;          /* ours: never tracked or duplicated */
        D3D11_VIEWPORT vp = { 0.0f, 0.0f, static_cast<float>(dd.Width), static_cast<float>(dd.Height), 0.0f, 1.0f };
        ctx->OMSetRenderTargets(1, &rtv, nullptr);
        ctx->OMSetBlendState(blend ? g_blend : nullptr, nullptr, 0xFFFFFFFFu);
        ctx->OMSetDepthStencilState(nullptr, 0);
        ctx->RSSetState(g_rs);
        ctx->RSSetViewports(1, &vp);
        ctx->IASetInputLayout(nullptr);
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        ctx->VSSetShader(g_vs, nullptr, 0);
        ctx->PSSetShader(ps != nullptr ? ps : g_ps, nullptr, 0);
        ctx->GSSetShader(nullptr, nullptr, 0);
        ctx->HSSetShader(nullptr, nullptr, 0);
        ctx->DSSetShader(nullptr, nullptr, 0);
        ctx->VSSetConstantBuffers(0, 1, &g_cb);
        ctx->PSSetConstantBuffers(0, 1, &g_cb);
        ctx->PSSetShaderResources(0, 1, &srv);
        if (srv1) ctx->PSSetShaderResources(1, 1, &srv1);
        ctx->PSSetSamplers(0, 1, &g_smp);
        ctx->Draw(4, 0);
        ID3D11ShaderResourceView* none = nullptr;
        ctx->PSSetShaderResources(0, 1, &none);
        if (srv1) ctx->PSSetShaderResources(1, 1, &none);
    }

    ctx->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, oRtv, oDsv);
    ctx->OMSetBlendState(oBs, oBf, oMask);
    ctx->OMSetDepthStencilState(oDss, oRef);
    ctx->RSSetState(oRs);
    ctx->RSSetViewports(nVp, oVp);
    ctx->IASetInputLayout(oIl);
    ctx->IASetPrimitiveTopology(oTopo);
    ctx->VSSetShader(oVs, nullptr, 0);
    ctx->PSSetShader(oPs, nullptr, 0);
    ctx->GSSetShader(oGs, nullptr, 0);
    ctx->HSSetShader(oHs, nullptr, 0);
    ctx->DSSetShader(oDs, nullptr, 0);
    ctx->PSSetShaderResources(0, 1, &oSrv);
    if (srv1) ctx->PSSetShaderResources(1, 1, &oSrv1);
    ctx->PSSetSamplers(0, 1, &oSmp);
    ctx->VSSetConstantBuffers(0, 1, &oVsCb);
    ctx->PSSetConstantBuffers(0, 1, &oPsCb);
    for (auto* r : oRtv) if (r) r->Release();
    for (IUnknown* u : { static_cast<IUnknown*>(oDsv), static_cast<IUnknown*>(oBs),
                         static_cast<IUnknown*>(oDss), static_cast<IUnknown*>(oRs),
                         static_cast<IUnknown*>(oIl), static_cast<IUnknown*>(oVs),
                         static_cast<IUnknown*>(oPs), static_cast<IUnknown*>(oGs),
                         static_cast<IUnknown*>(oHs), static_cast<IUnknown*>(oDs),
                         static_cast<IUnknown*>(oSrv), static_cast<IUnknown*>(oSrv1),
                         static_cast<IUnknown*>(oSmp),
                         static_cast<IUnknown*>(oVsCb), static_cast<IUnknown*>(oPsCb) })
        if (u) u->Release();
}

/* TEST 1320: a focus view's AO from its eye's - the box pixel's direction in the
   parent image (NDC = (NDC' - e) / k, e the zoom offset with the jitter), four
   parent texels bilinear, those at another depth left out (the engine's own
   upsample does the same at 0.1 m; here 3% past 3 m, the parent's texels being
   coarser). None at its depth: the nearest-depth one. */
const char kAoHlsl[] = R"HLSL(
cbuffer E : register(b0) { float4 e[84]; };       /* the engine's 1760 B camera block: [83].yz depth */
cbuffer Q : register(b1) { float4 zoom; float4 size; float4 psize; };   /* kx ky ex ey; dst w h 1/w 1/h; parent w h */
Texture2D<float> ParentAo : register(t0);
Texture2D<float> ParentZ  : register(t1);
Texture2D<float> BoxZ     : register(t2);
RWTexture2D<float> Out    : register(u0);
float lin(float d) { return e[83].z / (d + e[83].y); }
[numthreads(8, 8, 1)]
void cs(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)size.x || id.y >= (uint)size.y) return;
    float2 uv = (id.xy + 0.5) * size.zw;
    float2 n = (float2(uv.x * 2 - 1, 1 - uv.y * 2) - zoom.zw) / zoom.xy;
    float2 p = float2(n.x * 0.5 + 0.5, 0.5 - n.y * 0.5) * psize.xy - 0.5;
    int2 b = (int2)floor(p);
    float2 f = p - b;
    float z0 = lin(BoxZ.Load(int3(id.xy, 0)));
    float tol = max(0.1, 0.03 * abs(z0));
    float sum = 0, wsum = 0, best = 1, bestd = 1e30;
    [unroll] for (int j = 0; j < 4; ++j)
    {
        int2 o = int2(j & 1, j >> 1);
        int2 q = clamp(b + o, int2(0, 0), (int2)psize.xy - 1);
        float w = (o.x ? f.x : 1 - f.x) * (o.y ? f.y : 1 - f.y);
        float a = ParentAo.Load(int3(q, 0));
        float dz = abs(lin(ParentZ.Load(int3(q, 0))) - z0);
        if (dz < bestd) { bestd = dz; best = a; }
        if (dz < tol) { sum += a * w; wsum += w; }
    }
    Out[id.xy] = wsum > 1e-4 ? sum / wsum : best;
}
)HLSL";

ID3D11ComputeShader* g_aoCs = nullptr;
ID3D11Buffer*        g_aoCb = nullptr;
bool                 g_aoFailed = false;
const GUID kAoSrv = { 0x5a61b2c6, 0x7d38, 0x4e19, { 0x9f, 0x0a, 0x3b, 0x6c, 0x8d, 0x21, 0xe4, 0x57 } };

} // namespace

bool quad_ao_ready(ID3D11Device* dev)
{
    if (g_aoCs != nullptr)
        return true;
    if (g_aoFailed || dev == nullptr)
        return false;
    g_aoFailed = true;
    ID3DBlob* b = nullptr;
    ID3DBlob* err = nullptr;
    if (SUCCEEDED(D3DCompile(kAoHlsl, strlen(kAoHlsl), "bvr_quad_ao", nullptr, nullptr, "cs",
                             "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &b, &err)) &&
        SUCCEEDED(dev->CreateComputeShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &g_aoCs)))
    {
        D3D11_BUFFER_DESC bd = {};
        bd.ByteWidth = 48;
        bd.Usage = D3D11_USAGE_DYNAMIC;
        bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (SUCCEEDED(dev->CreateBuffer(&bd, nullptr, &g_aoCb)))
            g_aoFailed = false;
    }
    else if (err)
        BVR_WARN("Quad views (TEST 1320): AO resample CS: %s", static_cast<const char*>(err->GetBufferPointer()));
    if (err) err->Release();
    if (b) b->Release();
    if (g_aoFailed && g_aoCs) { g_aoCs->Release(); g_aoCs = nullptr; }
    return !g_aoFailed;
}

void quad_ao_resample(ID3D11DeviceContext* ctx, ID3D11UnorderedAccessView* dst, ID3D11Resource* parentAo,
                      ID3D11ShaderResourceView* parentZ, ID3D11ShaderResourceView* boxZ,
                      float kx, float ky, float ex, float ey, int view)
{
    if (g_aoCs == nullptr || ctx == nullptr || dst == nullptr || parentAo == nullptr)
        return;
    ID3D11Resource* dr = nullptr;
    dst->GetResource(&dr);
    ID3D11Texture2D* dt = nullptr;
    ID3D11Texture2D* pt = nullptr;
    if (dr) dr->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&dt));
    parentAo->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&pt));
    ID3D11ShaderResourceView* srv = nullptr;
    if (dt != nullptr && pt != nullptr && dt != pt)
    {
        UINT sz = sizeof(srv);
        if (FAILED(pt->GetPrivateData(kAoSrv, &sz, &srv)) || srv == nullptr)
        {
            srv = nullptr;
            D3D11_UNORDERED_ACCESS_VIEW_DESC ud = {};
            dst->GetDesc(&ud);
            D3D11_SHADER_RESOURCE_VIEW_DESC sd = {};
            sd.Format = ud.Format;
            sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
            sd.Texture2D.MipLevels = 1;
            ID3D11Device* dev = nullptr;
            ctx->GetDevice(&dev);
            if (dev != nullptr && SUCCEEDED(dev->CreateShaderResourceView(pt, &sd, &srv)))
                pt->SetPrivateDataInterface(kAoSrv, srv);   /* the texture holds it; dies with it */
            if (dev) dev->Release();
        }
    }
    if (srv != nullptr)
    {
        D3D11_TEXTURE2D_DESC dd = {}, pd = {};
        dt->GetDesc(&dd);
        pt->GetDesc(&pd);
        D3D11_MAPPED_SUBRESOURCE m = {};
        if (SUCCEEDED(ctx->Map(g_aoCb, 0, D3D11_MAP_WRITE_DISCARD, 0, &m)))
        {
            const float q[12] = { kx, ky, ex, ey,
                                  static_cast<float>(dd.Width), static_cast<float>(dd.Height),
                                  1.0f / dd.Width, 1.0f / dd.Height,
                                  static_cast<float>(pd.Width), static_cast<float>(pd.Height), 0, 0 };
            memcpy(m.pData, q, sizeof(q));
            ctx->Unmap(g_aoCb, 0);

            ID3D11ComputeShader* oldCs = nullptr;
            ID3D11ShaderResourceView* oldSrv[3] = {};
            ID3D11Buffer* oldCb = nullptr;
            ctx->CSGetShader(&oldCs, nullptr, nullptr);
            ctx->CSGetShaderResources(0, 3, oldSrv);
            ctx->CSGetConstantBuffers(1, 1, &oldCb);

            ID3D11ShaderResourceView* in[3] = { srv, parentZ, boxZ };
            ctx->CSSetShader(g_aoCs, nullptr, 0);
            ctx->CSSetShaderResources(0, 3, in);
            ctx->CSSetConstantBuffers(1, 1, &g_aoCb);
            ctx->Dispatch((dd.Width + 7) / 8, (dd.Height + 7) / 8, 1);

            ctx->CSSetShader(oldCs, nullptr, 0);
            ctx->CSSetShaderResources(0, 3, oldSrv);
            ctx->CSSetConstantBuffers(1, 1, &oldCb);
            if (oldCs) oldCs->Release();
            for (auto* v : oldSrv) if (v) v->Release();
            if (oldCb) oldCb->Release();

            static bool said = false;
            if (!said)
            {
                said = true;
                BVR_INFO("Quad views (TEST 1320): view %d's AO is its eye's %ux%u AO, resampled "
                         "into %ux%u (zoom %.2f) - its own AO chain skipped.",
                         view, pd.Width, pd.Height, dd.Width, dd.Height, kx);
            }
        }
        srv->Release();
    }
    for (IUnknown* u : { static_cast<IUnknown*>(dt), static_cast<IUnknown*>(pt), static_cast<IUnknown*>(dr) })
        if (u) u->Release();
}

void quad_compose(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* source,
                  ID3D11Texture2D* dst, int view)
{
    float kx, ky, ox, oy;
    if (dev == nullptr || ctx == nullptr || source == nullptr || dst == nullptr ||
        !stereo_view_zoom(view, &kx, &ky, &ox, &oy, true) || !ensure(dev))
        return;
    ID3D11Texture2D* focus = stereo_view_texture(view, source);   /* AddRef'd */
    if (focus == nullptr)
        return;

    D3D11_TEXTURE2D_DESC fd = {}, dd = {};
    focus->GetDesc(&fd);
    dst->GetDesc(&dd);
    ID3D11ShaderResourceView* srv = nullptr;
    ID3D11RenderTargetView* rtv = nullptr;
    if (!views_for(dev, focus, dst, &srv, &rtv))
    {
        focus->Release();
        return;
    }

    static const float feather = config_float("quad_feather", 0.18f);
    static const float outline = config_float("quad_outline", 0.0f);
    Params p = {};
    /* TEST 1330: the focus frame covers the box plus quad_guard on each side; only
       the box is drawn, so the frame's edge (AO, SSR and DLSS have nothing past it)
       stays off the headset and the feather sits on whole pixels. */
    const float shown = 1.0f / (1.0f + 2.0f * stereo_quad_guard());
    const float cx = -ox / kx, cy = -oy / ky;
    p.box[0] = cx - shown / kx;       /* NDC of the eye image the box covers */
    p.box[1] = cy - shown / ky;
    p.box[2] = cx + shown / kx;
    p.box[3] = cy + shown / ky;
    p.inset[0] = 0.5f * (1.0f - shown);
    p.misc[0] = feather;
    p.misc[1] = outline > 0.0f ? 3.0f : 0.0f;
    p.misc[2] = 1.0f / static_cast<float>(fd.Width);
    p.misc[3] = 1.0f / static_cast<float>(fd.Height);
    draw_into(ctx, srv, rtv, dd, p, true);
    focus->Release();

    static bool said = false;
    if (!said)
    {
        said = true;
        BVR_INFO("Quad compose (TEST 1263): view %d's %ux%u focus image drawn into NDC box "
                 "(%.2f, %.2f)-(%.2f, %.2f) of the %ux%u eye image, feather %.2f%s.", view,
                 fd.Width, fd.Height, p.box[0], p.box[1], p.box[2], p.box[3], dd.Width, dd.Height,
                 feather, outline > 0.0f ? ", outlined" : "");
    }
}

void quad_stretch(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* src,
                  ID3D11Texture2D* dst)
{
    if (dev == nullptr || ctx == nullptr || src == nullptr || dst == nullptr || !ensure(dev))
        return;
    D3D11_TEXTURE2D_DESC sd = {}, dd = {};
    src->GetDesc(&sd);
    dst->GetDesc(&dd);
    if (sd.Width == dd.Width && sd.Height == dd.Height)
    {
        ctx->CopyResource(dst, src);
        return;
    }
    ID3D11ShaderResourceView* srv = nullptr;
    ID3D11RenderTargetView* rtv = nullptr;
    if (!views_for(dev, src, dst, &srv, &rtv))
        return;
    Params p = {};
    p.box[0] = -1.0f;
    p.box[1] = -1.0f;
    p.box[2] = 1.0f;
    p.box[3] = 1.0f;
    p.misc[0] = 1e-6f;                /* no feather: opaque edge to edge */
    p.misc[2] = 1.0f / static_cast<float>(sd.Width);
    p.misc[3] = 1.0f / static_cast<float>(sd.Height);
    static const bool cubic = config_bool("quad_stretch_cubic", true);   /* TEST 1311 */
    ID3D11PixelShader* ps = cubic ? g_psCubic : nullptr;
    draw_into(ctx, srv, rtv, dd, p, false, ps);

    static bool said = false;
    if (!said)
    {
        said = true;
        BVR_INFO("Quad views (TEST 1264/1311): the %ux%u eye image is stretched to the %ux%u "
                 "headset image (%s), the focus boxes then drawn at 1:1.",
                 sd.Width, sd.Height, dd.Width, dd.Height, ps != nullptr ? "Catmull-Rom" : "bilinear");
    }
}

void quad_crop_parent(ID3D11DeviceContext* ctx, ID3D11RenderTargetView* dst,
                      ID3D11RenderTargetView* parent, int view)
{
    float kx, ky, ox, oy;
    if (ctx == nullptr || dst == nullptr || parent == nullptr || !stereo_view_zoom(view, &kx, &ky, &ox, &oy))
        return;
    ID3D11Device* dev = nullptr;
    ctx->GetDevice(&dev);
    ID3D11Resource* dr = nullptr;
    ID3D11Resource* pr = nullptr;
    dst->GetResource(&dr);
    parent->GetResource(&pr);
    ID3D11Texture2D* dt = nullptr;
    ID3D11Texture2D* pt = nullptr;
    if (dr) dr->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&dt));
    if (pr) pr->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&pt));

    ID3D11ShaderResourceView* srv = nullptr;
    ID3D11RenderTargetView* unused = nullptr;
    if (dev != nullptr && dt != nullptr && pt != nullptr && dt != pt && ensure(dev) &&
        views_for(dev, pt, dt, &srv, &unused))
    {
        D3D11_TEXTURE2D_DESC dd = {};
        dt->GetDesc(&dd);
        Params p = {};
        p.box[0] = -kx + ox;          /* the parent's whole image, in the focus view's NDC */
        p.box[1] = -ky + oy;
        p.box[2] = kx + ox;
        p.box[3] = ky + oy;
        p.misc[0] = 1e-6f;            /* no feather; blend off anyway */
        draw_into(ctx, srv, dst, dd, p, false);

        static bool said = false;
        if (!said)
        {
            said = true;
            BVR_INFO("Quad views (TEST 1267): view %d's sun shafts are its eye's, cropped "
                     "(%ux%u, zoom %.2f) - the mask and rays passes are skipped there.",
                     view, dd.Width, dd.Height, kx);
        }
    }
    for (IUnknown* u : { static_cast<IUnknown*>(dt), static_cast<IUnknown*>(pt),
                         static_cast<IUnknown*>(dr), static_cast<IUnknown*>(pr),
                         static_cast<IUnknown*>(dev) })
        if (u) u->Release();
}

namespace {
ID3D11ComputeShader*       g_splatCs = nullptr;   /* TEST 1370 */
ID3D11Buffer*              g_splatCb = nullptr;
ID3D11Texture2D*           g_map = nullptr;
ID3D11UnorderedAccessView* g_mapUav = nullptr;
ID3D11ShaderResourceView*  g_mapSrv = nullptr;
uint32_t                   g_mapW = 0, g_mapH = 0;
bool                       g_warpFailed = false;
const GUID kWarpZ = { 0x5a61b2c7, 0x7d38, 0x4e19, { 0x9f, 0x0a, 0x3b, 0x6c, 0x8d, 0x21, 0xe4, 0x57 } };

void warp_map_release()
{
    for (IUnknown** u : { reinterpret_cast<IUnknown**>(&g_mapSrv), reinterpret_cast<IUnknown**>(&g_mapUav),
                          reinterpret_cast<IUnknown**>(&g_map) })
    {
        if (*u) (*u)->Release();
        *u = nullptr;
    }
    g_mapW = g_mapH = 0;
}

bool warp_ready(ID3D11Device* dev, uint32_t w, uint32_t h)
{
    if (g_warpFailed || g_psWarp == nullptr)
        return false;
    if (g_splatCs == nullptr)
    {
        ID3DBlob* b = nullptr;
        ID3DBlob* err = nullptr;
        D3D11_BUFFER_DESC bd = {};
        bd.ByteWidth = 64;
        bd.Usage = D3D11_USAGE_DYNAMIC;
        bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        const bool ok = SUCCEEDED(D3DCompile(kSplatHlsl, strlen(kSplatHlsl), "bvr_quad_splat", nullptr, nullptr,
                                             "cs", "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &b, &err)) &&
                        SUCCEEDED(dev->CreateComputeShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &g_splatCs)) &&
                        SUCCEEDED(dev->CreateBuffer(&bd, nullptr, &g_splatCb));
        if (!ok)
        {
            g_warpFailed = true;
            BVR_ERR("Quad views (TEST 1370): the warp's splat shader failed (%s) - the other eye's "
                    "outer stays rendered.", err ? static_cast<const char*>(err->GetBufferPointer()) : "device");
        }
        if (err) err->Release();
        if (b) b->Release();
        if (!ok)
            return false;
    }
    if (g_map != nullptr && g_mapW == w && g_mapH == h)
        return true;
    warp_map_release();
    D3D11_TEXTURE2D_DESC td = {};
    td.Width = w;
    td.Height = h;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_R32_UINT;
    td.SampleDesc.Count = 1;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS;
    if (FAILED(dev->CreateTexture2D(&td, nullptr, &g_map)) ||
        FAILED(dev->CreateUnorderedAccessView(g_map, nullptr, &g_mapUav)) ||
        FAILED(dev->CreateShaderResourceView(g_map, nullptr, &g_mapSrv)))
    {
        warp_map_release();
        return false;
    }
    g_mapW = w;
    g_mapH = h;
    return true;
}

/* A float view of the engine's depth, made once and kept on the texture. */
ID3D11ShaderResourceView* depth_srv(ID3D11Device* dev, ID3D11Resource* r)
{
    ID3D11Texture2D* t = nullptr;
    if (FAILED(r->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&t))) || t == nullptr)
        return nullptr;
    ID3D11ShaderResourceView* v = cached_view<ID3D11ShaderResourceView>(t, kWarpZ);
    if (v == nullptr)
    {
        D3D11_TEXTURE2D_DESC d = {};
        t->GetDesc(&d);
        DXGI_FORMAT f = d.Format;
        switch (d.Format)
        {
        case DXGI_FORMAT_R32G8X24_TYPELESS: case DXGI_FORMAT_D32_FLOAT_S8X24_UINT:
            f = DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS; break;
        case DXGI_FORMAT_R24G8_TYPELESS: case DXGI_FORMAT_D24_UNORM_S8_UINT:
            f = DXGI_FORMAT_R24_UNORM_X8_TYPELESS; break;
        case DXGI_FORMAT_R32_TYPELESS: case DXGI_FORMAT_D32_FLOAT:
            f = DXGI_FORMAT_R32_FLOAT; break;
        case DXGI_FORMAT_R16_TYPELESS: case DXGI_FORMAT_D16_UNORM:
            f = DXGI_FORMAT_R16_UNORM; break;
        default: break;
        }
        D3D11_SHADER_RESOURCE_VIEW_DESC sd = {};
        sd.Format = f;
        sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        sd.Texture2D.MipLevels = 1;
        if (SUCCEEDED(dev->CreateShaderResourceView(t, &sd, &v)) && v)
        {
            t->SetPrivateDataInterface(kWarpZ, v);
            v->Release();             /* the texture keeps it */
        }
        else
            v = nullptr;
        BVR_INFO("Quad views (TEST 1370): engine eye depth %ux%u format %d -> view format %d%s.",
                 d.Width, d.Height, static_cast<int>(d.Format), static_cast<int>(f), v ? "" : " REFUSED");
    }
    t->Release();
    return v;
}
} // namespace

bool quad_warp(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* src, ID3D11Texture2D* dst)
{
    QuadWarp w = {};
    if (!quad_warp_frame(&w))
        return false;                 /* view 1 was rendered */
    /* view 1 was NOT rendered: anything failing here goes back to four renders */
    D3D11_TEXTURE2D_DESC sd = {}, dd = {};
    if (src) src->GetDesc(&sd);
    if (dst) dst->GetDesc(&dd);
    if (dev == nullptr || ctx == nullptr || src == nullptr || dst == nullptr ||
        w.w == 0 || w.h == 0 || !ensure(dev) || !warp_ready(dev, sd.Width, sd.Height))
    {
        quad_warp_broken("its shaders or map could not be made");
        return false;
    }
    ID3D11ShaderResourceView* z = depth_srv(dev, w.depth);
    ID3D11ShaderResourceView* srv = nullptr;
    ID3D11RenderTargetView* rtv = nullptr;
    if (z == nullptr || !views_for(dev, src, dst, &srv, &rtv))
    {
        quad_warp_broken("no view of the depth or of the eye images");
        return false;
    }

    /* TEST 1372: DR's tuned values (dr_max_span_px 8, dr_span_fraction 0.25,
       dr_span_free_px 96, dr_depth_edge_px 8, dr_gap_fill_px 96, dr_fill_blend_px 4,
       dr_fill_mirror_reach_px 64), scaled from DR's eye width to this colour width. */
    static const float spanPx = config_float("quad_warp_span_px", 8.0f);
    static const float gapPx = config_float("quad_warp_gap_px", 96.0f);
    static const float blendPx = config_float("quad_warp_blend_px", 4.0f);
    static const float reachPx = config_float("quad_warp_reach_px", 64.0f);
    static const bool colourPick = config_bool("quad_warp_colour_pick", true);
    static const float dejitter = config_float("quad_warp_dejitter", 1.0f);
    const float wc = static_cast<float>(sd.Width), hc = static_cast<float>(sd.Height);
    const float kc = w.kPx * wc / static_cast<float>(w.w);   /* shift at 1 unit, colour px */
    float jx = 0.0f, jy = 0.0f;
    if (dejitter == 0.0f || !::ngx_jitter(&jx, &jy))
        jx = 0.0f;

    D3D11_MAPPED_SUBRESOURCE m = {};
    if (FAILED(ctx->Map(g_splatCb, 0, D3D11_MAP_WRITE_DISCARD, 0, &m)))
        return false;
    const float c[16] = { wc, hc, kc, w.dir,
                          w.linY, w.linZ, static_cast<float>(w.w), static_cast<float>(w.h),
                          spanPx, 0.25f, 96.0f, spanPx,
                          jx * dejitter, colourPick ? 1.0f : 0.0f, 0.15f * wc, 0.0f };
    memcpy(m.pData, c, sizeof(c));
    ctx->Unmap(g_splatCb, 0);

    {
        StereoIgnore ignore;          /* ours: never tracked or duplicated */
        ID3D11ComputeShader* oCs = nullptr;
        ID3D11ShaderResourceView* oSrv[2] = {};
        ID3D11UnorderedAccessView* oUav = nullptr;
        ID3D11Buffer* oCb = nullptr;
        ctx->CSGetShader(&oCs, nullptr, nullptr);
        ctx->CSGetShaderResources(0, 2, oSrv);
        ctx->CSGetUnorderedAccessViews(0, 1, &oUav);
        ctx->CSGetConstantBuffers(0, 1, &oCb);
        /* the depth may still be the bound depth target: an input then reads nothing */
        ID3D11RenderTargetView* oRtv[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT] = {};
        ID3D11DepthStencilView* oDsv = nullptr;
        ctx->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, oRtv, &oDsv);
        ctx->OMSetRenderTargets(0, nullptr, nullptr);

        const UINT zero[4] = { 0, 0, 0, 0 };
        ctx->ClearUnorderedAccessViewUint(g_mapUav, zero);
        ctx->CSSetShader(g_splatCs, nullptr, 0);
        ID3D11ShaderResourceView* in[2] = { z, srv };
        ctx->CSSetShaderResources(0, 2, in);
        ctx->CSSetUnorderedAccessViews(0, 1, &g_mapUav, nullptr);
        ctx->CSSetConstantBuffers(0, 1, &g_splatCb);
        ctx->Dispatch((sd.Width + 7) / 8, (sd.Height + 7) / 8, 1);

        ID3D11UnorderedAccessView* noUav = nullptr;
        ctx->CSSetUnorderedAccessViews(0, 1, &noUav, nullptr);   /* the map is read next */
        ctx->CSSetShader(oCs, nullptr, 0);
        ctx->CSSetShaderResources(0, 2, oSrv);
        UINT keep = static_cast<UINT>(-1);
        ctx->CSSetUnorderedAccessViews(0, 1, &oUav, &keep);
        ctx->CSSetConstantBuffers(0, 1, &oCb);
        ctx->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, oRtv, oDsv);
        for (auto* r : oRtv) if (r) r->Release();
        for (IUnknown* u : { static_cast<IUnknown*>(oCs), static_cast<IUnknown*>(oSrv[0]),
                             static_cast<IUnknown*>(oSrv[1]),
                             static_cast<IUnknown*>(oUav), static_cast<IUnknown*>(oCb),
                             static_cast<IUnknown*>(oDsv) })
            if (u) u->Release();
    }

    Params p = {};
    p.box[0] = -1.0f;
    p.box[1] = -1.0f;
    p.box[2] = 1.0f;
    p.box[3] = 1.0f;
    p.misc[0] = 1e-6f;
    p.misc[2] = 1.0f / static_cast<float>(sd.Width);
    p.misc[3] = 1.0f / static_cast<float>(sd.Height);
    p.warp[0] = wc;
    p.warp[1] = hc;
    p.warp[2] = w.dir;
    p.fill[0] = gapPx;
    p.fill[1] = blendPx;
    p.fill[2] = reachPx;
    draw_into(ctx, srv, rtv, dd, p, false, g_psWarp, g_mapSrv);

    static bool said = false;
    if (!said)
    {
        said = true;
        BVR_INFO("Quad views (TEST 1370/1372): the other eye's outer is the engine eye's %ux%u image warped "
                 "with its %ux%u depth (shift %.1f colour px at 1 unit, toward %s; DR scatter at colour "
                 "res, span %.0f, holes: search %.0f, blend %.0f, background run %.0f; de-jitter %.2f) into %ux%u.",
                 sd.Width, sd.Height, w.w, w.h, kc, w.dir > 0 ? "-x" : "+x", spanPx, gapPx, blendPx,
                 reachPx, jx * dejitter, dd.Width, dd.Height);
    }
    return true;
}

void quad_compose_release()
{
    warp_map_release();
    for (IUnknown** u : { reinterpret_cast<IUnknown**>(&g_splatCs), reinterpret_cast<IUnknown**>(&g_splatCb),
                          reinterpret_cast<IUnknown**>(&g_psWarp) })
    {
        if (*u) (*u)->Release();
        *u = nullptr;
    }
    for (IUnknown** u : { reinterpret_cast<IUnknown**>(&g_vs), reinterpret_cast<IUnknown**>(&g_ps),
                          reinterpret_cast<IUnknown**>(&g_psCubic),
                          reinterpret_cast<IUnknown**>(&g_aoCs), reinterpret_cast<IUnknown**>(&g_aoCb),
                          reinterpret_cast<IUnknown**>(&g_cb), reinterpret_cast<IUnknown**>(&g_smp),
                          reinterpret_cast<IUnknown**>(&g_blend), reinterpret_cast<IUnknown**>(&g_rs) })
    {
        if (*u) (*u)->Release();
        *u = nullptr;
    }
}

} // namespace bvr
