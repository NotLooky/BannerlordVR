#include "finger_skin.h"

#include <windows.h>
#include <d3dcompiler.h>

#include "bvr_config.h"
#include "bvr_log.h"
#include "d3d_hooks.h"
#include "gpu_vendor.h"

#include <atomic>
#include <math.h>
#include <mutex>
#include <string.h>
#include <thread>
#include <unordered_map>
#include <vector>

namespace bvr {
namespace {

/* gpuskinning.rs's own registers (definitions_shader_resource_indices.rsh):
   t0..t3 position/normal/bone weight/bone index, t7 tangent, t68 bone frames,
   u1/u2/u3 out position/normal/tangent, b11 the batch (512 x Skinning_info, 80 B).
   Ours: t40 the rig, b12 our constants, u6 hits (main) or found (find) - saved and
   restored.

   TEST 870b. The mesh editor's vertices are POSITIONS (2366 for the plate
   gauntlets); the GPU's are RENDER vertices, one per position+normal+uv - another
   count, another order. So nothing is assumed: `find` scans the batch for the three
   nudged marker positions (managed's), the entry holding all three is ours; its
   positions are copied back once and every render vertex is mapped to the rig
   vertex at its position (map_piece). Only then does `main` re-skin it. */
constexpr UINT kParamsSlot = 11, kParamsBytes = 512 * 80;
constexpr UINT kRigSlot = 40, kOursSlot = 12, kUavSlot = 6;
constexpr uint32_t kFoundStride = 64;   /* bytes per piece in the found buffer */
constexpr UINT kPosSlot = 7;
constexpr uint32_t kMaxV = 16384;        /* render vertices a piece may have (MAXV) */

const char kFingerCs[] = R"HLSL(
struct Info
{
    int vertex_count_; int bone_frame_buffer_offset_; int position_offset_; int bone_index_offset_;
    int uv_offset_; int tangent_offset_; int morph_delta_offset_; int morph_normal_offset_;
    float2 uv_scale_; float2 uv_bias_;
    int bone_weights_offset_; int normals_offset_; int skinned_position_offset_; uint bone_count_;
    int num_vertex_per_key_; int cur_num_morph_targets_; int morph_param_offset_; int morph_mapping_offset_;
};
struct RigVert { float3 bind; float joint; float3 w; float pad; };

ByteAddressBuffer g_position : register(t0);
ByteAddressBuffer g_normal : register(t1);
ByteAddressBuffer g_bone_weight : register(t2);
ByteAddressBuffer g_bone_index : register(t3);
ByteAddressBuffer g_tangent : register(t7);
StructuredBuffer<RigVert> Rig : register(t40);
Buffer<float4> global_skinning_buffer : register(t68);
RWBuffer<float> g_out_position : register(u1);
RWBuffer<uint> g_out_normal : register(u2);
RWBuffer<uint> g_out_tangent : register(u3);
RWByteAddressBuffer Out6 : register(u6);
cbuffer skinning_info : register(b11) { Info g_params[512]; };
cbuffer Ours : register(b12)
{
    float4 J[720];       /* 8 pieces x 30 joints x 3 rows */
    uint4  Piece[8];     /* GPU vertex count (0: not ready), rig offset, positions (search min), searching */
    uint4  MarkIdx[8];   /* GPU indices of the markers, once found */
    float4 Mark[24];     /* the markers' nudged positions */
    uint   Pieces; uint HasTangent; uint Bend; uint pad0;
};

float3 Half3(uint2 p) { return float3(f16tof32(p.x & 0xFFFF), f16tof32(p.x >> 16), f16tof32(p.y & 0xFFFF)); }
float3 P32(uint i) { return asfloat(g_position.Load3(i * 12)); }
float3 P16(uint i) { return Half3(g_position.Load2(i * 8)); }
bool Near(float3 a, float3 b) { return all(abs(a - b) < 0.0012); }

#ifdef FIND
#define MAXV 16384
RWByteAddressBuffer Pos7 : register(u7);   /* per piece MAXV float4: its positions, written by the claimer */
groupshared uint gs_claim[8];
groupshared uint gs_idx[48];    /* piece x marker x format */
groupshared uint gs_min[16];    /* piece x format: nearest distance to marker 0, float bits */

[numthreads(256, 1, 1)]
void find(uint3 grid : SV_GroupID, uint3 gtid : SV_GroupThreadID)
{
    const Info info = g_params[grid.x];
    /* TEST 1157/1158: the search outlives the hands (teardown, the campaign map) and
       any CS with a 40960-byte b11 reaches it, so vertex_count_ can be garbage; an
       unbounded loop on it hung the GPU (TDR on tournament Leave). Only 1..MAXV can
       be claimed, so only those are scanned. */
    const int count = info.vertex_count_;
    const uint n = count > 0 && count <= MAXV ? (uint)count : 0;
    if (gtid.x < 48) gs_idx[gtid.x] = 0xFFFFFFFF;
    if (gtid.x < 16) gs_min[gtid.x] = 0x7F7FFFFF;
    GroupMemoryBarrierWithGroupSync();

    for (uint v = gtid.x; v < n; v += 256)
    {
        uint i = (uint)info.position_offset_ + v;
        float3 a = P32(i), b = P16(i);
        for (uint p = 0; p < Pieces; p++)
        {
            if (Piece[p].w == 0 || n < Piece[p].z)
                continue;
            InterlockedMin(gs_min[p * 2], asuint(length(a - Mark[p * 3].xyz)));
            InterlockedMin(gs_min[p * 2 + 1], asuint(length(b - Mark[p * 3].xyz)));
            [unroll] for (uint m = 0; m < 3; m++)
            {
                if (Near(a, Mark[p * 3 + m].xyz)) InterlockedMin(gs_idx[(p * 3 + m) * 2], v);
                if (Near(b, Mark[p * 3 + m].xyz)) InterlockedMin(gs_idx[(p * 3 + m) * 2 + 1], v);
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();

    if (gtid.x == 0)
    {
        for (uint p = 0; p < 8; p++)
        {
            gs_claim[p] = 0;
            if (p >= Pieces || Piece[p].w == 0 || n < Piece[p].z)
                continue;
            uint o = p * 64;
            Out6.InterlockedMin(o + 40, gs_min[p * 2]);
            Out6.InterlockedMin(o + 44, gs_min[p * 2 + 1]);
            for (uint f = 0; f < 2; f++)
            {
                uint i0 = gs_idx[(p * 3) * 2 + f], i1 = gs_idx[(p * 3 + 1) * 2 + f], i2 = gs_idx[(p * 3 + 2) * 2 + f];
                if (i0 == 0xFFFFFFFF || i1 == 0xFFFFFFFF || i2 == 0xFFFFFFFF || n > MAXV)
                    continue;
                uint was;
                Out6.InterlockedCompareExchange(o, 0, 1, was);
                if (was == 0)
                {
                    Out6.Store4(o + 4, uint4(n, (uint)info.position_offset_, f, info.bone_count_));
                    Out6.Store3(o + 20, uint3(i0, i1, i2));
                    gs_claim[p] = f + 1;
                }
                break;
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();

    /* TEST 870c: the claimer copies the entry's positions out of THIS dispatch's
       t0 - 870b copied them on a later dispatch, another geometry buffer, and drew
       the hands from garbage. */
    for (uint q = 0; q < Pieces; q++)
    {
        if (gs_claim[q] == 0)
            continue;
        for (uint v = gtid.x; v < n; v += 256)
        {
            uint i = (uint)info.position_offset_ + v;
            float3 a = gs_claim[q] == 1 ? P32(i) : P16(i);
            Pos7.Store4((q * MAXV + v) * 16, uint4(asuint(a), 0));
        }
    }
}
#else
groupshared float4x3 gs_bone[64];

float3 Xf(uint j, float3 p) { return float3(dot(J[j*3].xyz, p) + J[j*3].w, dot(J[j*3+1].xyz, p) + J[j*3+1].w, dot(J[j*3+2].xyz, p) + J[j*3+2].w); }
float3 Rf(uint j, float3 n) { return float3(dot(J[j*3].xyz, n), dot(J[j*3+1].xyz, n), dot(J[j*3+2].xyz, n)); }

float3 Unpack(uint n)
{
    return float3(((n & 0xFFE00000) >> 21) / 2047.0, ((n & 0x001FFC00) >> 10) / 2047.0, (n & 0x3FF) / 1023.0) * 2.0 - 1.0;
}
uint Pack(float3 n)
{
    n = saturate(n * 0.5 + 0.5);
    return ((((uint)(n.x * 0x7FF)) << 21) & 0xFFE00000) | ((((uint)(n.y * 0x7FF)) << 10) & 0x001FFC00) | (((uint)(n.z * 0x3FF)) & 0x3FF);
}
float3 UnpackT(uint t)
{
    return float3(((t & 0x7FE00000) >> 21) / 1023.0, ((t & 0x001FFC00) >> 10) / 2047.0, (t & 0x3FF) / 1023.0) * 2.0 - 1.0;
}
uint PackT(float3 t, uint bit)
{
    t = saturate(t * 0.5 + 0.5);
    return bit | ((((uint)(t.x * 0x3FF)) << 21) & 0x7FE00000) | ((((uint)(t.y * 0x7FF)) << 10) & 0x001FFC00) | (((uint)(t.z * 0x3FF)) & 0x3FF);
}

bool Marked(Info info, uint p)
{
    bool f32 = true, f16 = true;
    [unroll] for (uint m = 0; m < 3; m++)
    {
        uint i = (uint)info.position_offset_ + MarkIdx[p][m];
        float3 e = Mark[p * 3 + m].xyz;
        f32 = f32 && Near(P32(i), e);
        f16 = f16 && Near(P16(i), e);
    }
    return f32 || f16;
}

[numthreads(256, 1, 1)]
void main(uint3 grid : SV_GroupID, uint3 gtid : SV_GroupThreadID)
{
    const Info info = g_params[grid.x];
    uint p = 0xFFFFFFFF;
    for (uint k = 0; k < Pieces; k++)
    {
        if (Piece[k].x != 0 && (uint)info.vertex_count_ == Piece[k].x && Marked(info, k)) { p = k; break; }
    }
    const bool ours = p != 0xFFFFFFFF && info.bone_count_ <= 64;
    if (ours && gtid.x == 0)
        Out6.InterlockedAdd(p * 4, 1);

    if (ours && gtid.x < info.bone_count_)
    {
        int o = (info.bone_frame_buffer_offset_ + gtid.x) * 3;
        float4 r0 = global_skinning_buffer[o], r1 = global_skinning_buffer[o + 1], r2 = global_skinning_buffer[o + 2];
        float4x3 m;
        m[0] = r0.xyz; m[1] = r1.xyz; m[2] = r2.xyz; m[3] = float3(r0.w, r1.w, r2.w);
        gs_bone[gtid.x] = m;
    }
    GroupMemoryBarrierWithGroupSync();
    if (!ours)
        return;

    for (uint v = gtid.x; v < (uint)info.vertex_count_; v += 256)
    {
        RigVert r = Rig[Piece[p].y + v];
        float3 pos = r.bind;
        float3 nrm = Unpack(g_normal.Load(((uint)info.normals_offset_ + v) * 4));
        uint packedT = HasTangent ? g_tangent.Load(((uint)info.tangent_offset_ + v) * 4) : 0;
        float3 tan = UnpackT(packedT);
        if (Bend != 0 && r.joint >= 0)
        {
            uint j = (uint)r.joint * 3;
            float rest = 1.0 - r.w.x - r.w.y - r.w.z;
            float3 bp = r.bind;
            pos = bp * rest + Xf(j, bp) * r.w.x + Xf(j + 1, bp) * r.w.y + Xf(j + 2, bp) * r.w.z;
            nrm = nrm * rest + Rf(j, nrm) * r.w.x + Rf(j + 1, nrm) * r.w.y + Rf(j + 2, nrm) * r.w.z;
            #ifndef AMD_SKIP_FINGER_TANGENT
                tan = tan * rest + Rf(j, tan) * r.w.x + Rf(j + 1, tan) * r.w.y + Rf(j + 2, tan) * r.w.z;
            #endif
        }

        uint bi = g_bone_index.Load(((uint)info.bone_index_offset_ + v) * 4);
        uint4 b = uint4(bi & 0xFF, (bi >> 8) & 0xFF, (bi >> 16) & 0xFF, bi >> 24);
        uint bw = g_bone_weight.Load(((uint)info.bone_weights_offset_ + v) * 4);
        float4 w;
        w.x = (bw & 0xFF) / 255.0; w.y = ((bw >> 8) & 0xFF) / 255.0; w.z = ((bw >> 16) & 0xFF) / 255.0;
        w.w = 1.0 - w.x - w.y - w.z;

        float3 op = 0, on = 0, ot = 0;
        [unroll] for (uint i = 0; i < 4; i++)
        {
            float4x3 m = gs_bone[b[i]];
            op += (mul(pos, (float3x3)m) + m[3]) * w[i];
            on += mul(nrm, (float3x3)m) * w[i];
            ot += mul(tan, (float3x3)m) * w[i];
        }

        uint o = (uint)info.skinned_position_offset_ + v;
        g_out_position[o * 3 + 0] = op.x;
        g_out_position[o * 3 + 1] = op.y;
        g_out_position[o * 3 + 2] = op.z;
        g_out_normal[o] = Pack(normalize(on));
        if (HasTangent)
            g_out_tangent[o] = PackT(normalize(ot), packedT & 0x80000000);
    }
}
#endif
)HLSL";

struct OursCb
{
    float    joints[kFingerJoints * 12];   /* 8 pieces x 30 joints */
    uint32_t piece[kFingerPieces][4];
    uint32_t markIdx[kFingerPieces][4];
    float    mark[kFingerPieces * 3][4];
    uint32_t pieces, hasTangent, bend, pad;
};

enum PieceState { kEmpty, kSearch, kRead, kReady };

struct PieceRig
{
    /* From managed: one entry per mesh-editor vertex (position). */
    int32_t            count = 0;
    int32_t            markIdx[3] = {};
    float              mark[9] = {};
    std::vector<float> rig;

    /* Found on the GPU. */
    int                state = kEmpty;
    uint32_t           gpuCount = 0, posOff = 0, fmt = 0;
    uint32_t           gpuMark[3] = {};
    std::vector<float> gpuRig;
    ULONGLONG          searchSince = 0;
    bool               loggedMiss = false;
    int32_t            lastHits = 0;
    ULONGLONG          hitAt = 0;
};

std::mutex g_lock;
PieceRig   g_pieces[kFingerPieces];
float      g_pose[kFingerJoints * 12] = {};
ULONGLONG  g_poseAt = 0;
uint32_t   g_rigVersion = 0;
std::atomic<bool> g_armed{false};

/* Render-thread state. */
ID3D11ComputeShader*       g_cs = nullptr;
ID3D11ComputeShader*       g_find = nullptr;
ID3D11Buffer*              g_cb = nullptr;
ID3D11Buffer*              g_rig = nullptr;
ID3D11ShaderResourceView*  g_rigSrv = nullptr;
ID3D11Buffer*              g_hits = nullptr;
ID3D11UnorderedAccessView* g_hitsUav = nullptr;
ID3D11Buffer*              g_hitsRead = nullptr;
ID3D11Buffer*              g_found = nullptr;
ID3D11UnorderedAccessView* g_foundUav = nullptr;
ID3D11Buffer*              g_foundRead = nullptr;
ID3D11Buffer*              g_pos = nullptr;
ID3D11UnorderedAccessView* g_posUav = nullptr;
ID3D11Buffer*              g_posRead = nullptr;
int                        g_posPiece = -1;
bool                       g_posPending = false;
uint32_t                   g_rigBuilt = ~0u;
uint32_t                   g_offsets[kFingerPieces] = {};
bool                       g_failed = false, g_readPending = false, g_foundPending = false, g_foundFresh = true;
ULONGLONG                  g_readAt = 0, g_foundAt = 0;
thread_local bool          t_in = false;

std::atomic<int32_t> g_hitCount[kFingerPieces];
std::atomic<int32_t> g_seen{0};

ID3DBlob* compile(const char* entry, bool find, bool amd = false)
{
    const D3D_SHADER_MACRO defs[] = {
        { "FIND", "1" }, { nullptr, nullptr }
    };

    const D3D_SHADER_MACRO amdDefs[] = {
        { "AMD_SKIP_FINGER_TANGENT", "1" }, { nullptr, nullptr }
    };

    ID3DBlob* code = nullptr;
    ID3DBlob* err = nullptr;

    HRESULT hr = D3DCompile(
        kFingerCs, strlen(kFingerCs), "bvr_finger_skin",
        find ? defs : (amd ? amdDefs : nullptr),
        nullptr, entry, "cs_5_0",
        D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &err);
    if (FAILED(hr) || code == nullptr)
    {
        BVR_ERR("TEST 870 finger joints: shader '%s' compile failed (0x%08X) %s", entry, hr,
                err ? static_cast<const char*>(err->GetBufferPointer()) : "");
        if (err) err->Release();
        if (code) code->Release();
        return nullptr;
    }
    if (err) err->Release();
    return code;
}

/* TEST 910: the two compiles took ~0.6 s on the render thread the first time a
   hand was skinned - the hitch right after spawning. D3DCompile needs no device,
   so it runs on its own thread from bvr_init; prepare() waits for it. */
std::once_flag       g_compileOnce;
std::atomic<int>     g_compiled{0};   /* 0 running, 1 done, -1 failed */
ID3DBlob*            g_blobMain = nullptr;
ID3DBlob*            g_blobMainAmd = nullptr;
ID3DBlob*            g_blobFind = nullptr;
ULONGLONG            g_compileMs = 0;

void start_compile()
{
    std::call_once(g_compileOnce, [] {
        std::thread([] {
            const ULONGLONG t0 = GetTickCount64();
            g_blobMain = compile("main", false);
            g_blobMainAmd = compile("main", false, true);
            g_blobFind = compile("find", true);
            g_compileMs = GetTickCount64() - t0;
            g_compiled.store(g_blobMain != nullptr && g_blobFind != nullptr ? 1 : -1, std::memory_order_release);
        }).detach();
    });
}

ID3D11ComputeShader* create(ID3D11Device* dev, ID3DBlob*& code)
{
    ID3D11ComputeShader* cs = nullptr;
    if (code != nullptr)
    {
        dev->CreateComputeShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &cs);
        code->Release();
        code = nullptr;
    }
    return cs;
}

bool raw_uav(ID3D11Device* dev, UINT bytes, ID3D11Buffer** buf, ID3D11UnorderedAccessView** uav, ID3D11Buffer** read)
{
    D3D11_BUFFER_DESC hd = {};
    hd.ByteWidth = bytes;
    hd.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
    hd.MiscFlags = D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS;
    D3D11_BUFFER_DESC rd = {};
    rd.ByteWidth = bytes;
    rd.Usage = D3D11_USAGE_STAGING;
    rd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    D3D11_UNORDERED_ACCESS_VIEW_DESC ud = {};
    ud.Format = DXGI_FORMAT_R32_TYPELESS;
    ud.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
    ud.Buffer.NumElements = bytes / 4;
    ud.Buffer.Flags = D3D11_BUFFER_UAV_FLAG_RAW;
    return SUCCEEDED(dev->CreateBuffer(&hd, nullptr, buf)) && SUCCEEDED(dev->CreateUnorderedAccessView(*buf, &ud, uav)) &&
           SUCCEEDED(dev->CreateBuffer(&rd, nullptr, read));
}

bool prepare(ID3D11Device* dev)
{
    if (g_failed)
        return false;
    if (g_cs != nullptr)
        return true;

    start_compile();
    if (g_compiled.load(std::memory_order_acquire) == 0)
        return false;   /* still compiling: the hands go unbent a moment, the frame does not wait */

    const GpuVendor vendor = get_gpu_vendor(dev);
    const UINT vendorId = static_cast<UINT>(vendor);
    const bool amd = vendor == GpuVendor::AMD;

    g_cs = create(dev, amd ? g_blobMainAmd : g_blobMain);
    g_find = create(dev, g_blobFind);

    if (g_blobMain)
    {
        g_blobMain->Release();
        g_blobMain = nullptr;
    }

    if (g_blobMainAmd)
    {
        g_blobMainAmd->Release();
        g_blobMainAmd = nullptr;
    }

    BVR_INFO("Finger skinning: GPU vendor 0x%04X, AMD tangent workaround %s.",
            vendorId, amd ? "ON" : "OFF");

    D3D11_BUFFER_DESC bd = {};
    bd.ByteWidth = (sizeof(OursCb) + 15) & ~15u;
    bd.Usage = D3D11_USAGE_DYNAMIC;
    bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    if (g_cs == nullptr || g_find == nullptr || FAILED(dev->CreateBuffer(&bd, nullptr, &g_cb)) ||
        !raw_uav(dev, kFingerPieces * 4, &g_hits, &g_hitsUav, &g_hitsRead) ||
        !raw_uav(dev, kFingerPieces * kFoundStride, &g_found, &g_foundUav, &g_foundRead) ||
        !raw_uav(dev, kFingerPieces * kMaxV * 16, &g_pos, &g_posUav, &g_posRead))
    {
        BVR_ERR("TEST 870 finger joints: could not create the shaders or their buffers; the finger copies are used.");
        g_failed = true;
        return false;
    }
    BVR_INFO("TEST 870 finger joints: the re-skinning pass is ready (TEST 910: compiled off the render thread in %llu ms).",
             g_compileMs);
    return true;
}

/* TEST 870b: every render vertex to the rig vertex at its position (managed's
   copy positions: bind, the markers nudged). Under g_lock. */
void map_piece(int index, const uint8_t* data)
{
    PieceRig& p = g_pieces[index];
    const uint32_t n = p.gpuCount;
    std::vector<float> copyPos(static_cast<size_t>(p.count) * 3);
    for (int v = 0; v < p.count; ++v)
        for (int k = 0; k < 3; ++k)
            copyPos[v * 3 + k] = p.rig[v * 8 + k];
    for (int m = 0; m < 3; ++m)
        for (int k = 0; k < 3; ++k)
            copyPos[p.markIdx[m] * 3 + k] = p.mark[m * 3 + k];

    const float cell = 0.004f;
    auto key = [&](float x, float y, float z) {
        auto q = [&](float a) { return static_cast<int64_t>(floorf(a / cell)) & 0x1FFFFF; };
        return (q(x) << 42) | (q(y) << 21) | q(z);
    };
    std::unordered_map<int64_t, std::vector<int>> grid;
    for (int v = 0; v < p.count; ++v)
        grid[key(copyPos[v * 3], copyPos[v * 3 + 1], copyPos[v * 3 + 2])].push_back(v);

    p.gpuRig.assign(static_cast<size_t>(n) * 8, 0.f);
    float worst = 0.f;
    uint32_t wide = 0, lost = 0;
    for (uint32_t i = 0; i < n; ++i)
    {
        float g[3];
        memcpy(g, data + static_cast<size_t>(i) * 16, 12);

        int best = -1;
        float bestD = 1e9f;
        for (int dx = -1; dx <= 1; ++dx)
            for (int dy = -1; dy <= 1; ++dy)
                for (int dz = -1; dz <= 1; ++dz)
                {
                    auto it = grid.find(key(g[0] + dx * cell, g[1] + dy * cell, g[2] + dz * cell));
                    if (it == grid.end())
                        continue;
                    for (int v : it->second)
                    {
                        float ex = copyPos[v * 3] - g[0], ey = copyPos[v * 3 + 1] - g[1], ez = copyPos[v * 3 + 2] - g[2];
                        float d = ex * ex + ey * ey + ez * ez;
                        if (d < bestD) { bestD = d; best = v; }
                    }
                }

        float* out = &p.gpuRig[static_cast<size_t>(i) * 8];
        if (best < 0)
        {
            /* No rig vertex near: drawn where the engine has it, unbent. */
            out[0] = g[0]; out[1] = g[1]; out[2] = g[2]; out[3] = -1.f;
            ++lost;
            continue;
        }
        memcpy(out, &p.rig[static_cast<size_t>(best) * 8], 8 * sizeof(float));
        float d = sqrtf(bestD);
        worst = d > worst ? d : worst;
        wide += d > 0.0012f ? 1u : 0u;
    }

    BVR_INFO("TEST 870b finger joints: piece %d found - %u render vertices for %d positions (%s), markers at %u/%u/%u; "
             "mapped by position, worst %.2f mm, %u past 1.2 mm, %u with no rig vertex near.",
             index, n, p.count, p.fmt == 0 ? "float positions" : "half positions", p.gpuMark[0], p.gpuMark[1],
             p.gpuMark[2], worst * 1000.f, wide, lost);

    /* TEST 870c: a map that does not fit is never drawn - the copies instead. */
    if (lost > n / 20 || wide > n / 20)
    {
        BVR_WARN("TEST 870c finger joints: piece %d's positions do not fit its rig; the GPU fingers stay off (copies).", index);
        p.state = kEmpty;
        return;
    }
    p.state = kReady;
    p.hitAt = GetTickCount64();
    ++g_rigVersion;
}

/* The rig buffer again when it changed; this dispatch's constants. Under g_lock. */
bool build_constants(ID3D11Device* dev, OursCb& cb, bool& anyReady, bool& anySearch)
{
    anyReady = anySearch = false;
    uint32_t total = 0;
    for (int p = 0; p < kFingerPieces; ++p)
    {
        g_offsets[p] = total;
        if (g_pieces[p].state == kReady)
            total += g_pieces[p].gpuCount;
    }

    if (g_rigBuilt != g_rigVersion)
    {
        if (g_rigSrv) { g_rigSrv->Release(); g_rigSrv = nullptr; }
        if (g_rig) { g_rig->Release(); g_rig = nullptr; }
        g_rigBuilt = g_rigVersion;
        if (total > 0)
        {
            std::vector<float> all;
            all.reserve(static_cast<size_t>(total) * 8);
            for (const PieceRig& p : g_pieces)
                if (p.state == kReady)
                    all.insert(all.end(), p.gpuRig.begin(), p.gpuRig.end());

            D3D11_BUFFER_DESC d = {};
            d.ByteWidth = total * 32;
            d.Usage = D3D11_USAGE_IMMUTABLE;
            d.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            d.MiscFlags = D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
            d.StructureByteStride = 32;
            D3D11_SUBRESOURCE_DATA init = { all.data(), 0, 0 };
            D3D11_SHADER_RESOURCE_VIEW_DESC sd = {};
            sd.Format = DXGI_FORMAT_UNKNOWN;
            sd.ViewDimension = D3D11_SRV_DIMENSION_BUFFER;
            sd.Buffer.NumElements = total;
            if (FAILED(dev->CreateBuffer(&d, &init, &g_rig)) || FAILED(dev->CreateShaderResourceView(g_rig, &sd, &g_rigSrv)))
            {
                BVR_ERR("TEST 870 finger joints: the rig buffer (%u vertices) could not be made.", total);
                if (g_rig) { g_rig->Release(); g_rig = nullptr; }
            }
        }
    }

    uint32_t n = 0;
    for (int p = 0; p < kFingerPieces; ++p)
    {
        const PieceRig& src = g_pieces[p];
        const bool ready = src.state == kReady && g_rigSrv != nullptr;
        cb.piece[p][0] = ready ? src.gpuCount : 0u;
        cb.piece[p][1] = g_offsets[p];
        cb.piece[p][2] = static_cast<uint32_t>(src.count);
        cb.piece[p][3] = src.state == kSearch ? 1u : 0u;
        for (int m = 0; m < 3; ++m)
        {
            cb.markIdx[p][m] = src.gpuMark[m];
            cb.mark[p * 3 + m][0] = src.mark[m * 3];
            cb.mark[p * 3 + m][1] = src.mark[m * 3 + 1];
            cb.mark[p * 3 + m][2] = src.mark[m * 3 + 2];
        }
        anyReady |= ready;
        anySearch |= src.state == kSearch;
        if (src.count > 0)
            n = static_cast<uint32_t>(p + 1);
    }
    cb.pieces = n;
    return n > 0;
}

/* Hits, a frame or more after they were copied; a ready piece that stopped
   matching for 2 s (its mesh moved in the engine's buffers) is searched again. */
void read_hits(ID3D11DeviceContext* c)
{
    ULONGLONG now = GetTickCount64();
    if (g_readPending)
    {
        D3D11_MAPPED_SUBRESOURCE m = {};
        if (SUCCEEDED(c->Map(g_hitsRead, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m)))
        {
            const int32_t* v = static_cast<const int32_t*>(m.pData);
            std::lock_guard<std::mutex> lock(g_lock);
            for (int p = 0; p < kFingerPieces; ++p)
            {
                g_hitCount[p].store(v[p], std::memory_order_relaxed);
                PieceRig& q = g_pieces[p];
                if (q.state != kReady)
                    continue;
                if (v[p] != q.lastHits)
                {
                    q.lastHits = v[p];
                    q.hitAt = now;
                }
                else if (now - q.hitAt > 2000)
                {
                    BVR_WARN("TEST 870b finger joints: piece %d stopped matching; searching for it again.", p);
                    q.state = kSearch;
                    q.searchSince = now;
                    g_foundFresh = true;
                    ++g_rigVersion;
                }
            }
            c->Unmap(g_hitsRead, 0);
            g_readPending = false;
        }
        return;
    }
    if (now - g_readAt < 250)
        return;
    g_readAt = now;
    c->CopyResource(g_hitsRead, g_hits);
    g_readPending = true;
}

/* The search's results (claims and nearest distances), never waiting. */
void read_found(ID3D11DeviceContext* c)
{
    ULONGLONG now = GetTickCount64();
    if (!g_foundPending)
    {
        if (now - g_foundAt < 200)
            return;
        g_foundAt = now;
        c->CopyResource(g_foundRead, g_found);
        g_foundPending = true;
        return;
    }

    D3D11_MAPPED_SUBRESOURCE m = {};
    if (FAILED(c->Map(g_foundRead, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m)))
        return;
    std::vector<uint8_t> found(kFingerPieces * kFoundStride);
    memcpy(found.data(), m.pData, found.size());
    c->Unmap(g_foundRead, 0);
    g_foundPending = false;

    std::lock_guard<std::mutex> lock(g_lock);
    for (int p = 0; p < kFingerPieces; ++p)
    {
        PieceRig& q = g_pieces[p];
        if (q.state != kSearch)
            continue;
        const uint32_t* f = reinterpret_cast<const uint32_t*>(found.data() + p * kFoundStride);
        if (f[0] == 1)
        {
            q.gpuCount = f[1];
            q.posOff = f[2];
            q.fmt = f[3];
            q.gpuMark[0] = f[5];
            q.gpuMark[1] = f[6];
            q.gpuMark[2] = f[7];
            q.state = kRead;
            if (g_posPiece < 0)
            {
                D3D11_BOX box = { p * kMaxV * 16, 0, 0, p * kMaxV * 16 + q.gpuCount * 16, 1, 1 };
                c->CopySubresourceRegion(g_posRead, 0, p * kMaxV * 16, 0, 0, g_pos, 0, &box);
                g_posPiece = p;
                g_posPending = true;
            }
            continue;
        }
        if (!q.loggedMiss && now - q.searchSince > 4000)
        {
            q.loggedMiss = true;
            float d32, d16;
            memcpy(&d32, &f[10], 4);
            memcpy(&d16, &f[11], 4);
            BVR_WARN("TEST 870b finger joints: piece %d (%d positions) not found in 4 s of searching; nearest GPU vertex to "
                     "its first marker %.2f mm (float read) / %.2f mm (half read) - about 3 mm means the nudge never "
                     "reached the GPU, much more means another space.", p, q.count, d32 * 1000.f, d16 * 1000.f);
        }
    }
}

/* Our constants into b12; both shaders read them. */
bool upload(ID3D11DeviceContext* c, const OursCb& cb)
{
    D3D11_MAPPED_SUBRESOURCE mapped = {};
    if (FAILED(c->Map(g_cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped)))
        return false;
    memcpy(mapped.pData, &cb, sizeof(cb));
    c->Unmap(g_cb, 0);
    return true;
}

void run(ID3D11DeviceContext* c, ID3D11ComputeShader* cs, ID3D11UnorderedAccessView* uav, ID3D11UnorderedAccessView* uav7,
         UINT x, PFN_FingerDispatch raw)
{
    ID3D11UnorderedAccessView* prev7 = nullptr;
    if (uav7 != nullptr)
        c->CSGetUnorderedAccessViews(kPosSlot, 1, &prev7);
    ID3D11ComputeShader*       prevCs = nullptr;
    ID3D11ClassInstance*       prevInst[16] = {};
    UINT                       prevInstCount = 16;
    ID3D11Buffer*              prevCb = nullptr;
    ID3D11ShaderResourceView*  prevSrv = nullptr;
    ID3D11UnorderedAccessView* prevUav = nullptr;
    c->CSGetShader(&prevCs, prevInst, &prevInstCount);
    c->CSGetConstantBuffers(kOursSlot, 1, &prevCb);
    c->CSGetShaderResources(kRigSlot, 1, &prevSrv);
    c->CSGetUnorderedAccessViews(kUavSlot, 1, &prevUav);

    UINT keep = static_cast<UINT>(-1);
    c->CSSetShader(cs, nullptr, 0);
    c->CSSetConstantBuffers(kOursSlot, 1, &g_cb);
    if (g_rigSrv != nullptr)
        c->CSSetShaderResources(kRigSlot, 1, &g_rigSrv);
    c->CSSetUnorderedAccessViews(kUavSlot, 1, &uav, &keep);
    if (uav7 != nullptr)
        c->CSSetUnorderedAccessViews(kPosSlot, 1, &uav7, &keep);
    raw(c, x, 1, 1);
    if (uav7 != nullptr)
    {
        c->CSSetUnorderedAccessViews(kPosSlot, 1, &prev7, &keep);
        if (prev7) prev7->Release();
    }

    c->CSSetShader(prevCs, prevInst, prevInstCount);
    c->CSSetConstantBuffers(kOursSlot, 1, &prevCb);
    c->CSSetShaderResources(kRigSlot, 1, &prevSrv);
    c->CSSetUnorderedAccessViews(kUavSlot, 1, &prevUav, &keep);
    if (prevCs) prevCs->Release();
    for (UINT i = 0; i < prevInstCount && i < 16; ++i)
        if (prevInst[i]) prevInst[i]->Release();
    if (prevCb) prevCb->Release();
    if (prevSrv) prevSrv->Release();
    if (prevUav) prevUav->Release();
}

/* TEST 870c: a found piece's positions (copied by the search itself into
   g_pos), read back without waiting, then mapped. */
void read_positions(ID3D11DeviceContext* c)
{
    if (!g_posPending || g_posPiece < 0)
        return;
    D3D11_MAPPED_SUBRESOURCE m = {};
    if (FAILED(c->Map(g_posRead, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m)))
        return;
    {
        std::lock_guard<std::mutex> lock(g_lock);
        if (g_pieces[g_posPiece].state == kRead)
            map_piece(g_posPiece, static_cast<const uint8_t*>(m.pData) + static_cast<size_t>(g_posPiece) * kMaxV * 16);
    }
    c->Unmap(g_posRead, 0);
    g_posPending = false;
    g_posPiece = -1;
}

} // namespace

void finger_skin_set_piece(int index, int vertexCount, const float* rig, const int32_t* markIdx, const float* mark)
{
    if (index < 0 || index >= kFingerPieces)
        return;
    std::lock_guard<std::mutex> lock(g_lock);
    PieceRig& p = g_pieces[index];
    p = PieceRig();
    if (vertexCount > 0 && rig != nullptr && markIdx != nullptr && mark != nullptr)
    {
        p.count = vertexCount;
        p.rig.assign(rig, rig + static_cast<size_t>(vertexCount) * 8);
        memcpy(p.markIdx, markIdx, sizeof(p.markIdx));
        memcpy(p.mark, mark, sizeof(p.mark));
        p.state = kSearch;
        p.searchSince = GetTickCount64();
        g_foundFresh = true;
    }
    ++g_rigVersion;
    bool any = false;
    for (const PieceRig& q : g_pieces)
        any |= q.count > 0;
    g_armed.store(any, std::memory_order_release);
}

void finger_skin_precompile()
{
    start_compile();
}

void finger_skin_clear()
{
    std::lock_guard<std::mutex> lock(g_lock);
    for (PieceRig& p : g_pieces)
        p = PieceRig();
    ++g_rigVersion;
    g_poseAt = 0;
    g_armed.store(false, std::memory_order_release);
}

void finger_skin_pose(const float* joints)
{
    if (joints == nullptr)
        return;
    std::lock_guard<std::mutex> lock(g_lock);
    memcpy(g_pose, joints, sizeof(g_pose));
    g_poseAt = GetTickCount64();
}

int32_t finger_skin_hits(int32_t* perPiece, int32_t n)
{
    for (int p = 0; p < kFingerPieces && p < n; ++p)
        perPiece[p] = g_hitCount[p].load(std::memory_order_relaxed);
    return g_seen.load(std::memory_order_relaxed);
}

void finger_skin_after_dispatch(ID3D11DeviceContext* c, UINT x, UINT y, UINT z, PFN_FingerDispatch raw)
{
    if (t_in || !g_armed.load(std::memory_order_acquire) || c == nullptr || raw == nullptr || y != 1 || z != 1 ||
        x == 0 || x > 512)
        return;

    ID3D11Buffer* params = nullptr;
    c->CSGetConstantBuffers(kParamsSlot, 1, &params);
    if (params == nullptr)
        return;
    D3D11_BUFFER_DESC pd = {};
    params->GetDesc(&pd);
    params->Release();
    if (pd.ByteWidth != kParamsBytes)
        return;

    g_seen.fetch_add(1, std::memory_order_relaxed);
    ID3D11Device* dev = engine_device();
    if (dev == nullptr || !prepare(dev))
        return;

    t_in = true;
    read_positions(c);

    static OursCb cb;
    bool anyReady = false, anySearch = false, fresh = false;
    {
        std::lock_guard<std::mutex> lock(g_lock);
        build_constants(dev, cb, anyReady, anySearch);
        cb.bend = g_poseAt != 0 && GetTickCount64() - g_poseAt < 500 ? 1u : 0u;
        memcpy(cb.joints, g_pose, sizeof(cb.joints));
        fresh = g_foundFresh;
        g_foundFresh = false;
    }

    ID3D11ShaderResourceView* tanSrv = nullptr;
    ID3D11UnorderedAccessView* tanUav = nullptr;
    c->CSGetShaderResources(7, 1, &tanSrv);
    c->CSGetUnorderedAccessViews(3, 1, &tanUav);
    cb.hasTangent = tanSrv != nullptr && tanUav != nullptr ? 1u : 0u;
    if (tanSrv) tanSrv->Release();
    if (tanUav) tanUav->Release();

    if ((anyReady || anySearch) && upload(c, cb))
    {
        if (anySearch)
        {
            if (fresh)
            {
                /* A new search: no claims, nearest distances at the largest float. */
                std::vector<uint32_t> init(kFingerPieces * kFoundStride / 4, 0u);
                for (int p = 0; p < kFingerPieces; ++p)
                    init[p * 16 + 10] = init[p * 16 + 11] = 0x7F7FFFFFu;
                c->UpdateSubresource(g_found, 0, nullptr, init.data(), 0, 0);
                g_foundPending = false;
            }
            run(c, g_find, g_foundUav, g_posUav, x, raw);
            read_found(c);
        }
        if (anyReady && g_rigSrv != nullptr)
        {
            run(c, g_cs, g_hitsUav, nullptr, x, raw);
            read_hits(c);
        }
    }
    t_in = false;
}

} // namespace bvr
