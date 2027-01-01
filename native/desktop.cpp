#include <windows.h>
#include <appmodel.h>
#include <shobjidl.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Metadata.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Security.Authorization.AppCapabilityAccess.h>

#define API extern "C" __declspec(dllexport)

namespace {
using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Security::Authorization::AppCapabilityAccess;
using winrt::Windows::Foundation::AsyncStatus;
winrt::Windows::Foundation::IAsyncOperation<AppCapabilityAccessStatus> pending{nullptr};
bool allowedThisRun{};

bool supported() {
    UINT32 length{};
    return GetCurrentPackageFullName(&length, nullptr) == ERROR_INSUFFICIENT_BUFFER &&
        winrt::Windows::Foundation::Metadata::ApiInformation::IsPropertyPresent(
            L"Windows.Graphics.Capture.GraphicsCaptureSession", L"IsBorderRequired");
}
}

API int dp_border_access(int request) {
    try {
        if (!supported()) return 0;
        if (pending) {
            if (pending.Status() == AsyncStatus::Started) return 2;
            auto completed = std::exchange(pending, nullptr);
            allowedThisRun = completed.Status() == AsyncStatus::Completed &&
                completed.GetResults() == AppCapabilityAccessStatus::Allowed;
            return allowedThisRun ? 3 : 4;
        }
        // The user can retry in Settings, including after resetting the privacy setting.
        if (request) {
            pending = GraphicsCaptureAccess::RequestAccessAsync(GraphicsCaptureAccessKind::Borderless);
            return 2;
        }
        try {
            auto state = AppCapability::Create(L"graphicsCaptureWithoutBorder").CheckAccess();
            if (state == AppCapabilityAccessStatus::Allowed) return 3;
            if (state == AppCapabilityAccessStatus::DeniedBySystem || state == AppCapabilityAccessStatus::DeniedByUser) {
                allowedThisRun = false;
                return 4;
            }
        } catch (...) {}
        return allowedThisRun ? 3 : 1;
    } catch (...) { pending = nullptr; return 0; }
}

API int dp_wallpaper(const wchar_t* id, int x, int y, wchar_t* path, int capacity) {
    if (!path || capacity <= 0) return 0;
    path[0] = 0;
    winrt::com_ptr<IDesktopWallpaper> desktop;
    if (FAILED(CoCreateInstance(__uuidof(DesktopWallpaper), nullptr, CLSCTX_ALL, IID_PPV_ARGS(desktop.put()))))
        return 0;
    UINT count{};
    desktop->GetMonitorDevicePathCount(&count);
    for (UINT i = 0; i < count; ++i) {
        LPWSTR device{};
        if (FAILED(desktop->GetMonitorDevicePathAt(i, &device)) || !device) continue;
        RECT rect{};
        const bool same = _wcsicmp(id, device) == 0 ||
            (desktop->GetMonitorRECT(device, &rect) == S_OK && rect.left == x && rect.top == y);
        LPWSTR file{};
        const bool found = same && SUCCEEDED(desktop->GetWallpaper(device, &file)) && file && *file;
        if (found) wcsncpy_s(path, capacity, file, _TRUNCATE);
        CoTaskMemFree(file);
        CoTaskMemFree(device);
        if (same) return found;
    }
    return 0;
}
