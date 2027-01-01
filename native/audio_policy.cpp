// Optional Windows 11 AudioPolicyConfig ABI. It is not a public Core Audio contract.
// Slot order and endpoint device interface are independently used by EarTrumpet.
#include <windows.h>
#include <inspectable.h>
#include <roapi.h>
#include <winstring.h>
#include <mmdeviceapi.h>
#include <wrl/client.h>
#include <string>

#define API extern "C" __declspec(dllexport)

namespace {
struct __declspec(uuid("ab3d4648-e242-459f-b02f-541c70306324")) Policy : IInspectable {
    virtual HRESULT STDMETHODCALLTYPE Slot00() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot01() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot02() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot03() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot04() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot05() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot06() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot07() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot08() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot09() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot10() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot11() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot12() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot13() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot14() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot15() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot16() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot17() = 0;
    virtual HRESULT STDMETHODCALLTYPE Slot18() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetEndpoint(UINT32 pid, EDataFlow flow, ERole role, HSTRING endpoint) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetEndpoint(UINT32 pid, EDataFlow flow, ERole role, HSTRING* endpoint) = 0;
};

struct String {
    HSTRING value{};
    ~String() { WindowsDeleteString(value); }
    HRESULT set(const std::wstring& text) {
        return WindowsCreateString(text.c_str(), static_cast<UINT32>(text.size()), &value);
    }
};
constexpr auto prefix = LR"(\\?\SWD#MMDEVAPI#)";
constexpr auto suffix = L"#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

HRESULT open(Microsoft::WRL::ComPtr<Policy>& factory) {
    String name;
    auto status = name.set(L"Windows.Media.Internal.AudioPolicyConfig");
    return FAILED(status) ? status : RoGetActivationFactory(name.value, IID_PPV_ARGS(&factory));
}
}

API int dp_route_get(UINT32 pid, int role, wchar_t* buffer, int capacity) {
    if (!pid || role < 0 || role > 1 || !buffer || capacity <= 0) return E_INVALIDARG;
    buffer[0] = 0;
    try {
        Microsoft::WRL::ComPtr<Policy> factory;
        auto status = open(factory);
        if (FAILED(status)) return status;
        String endpoint;
        status = factory->GetEndpoint(pid, eRender, static_cast<ERole>(role), &endpoint.value);
        if (status == HRESULT_FROM_WIN32(ERROR_NOT_FOUND)) return S_OK;
        if (FAILED(status)) return status;
        std::wstring value = WindowsGetStringRawBuffer(endpoint.value, nullptr);
        if (value.starts_with(prefix)) value.erase(0, std::char_traits<wchar_t>::length(prefix));
        if (value.ends_with(suffix)) value.resize(value.size() - std::char_traits<wchar_t>::length(suffix));
        if (value.size() >= static_cast<size_t>(capacity)) return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
        wcscpy_s(buffer, capacity, value.c_str());
        return S_OK;
    } catch (...) { return E_FAIL; }
}

API int dp_route_set(UINT32 pid, int role, const wchar_t* endpoint) {
    if (!pid || role < 0 || role > 1 || !endpoint) return E_INVALIDARG;
    try {
        Microsoft::WRL::ComPtr<Policy> factory;
        auto status = open(factory);
        if (FAILED(status)) return status;
        String device;
        if (*endpoint) {
            status = device.set(std::wstring(prefix) + endpoint + suffix);
            if (FAILED(status)) return status;
        }
        return factory->SetEndpoint(pid, eRender, static_cast<ERole>(role), device.value);
    } catch (...) { return E_FAIL; }
}