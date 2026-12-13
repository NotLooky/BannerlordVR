// Standalone experiment: identical per-eye draws, interleaved or grouped by eye.
// This does not replay Bannerlord shaders or establish that its draws can be reordered.
#include <d3d11_1.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <vector>
using Microsoft::WRL::ComPtr;

static void check(bool ok, const char* message)
{
    if (!ok) { std::fprintf(stderr, "FAIL: %s\n", message); std::exit(1); }
}
static void hr(HRESULT result, const char* message) { check(SUCCEEDED(result), message); }

// Target sizes/formats, draw count and 112-byte parameters match the Oct 18 NPC capture.
// Geometry and parameter values are synthetic; every draw uploads new parameters.
constexpr UINT width = 1770, height = 1768, draws = 364;
const DXGI_FORMAT formats[] = { DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_FORMAT_R8G8B8A8_UNORM,
    DXGI_FORMAT_R16G16_FLOAT, DXGI_FORMAT_R8G8_UNORM,
    DXGI_FORMAT_R16G16_FLOAT, DXGI_FORMAT_R8G8B8A8_UNORM };
const char shader[] = R"HLSL(
cbuffer Camera : register(b0) { float4 eye; };
cbuffer PerDraw : register(b6) { float4 drawData[7]; };
struct V { float4 p : SV_Position; float4 color : COLOR; };
V vs(uint id : SV_VertexID) {
    uint mesh = (uint)drawData[0].x, vertex = id % 96, tri = vertex / 3;
    float2 corners[3] = { float2(0,0), float2(1,0), float2(0,1) };
    float2 cell = float2(mesh % 24, (mesh / 24) % 16);
    float2 p = (cell + corners[vertex % 3] * 1.5) / float2(24,16);
    V v; v.p = float4(p * 2 - 1 + eye.xy, 0.25 + tri * 0.01, 1);
    float4 sum = 0;
    [unroll] for (uint i = 0; i < 7; ++i) sum += drawData[i];
    v.color = float4(frac(sum.rgb + tri * .07), 1);
    return v;
}
struct O { float4 a : SV_Target0; float4 b : SV_Target1; float2 c : SV_Target2;
           float2 d : SV_Target3; float2 e : SV_Target4; float4 f : SV_Target5; };
O ps(V v) {
    O o; o.a = v.color; o.b = v.color.bgra; o.c = v.color.rg;
    o.d = v.color.gb; o.e = v.color.rb; o.f = 1 - v.color; return o;
}
)HLSL";

static std::vector<unsigned char> pixels(ID3D11Device* dev, ID3D11DeviceContext* ctx,
                                         ID3D11Texture2D* texture, UINT bytesPerPixel)
{
    D3D11_TEXTURE2D_DESC d; texture->GetDesc(&d);
    d.Usage = D3D11_USAGE_STAGING; d.BindFlags = 0; d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Texture2D> staging;
    hr(dev->CreateTexture2D(&d, nullptr, &staging), "staging texture");
    ctx->CopyResource(staging.Get(), texture);
    D3D11_MAPPED_SUBRESOURCE m = {};
    hr(ctx->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &m), "read pixels");
    std::vector<unsigned char> out(size_t(d.Width) * d.Height * bytesPerPixel);
    for (UINT y = 0; y < d.Height; ++y)
        std::memcpy(out.data() + size_t(y) * d.Width * bytesPerPixel,
                    static_cast<unsigned char*>(m.pData) + size_t(y) * m.RowPitch,
                    size_t(d.Width) * bytesPerPixel);
    ctx->Unmap(staging.Get(), 0); return out;
}

int main(int argc, char** argv)
{
    check(argc == 1 || (argc == 2 && std::strcmp(argv[1], "--warp") == 0), "usage: benchmark [--warp]");
    const bool warp = argc == 2;
    ComPtr<ID3D11Device> dev; ComPtr<ID3D11DeviceContext> ctx;
    D3D_FEATURE_LEVEL level;
    hr(D3D11CreateDevice(nullptr, warp ? D3D_DRIVER_TYPE_WARP : D3D_DRIVER_TYPE_HARDWARE,
        nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, &level, &ctx), "D3D11 device");
    check(level >= D3D_FEATURE_LEVEL_11_0, "shader model 5");
    ComPtr<ID3DBlob> vsCode, psCode, errors;
    hr(D3DCompile(shader, sizeof(shader) - 1, "target-switch", nullptr, nullptr,
        "vs", "vs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &vsCode, &errors), "compile VS");
    hr(D3DCompile(shader, sizeof(shader) - 1, "target-switch", nullptr, nullptr,
        "ps", "ps_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &psCode, &errors), "compile PS");
    ComPtr<ID3D11VertexShader> vs; ComPtr<ID3D11PixelShader> ps;
    hr(dev->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), nullptr, &vs), "VS");
    hr(dev->CreatePixelShader(psCode->GetBufferPointer(), psCode->GetBufferSize(), nullptr, &ps), "PS");
    ComPtr<ID3D11Texture2D> targets[2][6], depth[2];
    ComPtr<ID3D11RenderTargetView> rtvs[2][6]; ID3D11RenderTargetView* bound[2][8] = {};
    ComPtr<ID3D11DepthStencilView> dsv[2]; ComPtr<ID3D11Buffer> camera[2];
    for (UINT eye = 0; eye < 2; ++eye) {
        D3D11_TEXTURE2D_DESC d = {};
        d.Width = width; d.Height = height; d.MipLevels = d.ArraySize = d.SampleDesc.Count = 1;
        d.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        for (UINT slot = 0; slot < 6; ++slot) {
            d.Format = formats[slot];
            hr(dev->CreateTexture2D(&d, nullptr, &targets[eye][slot]), "color target");
            hr(dev->CreateRenderTargetView(targets[eye][slot].Get(), nullptr, &rtvs[eye][slot]), "RTV");
            bound[eye][slot] = rtvs[eye][slot].Get();
        }
        d.Format = DXGI_FORMAT_R32G8X24_TYPELESS; d.BindFlags = D3D11_BIND_DEPTH_STENCIL;
        hr(dev->CreateTexture2D(&d, nullptr, &depth[eye]), "depth target");
        D3D11_DEPTH_STENCIL_VIEW_DESC dd = {};
        dd.Format = DXGI_FORMAT_D32_FLOAT_S8X24_UINT; dd.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2D;
        hr(dev->CreateDepthStencilView(depth[eye].Get(), &dd, &dsv[eye]), "DSV");
        float position[4] = { eye ? .005f : -.005f, 0, 0, 0 };
        D3D11_BUFFER_DESC cb = {}; cb.ByteWidth = sizeof(position);
        cb.Usage = D3D11_USAGE_IMMUTABLE; cb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        D3D11_SUBRESOURCE_DATA data = { position, 0, 0 };
        hr(dev->CreateBuffer(&cb, &data, &camera[eye]), "camera CB");
    }
    D3D11_RASTERIZER_DESC rd = {}; rd.FillMode = D3D11_FILL_SOLID;
    rd.CullMode = D3D11_CULL_NONE; rd.DepthClipEnable = TRUE;
    ComPtr<ID3D11RasterizerState> rs; hr(dev->CreateRasterizerState(&rd, &rs), "rasterizer");
    D3D11_DEPTH_STENCIL_DESC dd = {}; dd.DepthEnable = TRUE;
    dd.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ALL; dd.DepthFunc = D3D11_COMPARISON_GREATER_EQUAL;
    ComPtr<ID3D11DepthStencilState> ds; hr(dev->CreateDepthStencilState(&dd, &ds), "depth state");
    D3D11_VIEWPORT viewport = { 0, 0, float(width), float(height), 0, 1 };
    ctx->RSSetViewports(1, &viewport); ctx->RSSetState(rs.Get());
    ctx->OMSetDepthStencilState(ds.Get(), 0); ctx->VSSetShader(vs.Get(), nullptr, 0);
    ctx->PSSetShader(ps.Get(), nullptr, 0); ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    // Keep all versions in one upload; a separate Map per saved draw erased the gain.
    struct DrawParams { float values[28]; };
    static_assert(sizeof(DrawParams) == 112, "captured per-draw buffer size");
    constexpr UINT stride = 256; // D3D11.1 constant-buffer windows are 256-byte aligned.
    ComPtr<ID3D11DeviceContext1> ctx1; hr(ctx.As(&ctx1), "D3D11.1 context");
    D3D11_FEATURE_DATA_D3D11_OPTIONS options = {};
    hr(dev->CheckFeatureSupport(D3D11_FEATURE_D3D11_OPTIONS, &options, sizeof(options)), "D3D11.1 options");
    check(options.ConstantBufferOffsetting != FALSE, "constant-buffer windows supported");
    ComPtr<ID3D11Buffer> original, arena;
    std::vector<unsigned char> snapshots(draws * stride, 0);
    D3D11_BUFFER_DESC pd = {}; pd.ByteWidth = sizeof(DrawParams);
    pd.Usage = D3D11_USAGE_DYNAMIC; pd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    pd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    hr(dev->CreateBuffer(&pd, nullptr, &original), "shared per-draw CB");
    pd.ByteWidth = draws * stride;
    hr(dev->CreateBuffer(&pd, nullptr, &arena), "versioned per-draw arena");
    auto upload = [&](ID3D11Buffer* cb, const DrawParams& data) {
        D3D11_MAPPED_SUBRESOURCE map = {};
        hr(ctx->Map(cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &map), "upload draw parameters");
        std::memcpy(map.pData, &data, sizeof(data)); ctx->Unmap(cb, 0);
    };
    auto bindDraw = [&](ID3D11Buffer* cb) {
        ctx->VSSetConstantBuffers(6, 1, &cb); ctx->PSSetConstantBuffers(6, 1, &cb);
    };
    auto bind = [&](UINT eye) {
        ctx->OMSetRenderTargets(8, bound[eye], dsv[eye].Get());
        ID3D11Buffer* cb = camera[eye].Get(); ctx->VSSetConstantBuffers(0, 1, &cb);
    };
    UINT generation = 0;
    auto frame = [&](bool grouped, bool preserveVersions = true) {
        const float black[4] = {};
        for (UINT eye = 0; eye < 2; ++eye) {
            for (UINT slot = 0; slot < 6; ++slot) ctx->ClearRenderTargetView(bound[eye][slot], black);
            ctx->ClearDepthStencilView(dsv[eye].Get(), D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0, 0);
        }
        bind(0); bindDraw(original.Get());
        for (UINT draw = 0; draw < draws; ++draw) {
            DrawParams data;
            for (UINT lane = 0; lane < 28; ++lane)
                data.values[lane] = float((draw * 31 + lane * 17 + generation * 7) % 257) / 257;
            data.values[0] = float(draw);
            upload(original.Get(), data);
            if (grouped) {
                if (preserveVersions) std::memcpy(snapshots.data() + draw * stride, &data, sizeof(data));
            } else {
                ctx->Draw(96, 0); bind(1); ctx->Draw(96, 0); bind(0);
            }
        }
        if (grouped) {
            if (preserveVersions) {
                D3D11_MAPPED_SUBRESOURCE map = {};
                hr(ctx->Map(arena.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &map), "upload parameter arena");
                std::memcpy(map.pData, snapshots.data(), snapshots.size()); ctx->Unmap(arena.Get(), 0);
            }
            for (UINT eye = 0; eye < 2; ++eye) {
                bind(eye);
                for (UINT draw = 0; draw < draws; ++draw) {
                    if (preserveVersions) {
                        ID3D11Buffer* cb = arena.Get();
                        UINT first = draw * (stride / 16), count = stride / 16;
                        ctx1->VSSetConstantBuffers1(6, 1, &cb, &first, &count);
                        ctx1->PSSetConstantBuffers1(6, 1, &cb, &first, &count);
                    } else bindDraw(original.Get());
                    ctx->Draw(96, 0);
                }
            }
            bind(0); bindDraw(original.Get());
        }
        ctx->OMSetRenderTargets(0, nullptr, nullptr);
    };
    std::vector<unsigned char> reference[2][7];
    std::vector<unsigned char> previousGeneration;
    for (generation = 0; generation < 2; ++generation) {
        frame(false);
        for (UINT eye = 0; eye < 2; ++eye) {
            for (UINT slot = 0; slot < 6; ++slot)
                reference[eye][slot] = pixels(dev.Get(), ctx.Get(), targets[eye][slot].Get(), slot == 3 ? 2 : 4);
            reference[eye][6] = pixels(dev.Get(), ctx.Get(), depth[eye].Get(), 8);
            check(std::any_of(reference[eye][0].begin(), reference[eye][0].end(), [](unsigned char v) { return v != 0; }), "image is not empty");
        }
        check(reference[0][0] != reference[1][0], "eyes are distinct");
        check(reference[0][0] != previousGeneration, "new generation changes the image");
        previousGeneration = reference[0][0];
        frame(true, false);
        check(pixels(dev.Get(), ctx.Get(), targets[1][0].Get(), 4) != reference[1][0],
              "comparison detects stale parameters when versions are not preserved");
        frame(true);
        for (UINT eye = 0; eye < 2; ++eye) {
            for (UINT slot = 0; slot < 6; ++slot)
                check(pixels(dev.Get(), ctx.Get(), targets[eye][slot].Get(), slot == 3 ? 2 : 4) == reference[eye][slot], "color bytes identical");
            auto actual = pixels(dev.Get(), ctx.Get(), depth[eye].Get(), 8);
            for (size_t p = 0; p < actual.size(); p += 8)
                check(std::memcmp(actual.data() + p, reference[eye][6].data() + p, 5) == 0, "depth/stencil identical (padding ignored)");
        }
    }
    std::puts("PASS: two parameter generations, all 12 color and both depth/stencil targets match; eyes differ; stale-version fault detected.");
    if (warp) return 0; // Software device checks images only; its timings are not useful here.
    ComPtr<ID3D11Query> disjoint, begin, end;
    D3D11_QUERY_DESC q = { D3D11_QUERY_TIMESTAMP_DISJOINT, 0 };
    hr(dev->CreateQuery(&q, &disjoint), "disjoint query"); q.Query = D3D11_QUERY_TIMESTAMP;
    hr(dev->CreateQuery(&q, &begin), "begin query"); hr(dev->CreateQuery(&q, &end), "end query");
    LARGE_INTEGER frequency; QueryPerformanceFrequency(&frequency);
    double issueMs = 0;
    auto batch = [&](bool grouped) {
        constexpr UINT frames = 8;
        LARGE_INTEGER cpuBegin, cpuEnd;
        ctx->Begin(disjoint.Get()); ctx->End(begin.Get());
        QueryPerformanceCounter(&cpuBegin);
        for (UINT f = 0; f < frames; ++f) frame(grouped);
        QueryPerformanceCounter(&cpuEnd);
        issueMs = double(cpuEnd.QuadPart - cpuBegin.QuadPart) * 1000 / frequency.QuadPart / frames;
        ctx->End(end.Get()); ctx->End(disjoint.Get()); ctx->Flush();
        const ULONGLONG deadline = GetTickCount64() + 10000;
        auto get = [&](ID3D11Query* query, void* data, UINT size) {
            HRESULT status;
            while ((status = ctx->GetData(query, data, size, D3D11_ASYNC_GETDATA_DONOTFLUSH)) == S_FALSE) {
                check(GetTickCount64() < deadline, "GPU query timeout"); Sleep(1);
            }
            hr(status, "GPU query");
        };
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj = {}; UINT64 t0 = 0, t1 = 0;
        get(disjoint.Get(), &dj, sizeof(dj)); get(begin.Get(), &t0, sizeof(t0)); get(end.Get(), &t1, sizeof(t1));
        check(!dj.Disjoint && dj.Frequency && t1 >= t0, "valid GPU timestamps");
        return double(t1 - t0) * 1000 / dj.Frequency / frames;
    };
    for (UINT i = 0; i < 8; ++i) batch((i & 1) != 0);
    std::vector<double> savings;
    std::puts("pair,interleaved_gpu_ms,grouped_gpu_ms,saved_ms,interleaved_issue_ms,grouped_issue_ms");
    for (UINT i = 0; i < 12; ++i) {
        double a, b, cpuA, cpuB;
        if (i & 1) { b = batch(true); cpuB = issueMs; a = batch(false); cpuA = issueMs; }
        else { a = batch(false); cpuA = issueMs; b = batch(true); cpuB = issueMs; }
        savings.push_back(a - b);
        std::printf("%u,%.6f,%.6f,%.6f,%.6f,%.6f\n", i, a, b, a - b, cpuA, cpuB);
    }
    std::sort(savings.begin(), savings.end());
    std::printf("Median paired saving: %.6f ms. Synthetic workload; NOT a headset FPS prediction.\n", (savings[5] + savings[6]) * .5);
    ctx->ClearState(); ctx->Flush();
}
