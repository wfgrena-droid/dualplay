#include <windows.h>
#include <audioclient.h>
#include <audioclientactivationparams.h>
#include <mmdeviceapi.h>
#include <wrl/client.h>
#include <wrl/implements.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstdlib>
#include <string>
#include <thread>

#define API extern "C" __declspec(dllexport)

namespace {
using namespace Microsoft::WRL;
struct Event {
    HANDLE handle = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    ~Event() { if (handle) CloseHandle(handle); }
};

struct Activation : RuntimeClass<RuntimeClassFlags<ClassicCom>, IActivateAudioInterfaceCompletionHandler, FtmBase> {
    Event completed;
    ComPtr<IAudioClient> client;
    HRESULT result = E_FAIL;

    HRESULT STDMETHODCALLTYPE ActivateCompleted(IActivateAudioInterfaceAsyncOperation* operation) override {
        ComPtr<IUnknown> unknown;
        const HRESULT call = operation->GetActivateResult(&result, &unknown);
        if (FAILED(call)) result = call;
        if (SUCCEEDED(result)) result = unknown.As(&client);
        SetEvent(completed.handle);
        return S_OK;
    }
};

constexpr UINT32 sampleRate = 44100;
constexpr UINT32 channels = 2;
constexpr UINT32 queueCapacity = sampleRate / 20;
constexpr UINT32 queueTarget = sampleRate / 80;
constexpr DWORD convertFormat = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
using Frame = std::array<int16_t, channels>;

struct Mirror {
    Event stop;
    std::thread worker;
    std::atomic<int> state{}, gain{100}, peak{};
    std::atomic<UINT32> queued{}, dropped{}, starved{};

    void End() {
        if (worker.joinable()) {
            SetEvent(stop.handle);
            worker.join();
        }
        state = 0;
        peak = 0;
        queued = 0;
    }

    HRESULT Run(DWORD pid, const std::wstring& endpoint) {
        auto activation = Make<Activation>();
        Event inputReady, outputReady;
        if (!activation || !activation->completed.handle || !inputReady.handle || !outputReady.handle)
            return E_OUTOFMEMORY;
        AUDIOCLIENT_ACTIVATION_PARAMS settings{};
        settings.ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK;
        settings.ProcessLoopbackParams = {pid, PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE};
        PROPVARIANT params{};
        params.vt = VT_BLOB;
        params.blob = {sizeof(settings), reinterpret_cast<BYTE*>(&settings)};
        ComPtr<IActivateAudioInterfaceAsyncOperation> operation;
        HRESULT result = ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, __uuidof(IAudioClient),
            &params, activation.Get(), &operation);
        if (FAILED(result)) return result;
        HANDLE startup[] = {stop.handle, activation->completed.handle};
        const auto ready = WaitForMultipleObjects(2, startup, FALSE, 5000);
        if (ready != WAIT_OBJECT_0 + 1) return ready == WAIT_OBJECT_0 ? S_FALSE : HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        if (FAILED(activation->result)) return activation->result;
        auto input = activation->client;
        WAVEFORMATEX format{WAVE_FORMAT_PCM, channels, sampleRate, sampleRate * sizeof(Frame), sizeof(Frame), 16, 0};
        result = input->Initialize(AUDCLNT_SHAREMODE_SHARED,
            AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK | convertFormat, 0, 0, &format, nullptr);
        if (FAILED(result)) return result;
        if (FAILED(result = input->SetEventHandle(inputReady.handle))) return result;
        ComPtr<IAudioCaptureClient> capture;
        if (FAILED(result = input->GetService(IID_PPV_ARGS(&capture)))) return result;

        ComPtr<IMMDeviceEnumerator> enumerator;
        ComPtr<IMMDevice> device;
        ComPtr<IAudioClient> output;
        ComPtr<IAudioRenderClient> render;
        if (FAILED(result = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(&enumerator)))) return result;
        if (FAILED(result = enumerator->GetDevice(endpoint.c_str(), &device))) return result;
        if (FAILED(result = device->Activate(__uuidof(IAudioClient), CLSCTX_INPROC_SERVER, nullptr, &output))) return result;
        if (FAILED(result = output->Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_EVENTCALLBACK | convertFormat,
            300000, 0, &format, nullptr))) return result;
        if (FAILED(result = output->SetEventHandle(outputReady.handle))) return result;
        if (FAILED(result = output->GetService(IID_PPV_ARGS(&render)))) return result;
        UINT32 capacity = 0;
        if (FAILED(result = output->GetBufferSize(&capacity))) return result;
        if (FAILED(result = input->Start())) return result;
        if (FAILED(result = output->Start())) { input->Stop(); return result; }
        state = 1;
        result = Pump(*capture.Get(), *output.Get(), *render.Get(), inputReady.handle, outputReady.handle, capacity);
        output->Stop();
        input->Stop();
        return result;
    }

    HRESULT Pump(IAudioCaptureClient& capture, IAudioClient& output, IAudioRenderClient& render,
        HANDLE inputReady, HANDLE outputReady, UINT32 capacity) {
        std::array<Frame, queueCapacity> queue{};
        UINT32 head = 0, size = 0;
        bool primed = false;
        HANDLE events[] = {stop.handle, inputReady, outputReady};
        while (true) {
            const auto event = WaitForMultipleObjects(3, events, FALSE, INFINITE);
            if (event == WAIT_OBJECT_0) return S_OK;
            if (event == WAIT_FAILED) return HRESULT_FROM_WIN32(GetLastError());
            HRESULT result;
            UINT32 packet = 0;
            int measured = 0;
            bool received = false;
            while (SUCCEEDED(result = capture.GetNextPacketSize(&packet)) && packet != 0) {
                BYTE* data = nullptr;
                DWORD flags = 0;
                if (FAILED(result = capture.GetBuffer(&data, &packet, &flags, nullptr, nullptr))) return result;
                const auto* frames = reinterpret_cast<const Frame*>(data);
                for (UINT32 i = 0; i < packet; ++i) {
                    if (size == queueCapacity) {
                        head = (head + 1) % queueCapacity;
                        --size;
                        ++dropped;
                    }
                    Frame frame = flags & AUDCLNT_BUFFERFLAGS_SILENT ? Frame{} : frames[i];
                    queue[(head + size++) % queueCapacity] = frame;
                    for (auto sample : frame) measured = std::max(measured, std::abs(static_cast<int>(sample)));
                }
                if (FAILED(result = capture.ReleaseBuffer(packet))) return result;
                received = true;
            }
            if (FAILED(result)) return result;
            if (received) peak = measured;
            UINT32 padding = 0;
            if (FAILED(result = output.GetCurrentPadding(&padding))) return result;
            const UINT32 outputTarget = std::min(capacity, sampleRate / 45);
            if (padding >= outputTarget) continue;
            UINT32 frames = outputTarget - padding;
            BYTE* bytes = nullptr;
            if (FAILED(result = render.GetBuffer(frames, &bytes))) return result;
            auto* destination = reinterpret_cast<Frame*>(bytes);
            primed |= size >= queueTarget;
            // Correct small clock drift in low-amplitude passages; cap queue latency even
            // if one endpoint stalls. Silence does not change routing.
            if (size > queueTarget + frames && std::abs(queue[head][0]) < 256 && std::abs(queue[head][1]) < 256) {
                head = (head + 1) % queueCapacity;
                --size;
            }
            const int volume = gain.load();
            for (UINT32 i = 0; i < frames; ++i) {
                Frame sample{};
                if (primed && size != 0) {
                    sample = queue[head];
                    head = (head + 1) % queueCapacity;
                    --size;
                } else if (primed) {
                    ++starved;
                    primed = false;
                }
                for (auto& channel : sample) channel = static_cast<int16_t>(static_cast<int>(channel) * volume / 100);
                destination[i] = sample;
            }
            queued = size + padding;
            if (FAILED(result = render.ReleaseBuffer(frames, 0))) return result;
        }
    }
};
Mirror mirror;
}

API int dp_audio_mirror(DWORD pid, const wchar_t* endpoint, int gain) {
    mirror.End();
    if (!pid) return 0;
    if (!endpoint || !*endpoint || pid == GetCurrentProcessId() || !mirror.stop.handle) return E_INVALIDARG;
    ResetEvent(mirror.stop.handle);
    mirror.gain = std::clamp(gain, 0, 100);
    mirror.dropped = mirror.starved = 0;
    try {
        mirror.worker = std::thread([pid, target = std::wstring(endpoint)] {
            const auto com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            if (FAILED(com)) { mirror.state = com; return; }
            const auto result = mirror.Run(pid, target);
            mirror.state = FAILED(result) ? result : 0;
            CoUninitialize();
        });
    } catch (...) { return E_OUTOFMEMORY; }
    return 0;
}

API void dp_audio_mirror_gain(int gain) { mirror.gain = std::clamp(gain, 0, 100); }

API int dp_audio_mirror_status(int* peak, UINT32* queued, UINT32* dropped, UINT32* starved) {
    *peak = mirror.peak.load();
    *queued = mirror.queued.load();
    *dropped = mirror.dropped.load();
    *starved = mirror.starved.load();
    return mirror.state.load();
}
