#include <windows.h>
#include <mmdeviceapi.h>
#include <audiopolicy.h>
#include <endpointvolume.h>
#include <functiondiscoverykeys_devpkey.h>
#include <wrl/client.h>
#include <wrl/implements.h>
#include <atomic>
#include <map>
#include <string>

#define API extern "C" __declspec(dllexport)

namespace {
using Microsoft::WRL::ComPtr;
struct AudioItem {
    wchar_t id[384], name[192], endpoint[256];
    DWORD pid;
    int kind, active, muted;
    float peak;
};

struct SavedMute {
    ComPtr<ISimpleAudioVolume> volume;
    BOOL muted;
};
std::map<std::wstring, SavedMute> mutedSessions;

struct AudioNotice : Microsoft::WRL::RuntimeClass<
    Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>, IMMNotificationClient> {
    std::atomic<HWND> receiver{};
    HRESULT notify() {
        if (const auto window = receiver.load()) PostMessageW(window, WM_APP + 40, 0, 0);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnDeviceStateChanged(LPCWSTR, DWORD) override { return notify(); }
    HRESULT STDMETHODCALLTYPE OnDeviceAdded(LPCWSTR) override { return notify(); }
    HRESULT STDMETHODCALLTYPE OnDeviceRemoved(LPCWSTR) override { return notify(); }
    HRESULT STDMETHODCALLTYPE OnDefaultDeviceChanged(EDataFlow flow, ERole, LPCWSTR) override {
        return flow == eRender ? notify() : S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnPropertyValueChanged(LPCWSTR, const PROPERTYKEY) override { return S_OK; }
};

ComPtr<IMMDeviceEnumerator> watched;
ComPtr<AudioNotice> notice;

struct CoString {
    LPWSTR value{};
    ~CoString() { CoTaskMemFree(value); }
};

struct Property {
    PROPVARIANT value{};
    ~Property() { PropVariantClear(&value); }
};
}

API int dp_audio_watch(HWND window) {
    if (notice) {
        notice->receiver.store(nullptr);
        watched->UnregisterEndpointNotificationCallback(notice.Get());
        notice.Reset();
        watched.Reset();
    }
    if (!window) return S_OK;
    auto status = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&watched));
    if (FAILED(status)) return status;
    notice = Microsoft::WRL::Make<AudioNotice>();
    if (!notice) { watched.Reset(); return E_OUTOFMEMORY; }
    notice->receiver.store(window);
    status = watched->RegisterEndpointNotificationCallback(notice.Get());
    if (FAILED(status)) { notice.Reset(); watched.Reset(); }
    return status;
}

API int dp_audio_devices(AudioItem* output, int capacity) {
    ComPtr<IMMDeviceEnumerator> enumerator;
    HRESULT status = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&enumerator));
    if (FAILED(status)) return status;
    ComPtr<IMMDeviceCollection> devices;
    status = enumerator->EnumAudioEndpoints(eRender, DEVICE_STATEMASK_ALL, &devices);
    if (FAILED(status)) return status;
    UINT count = 0;
    devices->GetCount(&count);
    int total = 0;
    for (UINT i = 0; i < count && total < capacity; ++i) {
        ComPtr<IMMDevice> device;
        DWORD state = 0;
        if (FAILED(devices->Item(i, &device)) || FAILED(device->GetState(&state))) continue;
        auto& item = output[total++];
        item = {};
        item.active = static_cast<int>(state);
        ComPtr<IPropertyStore> store;
        Property name;
        if (SUCCEEDED(device->OpenPropertyStore(STGM_READ, &store)) &&
            SUCCEEDED(store->GetValue(PKEY_Device_FriendlyName, &name.value)) && name.value.vt == VT_LPWSTR)
            wcsncpy_s(item.name, name.value.pwszVal, _TRUNCATE);
    }
    return total;
}

API int dp_audio_items(AudioItem* output, int capacity) {
    ComPtr<IMMDeviceEnumerator> enumerator;
    auto status = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator));
    if (FAILED(status)) return status;
    ComPtr<IMMDeviceCollection> devices;
    status = enumerator->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, &devices);
    if (FAILED(status)) return status;
    UINT deviceCount{};
    devices->GetCount(&deviceCount);
    int index{};
    for (UINT deviceIndex = 0; deviceIndex < deviceCount && index < capacity; ++deviceIndex) {
        ComPtr<IMMDevice> device;
        CoString deviceId;
        if (FAILED(devices->Item(deviceIndex, &device)) || FAILED(device->GetId(&deviceId.value))) continue;
        auto& endpoint = output[index++];
        endpoint = {};
        wcsncpy_s(endpoint.id, deviceId.value, _TRUNCATE);
        ComPtr<IPropertyStore> store;
        Property name;
        if (SUCCEEDED(device->OpenPropertyStore(STGM_READ, &store)) &&
            SUCCEEDED(store->GetValue(PKEY_Device_FriendlyName, &name.value)) && name.value.vt == VT_LPWSTR)
            wcsncpy_s(endpoint.name, name.value.pwszVal, _TRUNCATE);

        ComPtr<IAudioSessionManager2> manager;
        ComPtr<IAudioSessionEnumerator> sessions;
        if (FAILED(device->Activate(__uuidof(IAudioSessionManager2), CLSCTX_ALL, nullptr,
            reinterpret_cast<void**>(manager.GetAddressOf()))) || FAILED(manager->GetSessionEnumerator(&sessions))) continue;
        int sessionCount{};
        sessions->GetCount(&sessionCount);
        for (int sessionIndex = 0; sessionIndex < sessionCount && index < capacity; ++sessionIndex) {
            ComPtr<IAudioSessionControl> control;
            ComPtr<IAudioSessionControl2> identity;
            CoString sessionId;
            DWORD pid{};
            AudioSessionState state{};
            if (FAILED(sessions->GetSession(sessionIndex, &control)) ||
                FAILED(control.As(&identity)) || FAILED(identity->GetProcessId(&pid)) || !pid ||
                FAILED(identity->GetSessionInstanceIdentifier(&sessionId.value)) ||
                FAILED(control->GetState(&state)) || state == AudioSessionStateExpired) continue;
            auto& session = output[index++];
            session = {};
            session.kind = 1;
            session.pid = pid;
            session.active = state == AudioSessionStateActive;
            wcsncpy_s(session.id, sessionId.value, _TRUNCATE);
            wcsncpy_s(session.endpoint, deviceId.value, _TRUNCATE);
            CoString title;
            if (SUCCEEDED(control->GetDisplayName(&title.value)) && title.value)
                wcsncpy_s(session.name, title.value, _TRUNCATE);
            ComPtr<ISimpleAudioVolume> volume;
            BOOL muted{};
            if (SUCCEEDED(control.As(&volume))) volume->GetMute(&muted);
            session.muted = muted != FALSE;
            ComPtr<IAudioMeterInformation> meter;
            if (session.active && SUCCEEDED(control.As(&meter))) meter->GetPeakValue(&session.peak);
        }
    }
    return index;
}

API int dp_mute_session(const wchar_t* endpoint, const wchar_t* identifier) {
    if (mutedSessions.contains(identifier)) return S_OK;
    ComPtr<IMMDeviceEnumerator> enumerator;
    auto status = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator));
    if (FAILED(status)) return status;
    ComPtr<IMMDevice> device;
    status = enumerator->GetDevice(endpoint, &device);
    if (FAILED(status)) return status;
    ComPtr<IAudioSessionManager2> manager;
    status = device->Activate(__uuidof(IAudioSessionManager2), CLSCTX_ALL, nullptr,
        reinterpret_cast<void**>(manager.GetAddressOf()));
    if (FAILED(status)) return status;
    ComPtr<IAudioSessionEnumerator> sessions;
    status = manager->GetSessionEnumerator(&sessions);
    if (FAILED(status)) return status;
    int count{};
    sessions->GetCount(&count);
    for (int i = 0; i < count; ++i) {
        ComPtr<IAudioSessionControl> control;
        ComPtr<IAudioSessionControl2> identity;
        CoString sessionId;
        if (FAILED(sessions->GetSession(i, &control)) || FAILED(control.As(&identity)) ||
            FAILED(identity->GetSessionInstanceIdentifier(&sessionId.value)) || !sessionId.value ||
            wcscmp(identifier, sessionId.value) != 0) continue;
        SavedMute saved{};
        status = control.As(&saved.volume);
        if (FAILED(status)) return status;
        status = saved.volume->GetMute(&saved.muted);
        if (FAILED(status) || saved.muted) return status;
        auto entry = mutedSessions.emplace(identifier, saved).first;
        status = saved.volume->SetMute(TRUE, nullptr);
        if (FAILED(status)) mutedSessions.erase(entry);
        return status;
    }
    return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
}

API void dp_restore_audio() {
    for (const auto& entry : mutedSessions) {
        BOOL current{};
        if (SUCCEEDED(entry.second.volume->GetMute(&current)) && current)
            entry.second.volume->SetMute(entry.second.muted, nullptr);
    }
    mutedSessions.clear();
}
