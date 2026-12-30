#pragma once

#include <d3d11.h>
#include <dxgi.h>

namespace bvr {

enum class GpuVendor : UINT
{
    Unknown = 0,
    AMD     = 0x1002,
    NVIDIA  = 0x10DE,
    Intel   = 0x8086
};

inline GpuVendor get_gpu_vendor(ID3D11Device* dev)
{
    if (dev == nullptr)
        return GpuVendor::Unknown;

    IDXGIDevice* dxgiDevice = nullptr;

    if (FAILED(dev->QueryInterface(IID_PPV_ARGS(&dxgiDevice))))
        return GpuVendor::Unknown;

    IDXGIAdapter* adapter = nullptr;
    HRESULT hr = dxgiDevice->GetAdapter(&adapter);
    dxgiDevice->Release();

    if (FAILED(hr))
        return GpuVendor::Unknown;

    DXGI_ADAPTER_DESC desc = {};
    hr = adapter->GetDesc(&desc);
    adapter->Release();

    return SUCCEEDED(hr)
        ? static_cast<GpuVendor>(desc.VendorId)
        : GpuVendor::Unknown;
}

} // namespace bvr