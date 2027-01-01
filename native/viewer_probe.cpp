#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <array>
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <thread>

namespace {
using Microsoft::WRL::ComPtr;
struct ProbeStats { unsigned changed, repeated, missed; int error; unsigned long long ageTicks; };
std::atomic<ProbeStats> stats{};
std::atomic<bool> stopping{};
std::thread worker;

HRESULT OpenOutput(HMONITOR monitor, ComPtr<IDXGIAdapter1>& adapter, ComPtr<IDXGIOutput1>& output) {
    ComPtr<IDXGIFactory1> factory;
    HRESULT result = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(result)) return result;
    for (UINT a = 0; factory->EnumAdapters1(a, adapter.ReleaseAndGetAddressOf()) == S_OK; ++a) {
        ComPtr<IDXGIOutput> current;
        for (UINT i = 0; adapter->EnumOutputs(i, current.ReleaseAndGetAddressOf()) == S_OK; ++i) {
            DXGI_OUTPUT_DESC info{};
            if (SUCCEEDED(current->GetDesc(&info)) && info.Monitor == monitor) return current.As(&output);
        }
    }
    return DXGI_ERROR_NOT_FOUND;
}

HRESULT Measure(HMONITOR monitor) {
    ComPtr<IDXGIAdapter1> adapter;
    ComPtr<IDXGIOutput1> output;
    HRESULT result = OpenOutput(monitor, adapter, output);
    if (FAILED(result)) return result;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    result = D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context);
    if (FAILED(result)) return result;
    ComPtr<IDXGIOutputDuplication> duplication;
    if (FAILED(result = output->DuplicateOutput(device.Get(), &duplication))) return result;

    constexpr UINT side = 4;
    constexpr UINT samples = side * side;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = samples;
    desc.Height = desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.Usage = D3D11_USAGE_STAGING;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Texture2D> staging;
    if (FAILED(result = device->CreateTexture2D(&desc, nullptr, &staging))) return result;

    std::array<uint32_t, samples> previous{};
    bool hasPrevious = false;
    ProbeStats snapshot{};
    while (!stopping) {
        DXGI_OUTDUPL_FRAME_INFO frame{};
        ComPtr<IDXGIResource> desktop;
        result = duplication->AcquireNextFrame(45, &frame, &desktop);
        if (result == DXGI_ERROR_WAIT_TIMEOUT) continue;
        if (FAILED(result)) return result;
        ComPtr<ID3D11Texture2D> image;
        if (frame.LastPresentTime.QuadPart && frame.AccumulatedFrames && SUCCEEDED(desktop.As(&image))) {
            D3D11_TEXTURE2D_DESC full{};
            image->GetDesc(&full);
            for (UINT y = 0; y < side; ++y) {
                for (UINT x = 0; x < side; ++x) {
                    const UINT sx = full.Width * (x + 1) / (side + 1);
                    const UINT sy = full.Height * (y + 1) / (side + 1);
                    const D3D11_BOX area{sx, sy, 0, sx + 1, sy + 1, 1};
                    context->CopySubresourceRegion(staging.Get(), 0, y * side + x, 0, 0, image.Get(), 0, &area);
                }
            }
            D3D11_MAPPED_SUBRESOURCE mapped{};
            result = context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped);
            if (SUCCEEDED(result)) {
                std::array<uint32_t, samples> colors{};
                std::memcpy(colors.data(), mapped.pData, sizeof(colors));
                context->Unmap(staging.Get(), 0);
                for (auto& pixel : colors) pixel &= 0x00ffffff;
                if (!hasPrevious || colors != previous) ++snapshot.changed;
                else ++snapshot.repeated;
                previous = colors;
                hasPrevious = true;
                snapshot.missed += frame.AccumulatedFrames - 1;
                LARGE_INTEGER now{};
                QueryPerformanceCounter(&now);
                snapshot.ageTicks = static_cast<unsigned long long>(std::max<LONGLONG>(0, now.QuadPart - frame.LastPresentTime.QuadPart));
                stats.store(snapshot);
            }
        }
        duplication->ReleaseFrame();
        if (FAILED(result)) return result;
    }
    return S_OK;
}
}

extern "C" __declspec(dllexport) ProbeStats dp_viewer_probe_stats() { return stats.load(); }

extern "C" __declspec(dllexport) void dp_viewer_probe(HMONITOR monitor) {
    stopping = true;
    if (worker.joinable()) worker.join();
    stats.store({});
    if (!monitor) return;
    stopping = false;
    try {
        worker = std::thread([monitor] {
            SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
            const auto code = Measure(monitor);
            auto snapshot = stats.load();
            snapshot.error = code;
            stats.store(snapshot);
        });
    } catch (...) {
        stats.store({0, 0, 0, E_OUTOFMEMORY, 0});
    }
}
