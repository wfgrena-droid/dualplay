#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <dxgi1_3.h>
#include <dxgi1_6.h>
#include <thread>
#include <d3dcompiler.h>
#include <objidl.h>
#include <gdiplus.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <memory>
#include <mutex>

#define API extern "C" __declspec(dllexport)

namespace {
using namespace winrt;
using namespace winrt::Windows::Graphics;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;
using Clock = std::chrono::steady_clock;
constexpr auto swapFormat = DXGI_FORMAT_B8G8R8A8_UNORM;
constexpr auto captureFormat = DirectXPixelFormat::B8G8R8A8UIntNormalized;

constexpr char shader[] = R"(
struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; };
Vertex vs(uint id : SV_VertexID) {
    Vertex result;
    result.uv = float2((id << 1) & 2, id & 2);
    result.position = float4(result.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return result;
}
Texture2D image : register(t0);
SamplerState sampleLinear : register(s0);
float4 ps(Vertex vertex) : SV_Target {
    return float4(image.Sample(sampleLinear, vertex.uv).rgb, 1);
}
)";

struct Stats {
    int width{}, height{}, captured{}, displayed{}, skipped{}, error{}, state{};
};

struct Quality {
    int backlog{}, busy{}, repeatedTimestamp{}, direct{}, session{};
};
struct Cadence {
    int unique{}, limited{}, intervalStatus{}, requestedFps{}, viewerHz{}, waitable{};
    int64_t previousCapture{}, previousPresent{};
};
std::atomic<int> nextSession{};
struct BorderDetails { int requested{}, setResult{}, fallbackCause{}; };
BorderDetails lastBorder;

struct Backdrop {
    HBITMAP bitmap{};
    void* bits{};
    int width{}, height{};
    ~Backdrop() { if (bitmap) DeleteObject(bitmap); }

    void load(const wchar_t* path, int w, int h) {
        if (!path || !*path || w > 8192 || h > 8192) return;
        ULONG_PTR token{};
        Gdiplus::GdiplusStartupInput input;
        if (Gdiplus::GdiplusStartup(&token, &input, nullptr) != Gdiplus::Ok) return;
        {
            Gdiplus::Bitmap image(path);
            if (image.GetLastStatus() == Gdiplus::Ok && image.GetWidth() && image.GetHeight()) {
                BITMAPINFO info{};
                info.bmiHeader = {sizeof(BITMAPINFOHEADER), w, -h, 1, 32, BI_RGB};
                bitmap = CreateDIBSection(nullptr, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
                if (bitmap) {
                    Gdiplus::Bitmap surface(w, h, w * 4, PixelFormat32bppRGB, static_cast<BYTE*>(bits));
                    Gdiplus::Graphics graphics(&surface);
                    graphics.Clear(Gdiplus::Color(255, 0, 0, 0));
                    graphics.SetInterpolationMode(Gdiplus::InterpolationModeHighQualityBicubic);
                    const double scale = std::max(static_cast<double>(w) / image.GetWidth(),
                        static_cast<double>(h) / image.GetHeight());
                    width = w;
                    height = h;
                    const int imageWidth = static_cast<int>(image.GetWidth() * scale + .5);
                    const int imageHeight = static_cast<int>(image.GetHeight() * scale + .5);
                    graphics.DrawImage(&image, (w - imageWidth) / 2, (h - imageHeight) / 2, imageWidth, imageHeight);
                }
            }
        }
        Gdiplus::GdiplusShutdown(token);
    }

    void paint(HDC target, const RECT& area) const {
        if (!bitmap) {
            FillRect(target, &area, static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH)));
            return;
        }
        const auto memory = CreateCompatibleDC(target);
        const auto previous = SelectObject(memory, bitmap);
        BitBlt(target, 0, 0, width, height, memory, 0, 0, SRCCOPY);
        SelectObject(memory, previous);
        DeleteDC(memory);
    }
};

LRESULT CALLBACK surfaceProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam) {
    switch (message) {
    case WM_NCCREATE:
        SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(
            reinterpret_cast<CREATESTRUCTW*>(lParam)->lpCreateParams));
        break;
    case WM_MOUSEACTIVATE: return MA_NOACTIVATEANDEAT;
    case WM_ERASEBKGND: return 1;
    case WM_PAINT: {
        PAINTSTRUCT paint{};
        const auto dc = BeginPaint(window, &paint);
        const auto background = reinterpret_cast<const Backdrop*>(GetWindowLongPtrW(window, GWLP_USERDATA));
        if (background) background->paint(dc, paint.rcPaint);
        EndPaint(window, &paint);
        return 0;
    }
    default: break;
    }
    return DefWindowProcW(window, message, wParam, lParam);
}

struct Projection : std::enable_shared_from_this<Projection> {
    HWND window{}, source{};
    int fps{};
    int viewerHz{};
    HANDLE frameReady{};
    bool black{};
    bool stopping{};
    std::mutex mutex;
    Stats stats;
    std::atomic<Stats> snapshot{};
    Quality quality;
    std::atomic<Quality> qualitySnapshot{};
    Cadence cadence;
    std::atomic<Cadence> cadenceSnapshot{};
    int64_t lastTimestamp{};
    std::atomic<bool> minimizeQueued{};
    Clock::time_point lastPresent{};
    Clock::time_point nextPresent{};
    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    com_ptr<IDXGISwapChain1> swap;
    com_ptr<ID3D11RenderTargetView> renderTarget;
    com_ptr<ID3D11Texture2D> texture;
    com_ptr<ID3D11ShaderResourceView> image;
    Backdrop background;
    com_ptr<ID3D11Texture2D> backgroundTexture;
    com_ptr<ID3D11VertexShader> vertex;
    com_ptr<ID3D11PixelShader> pixel;
    com_ptr<ID3D11SamplerState> sampler;
    UINT width{}, height{};
    SizeInt32 poolSize{};
    IDirect3DDevice captureDevice{nullptr};
    Direct3D11CaptureFramePool pool{nullptr};
    GraphicsCaptureItem item{nullptr};
    GraphicsCaptureSession session{nullptr};
    event_token frameToken{}, closedToken{};
    std::jthread duplicationWorker;

    void setupWindow(int x, int y, int w, int h) {
        const auto instance = GetModuleHandleW(nullptr);
        WNDCLASSW cls{};
        cls.lpfnWndProc = surfaceProc;
        cls.hInstance = instance;
        cls.lpszClassName = L"DualPlay.Projection";
        cls.hCursor = LoadCursorW(nullptr, IDC_ARROW);
        if (!RegisterClassW(&cls) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS) throw_last_error();
        window = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST, cls.lpszClassName,
            L"DualPlay · Viewer", WS_POPUP, x, y, w, h, nullptr, nullptr, instance, &background);
        if (!window) throw_last_error();
        ShowWindow(window, SW_SHOWNOACTIVATE);
        UpdateWindow(window);
    }

    void setupGraphics(int w, int h) {
        check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, device.put(), nullptr, context.put()));
        auto dxgi = device.as<IDXGIDevice>();
        com_ptr<::IInspectable> inspectable;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.get(), inspectable.put()));
        captureDevice = inspectable.as<IDirect3DDevice>();
        com_ptr<IDXGIAdapter> adapter;
        check_hresult(dxgi->GetAdapter(adapter.put()));
        com_ptr<IDXGIFactory2> factory;
        check_hresult(adapter->GetParent(IID_PPV_ARGS(factory.put())));
        width = static_cast<UINT>(w);
        height = static_cast<UINT>(h);
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = width;
        desc.Height = height;
        desc.Format = swapFormat;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = 2;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        if (fps > 60) desc.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
        if (desc.Flags && FAILED(factory->CreateSwapChainForHwnd(device.get(), window, &desc, nullptr, nullptr, swap.put())))
            desc.Flags = 0;
        if (!swap)
            check_hresult(factory->CreateSwapChainForHwnd(device.get(), window, &desc, nullptr, nullptr, swap.put()));
        if (desc.Flags) {
            auto chain = swap.try_as<IDXGISwapChain2>();
            if (chain && SUCCEEDED(chain->SetMaximumFrameLatency(1))) frameReady = chain->GetFrameLatencyWaitableObject();
        }
        factory->MakeWindowAssociation(window, DXGI_MWA_NO_ALT_ENTER);
        com_ptr<ID3D11Texture2D> buffer;
        check_hresult(swap->GetBuffer(0, IID_PPV_ARGS(buffer.put())));
        check_hresult(device->CreateRenderTargetView(buffer.get(), nullptr, renderTarget.put()));
        auto vs = compile("vs", "vs_4_0");
        auto ps = compile("ps", "ps_4_0");
        check_hresult(device->CreateVertexShader(vs->GetBufferPointer(), vs->GetBufferSize(), nullptr, vertex.put()));
        check_hresult(device->CreatePixelShader(ps->GetBufferPointer(), ps->GetBufferSize(), nullptr, pixel.put()));
        D3D11_SAMPLER_DESC settings{};
        settings.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        settings.AddressU = settings.AddressV = settings.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        settings.ComparisonFunc = D3D11_COMPARISON_NEVER;
        check_hresult(device->CreateSamplerState(&settings, sampler.put()));
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(vertex.get(), nullptr, 0);
        context->PSSetShader(pixel.get(), nullptr, 0);
        auto sampling = sampler.get();
        context->PSSetSamplers(0, 1, &sampling);
        if (background.bits) {
            D3D11_TEXTURE2D_DESC picture{};
            picture.Width = width;
            picture.Height = height;
            picture.MipLevels = picture.ArraySize = picture.SampleDesc.Count = 1;
            picture.Format = swapFormat;
            picture.Usage = D3D11_USAGE_IMMUTABLE;
            D3D11_SUBRESOURCE_DATA data{background.bits, width * 4, 0};
            device->CreateTexture2D(&picture, &data, backgroundTexture.put());
        }
        clear();
    }

    static com_ptr<ID3DBlob> compile(const char* entry, const char* profile) {
        com_ptr<ID3DBlob> blob;
        check_hresult(D3DCompile(shader, sizeof(shader) - 1, nullptr, nullptr, nullptr,
            entry, profile, D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, blob.put(), nullptr));
        return blob;
    }

    void start(HWND target, HMONITOR monitor, int limit, int refresh, int x, int y, int w, int h,
        const wchar_t* wallpaper, bool borderless, bool duplicate = false, int renderHeight = 0) {
        source = target;
        fps = limit;
        viewerHz = refresh;
        cadence.requestedFps = fps;
        cadence.viewerHz = refresh;
        if (w <= 0 || h <= 0) throw hresult_invalid_argument();
        background.load(wallpaper, w, h);
        setupWindow(x, y, w, h);
        if (!source && !monitor) {
            stats.state = 1;
            snapshot.store(stats, std::memory_order_relaxed);
            return;
        }
        if (!duplicate && !GraphicsCaptureSession::IsSupported()) throw hresult_error(E_NOTIMPL);
        if (source && !IsWindow(source)) throw hresult_error(HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE));
        if (renderHeight > 0 && h > renderHeight)
            setupGraphics(MulDiv(w, renderHeight, h), renderHeight);
        else
            setupGraphics(w, h);
        if (duplicate) {
            startDuplication(monitor);
            return;
        }
        const auto interop = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        if (source) {
            check_hresult(interop->CreateForWindow(source, guid_of<GraphicsCaptureItem>(), put_abi(item)));
        } else {
            check_hresult(interop->CreateForMonitor(monitor, guid_of<GraphicsCaptureItem>(), put_abi(item)));
        }
        poolSize = item.Size();
        if (poolSize.Width <= 0 || poolSize.Height <= 0) throw hresult_invalid_argument();
        pool = Direct3D11CaptureFramePool::CreateFreeThreaded(captureDevice, captureFormat, 2, poolSize);
        const auto weak = weak_from_this();
        closedToken = item.Closed([weak](auto&&, auto&&) {
            if (auto projection = weak.lock()) projection->lost();
        });
        frameToken = pool.FrameArrived([weak](auto const& sender, auto&&) {
            if (auto projection = weak.lock()) projection->frame(sender);
        });
        session = pool.CreateCaptureSession(item);
        configureSession();
        lastBorder.requested = borderless ? 1 : 0;
        if (borderless) {
            try { session.IsBorderRequired(false); }
            catch (...) { lastBorder.setResult = to_hresult(); }
        }
        stats.state = 2;
        snapshot.store(stats, std::memory_order_relaxed);
        quality.session = ++nextSession;
        qualitySnapshot.store(quality, std::memory_order_relaxed);
        cadence.waitable = frameReady ? 1 : 0;
        cadenceSnapshot.store(cadence, std::memory_order_relaxed);
        try {
            session.StartCapture();
        } catch (...) {
            if (!borderless) throw;
            lastBorder.fallbackCause = to_hresult();
            // Consent can be revoked between configuring and starting a session.
            try { session.Close(); } catch (...) {}
            session = pool.CreateCaptureSession(item);
            configureSession();
            {
                std::lock_guard lock(mutex);
                quality.session = ++nextSession;
                qualitySnapshot.store(quality, std::memory_order_relaxed);
                cadenceSnapshot.store(cadence, std::memory_order_relaxed);
            }
            session.StartCapture();
        }
    }

    void configureSession() {
        session.IsCursorCaptureEnabled(false);
        if (fps <= 60) return;
        try {
            auto tuning = session.try_as<IGraphicsCaptureSession5>();
            if (!tuning) { cadence.intervalStatus = E_NOINTERFACE; return; }
            tuning.MinUpdateInterval(winrt::Windows::Foundation::TimeSpan{});
            cadence.intervalStatus = 1;
        } catch (...) { cadence.intervalStatus = to_hresult(); }
    }

    bool countCapture(Direct3D11CaptureFrame const& frame) {
        ++stats.captured;
        const auto time = frame.SystemRelativeTime().count();
        if (time && time == lastTimestamp) { ++quality.repeatedTimestamp; return false; }
        if (time) { ++cadence.unique; cadence.previousCapture = time; }
        lastTimestamp = time;
        return true;
    }

    void clear() {
        if (renderTarget && !black) {
            constexpr float color[]{0, 0, 0, 1};
            if (backgroundTexture) {
                com_ptr<ID3D11Resource> target;
                renderTarget->GetResource(target.put());
                context->OMSetRenderTargets(0, nullptr, nullptr);
                context->CopyResource(target.get(), backgroundTexture.get());
            } else {
                context->ClearRenderTargetView(renderTarget.get(), color);
            }
            check_hresult(swap->Present(1, 0));
        }
        black = true;
    }

    void fail(HRESULT error) noexcept {
        stats.error = error;
        stats.state = 4;
        try { clear(); } catch (...) {
            // Release the invalid swap chain so the window can paint a solid black background.
            context = nullptr;
            renderTarget = nullptr;
            swap = nullptr;
            InvalidateRect(window, nullptr, FALSE);
        }
    }

    void lost() noexcept {
        std::lock_guard lock(mutex);
        if (stopping) return;
        stats.state = 3;
        try { clear(); } catch (...) { fail(to_hresult()); }
        snapshot.store(stats, std::memory_order_relaxed);
    }

    void frame(const Direct3D11CaptureFramePool& sender) noexcept {
        std::lock_guard lock(mutex);
        if (stopping || stats.state == 3 || stats.state == 4) return;
        struct Publish {
            std::atomic<Stats>& output;
            const Stats& stats;
            std::atomic<Quality>& qualityOutput;
            const Quality& quality;
            std::atomic<Cadence>& cadenceOutput;
            const Cadence& cadence;
            ~Publish() {
                output.store(stats, std::memory_order_relaxed);
                qualityOutput.store(quality, std::memory_order_relaxed);
                cadenceOutput.store(cadence, std::memory_order_relaxed);
            }
        } publish{snapshot, stats, qualitySnapshot, quality, cadenceSnapshot, cadence};
        try {
            auto frame = sender.TryGetNextFrame();
            if (!frame) return;
            bool unique = countCapture(frame);
            // The pool has two buffers. Prefer a newer completed frame over queued work.
            if (auto newer = sender.TryGetNextFrame()) {
                frame.Close();
                frame = std::move(newer);
                unique = countCapture(frame);
                ++stats.skipped;
                ++quality.backlog;
            }
            if (fps > 60 && !unique) { ++stats.skipped; return; }
            const auto size = frame.ContentSize();
            if (source && IsIconic(source)) {
                ++stats.skipped;
                stats.state = 5;
                clear();
                return;
            }
            stats.state = 2;
            if (size.Width <= 0 || size.Height <= 0) {
                ++stats.skipped;
                clear();
                return;
            }
            if (size.Width != poolSize.Width || size.Height != poolSize.Height) {
                ++stats.skipped;
                frame.Close();
                clear();
                sender.Recreate(captureDevice, captureFormat, 2, size);
                poolSize = size;
                image = nullptr;
                texture = nullptr;
                return;
            }
            const auto now = Clock::now();
            constexpr auto tolerance = std::chrono::microseconds(950);
            const bool softwareCap = fps > 60 && (viewerHz <= 0 || fps < viewerHz);
            if (!canPresent(now, softwareCap, tolerance)) return;
            auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            com_ptr<ID3D11Texture2D> incoming;
            check_hresult(access->GetInterface(IID_PPV_ARGS(incoming.put())));
            render(incoming.get(), size, now, softwareCap, tolerance);
        } catch (...) { fail(to_hresult()); }
    }

    bool canPresent(Clock::time_point now, bool softwareCap, std::chrono::microseconds tolerance) {
        if ((fps > 0 && fps <= 60 && lastPresent.time_since_epoch().count() &&
            now - lastPresent < std::chrono::duration<double>(0.95 / fps)) ||
            (softwareCap && now + tolerance < nextPresent)) {
            ++cadence.limited;
            ++stats.skipped;
            return false;
        }
        if (frameReady && WaitForSingleObject(frameReady, 0) != WAIT_OBJECT_0) {
            ++stats.skipped;
            ++quality.busy;
            return false;
        }
        return true;
    }

    void render(ID3D11Texture2D* incoming, SizeInt32 size, Clock::time_point now,
        bool softwareCap, std::chrono::microseconds tolerance) {
        D3D11_TEXTURE2D_DESC desc{};
        incoming->GetDesc(&desc);
        const auto w = static_cast<UINT>(size.Width);
        const auto h = static_cast<UINT>(size.Height);
        if (w > desc.Width || h > desc.Height) {
            ++stats.skipped;
            clear();
            return;
        }
        com_ptr<ID3D11ShaderResourceView> directView;
        if ((desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) && desc.Width == w && desc.Height == h &&
            desc.Format == swapFormat && desc.ArraySize == 1 && desc.SampleDesc.Count == 1)
            device->CreateShaderResourceView(incoming, nullptr, directView.put());
        if (!directView && !texture) {
            D3D11_TEXTURE2D_DESC copy{};
            copy.Width = w;
            copy.Height = h;
            copy.MipLevels = copy.ArraySize = copy.SampleDesc.Count = 1;
            copy.Format = swapFormat;
            copy.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            check_hresult(device->CreateTexture2D(&copy, nullptr, texture.put()));
            check_hresult(device->CreateShaderResourceView(texture.get(), nullptr, image.put()));
        }
        if (!directView) {
            D3D11_BOX region{0, 0, 0, w, h, 1};
            context->CopySubresourceRegion(texture.get(), 0, 0, 0, 0, incoming, 0, &region);
        }
        const auto scale = std::min(static_cast<float>(width) / w, static_cast<float>(height) / h);
        const auto drawWidth = w * scale;
        const auto drawHeight = h * scale;
        D3D11_VIEWPORT viewport{(width - drawWidth) / 2, (height - drawHeight) / 2, drawWidth, drawHeight, 0, 1};
        constexpr float color[]{0, 0, 0, 1};
        auto target = renderTarget.get();
        context->OMSetRenderTargets(1, &target, nullptr);
        if (drawWidth < width - .01f || drawHeight < height - .01f)
            context->ClearRenderTargetView(target, color);
        context->RSSetViewports(1, &viewport);
        auto view = directView ? directView.get() : image.get();
        context->PSSetShaderResources(0, 1, &view);
        context->Draw(3, 0);
        ID3D11ShaderResourceView* empty{};
        context->PSSetShaderResources(0, 1, &empty);
        const auto presented = swap->Present(1, DXGI_PRESENT_DO_NOT_WAIT);
        if (presented == DXGI_ERROR_WAS_STILL_DRAWING || presented == DXGI_STATUS_OCCLUDED) {
            ++stats.skipped;
            ++quality.busy;
            return;
        }
        check_hresult(presented);
        black = false;
        lastPresent = now;
        if (softwareCap) {
            const auto period = std::chrono::duration_cast<Clock::duration>(std::chrono::duration<double>(1.0 / fps));
            nextPresent = std::max(nextPresent + period, now + period - tolerance);
        }
        cadence.previousPresent = std::chrono::duration_cast<std::chrono::microseconds>(now.time_since_epoch()).count();
        stats.width = size.Width;
        stats.height = size.Height;
        ++stats.displayed;
        if (directView) ++quality.direct;
    }

    com_ptr<IDXGIOutputDuplication> openDuplication(HMONITOR monitor) {
        auto dxgi = device.as<IDXGIDevice>();
        com_ptr<IDXGIAdapter> adapter;
        check_hresult(dxgi->GetAdapter(adapter.put()));
        for (UINT index = 0;; ++index) {
            com_ptr<IDXGIOutput> output;
            const auto result = adapter->EnumOutputs(index, output.put());
            if (result == DXGI_ERROR_NOT_FOUND) throw hresult_error(result);
            check_hresult(result);
            DXGI_OUTPUT_DESC desc{};
            check_hresult(output->GetDesc(&desc));
            if (desc.Monitor != monitor) continue;
            auto out6 = output.as<IDXGIOutput6>();
            DXGI_OUTPUT_DESC1 colors{};
            check_hresult(out6->GetDesc1(&colors));
            // An SDR experiment, never silently tone-map HDR or rotate a display.
            if (colors.ColorSpace != DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709 ||
                desc.Rotation != DXGI_MODE_ROTATION_IDENTITY) throw hresult_error(DXGI_ERROR_UNSUPPORTED);
            auto out5 = output.as<IDXGIOutput5>();
            com_ptr<IDXGIOutputDuplication> duplication;
            constexpr DXGI_FORMAT formats[]{swapFormat};
            check_hresult(out5->DuplicateOutput1(device.get(), 0, ARRAYSIZE(formats), formats, duplication.put()));
            return duplication;
        }
    }

    void startDuplication(HMONITOR monitor) {
        auto duplication = openDuplication(monitor);
        quality.session = ++nextSession;
        cadence.waitable = frameReady ? 1 : 0;
        stats.state = 2;
        duplicationWorker = std::jthread([this, monitor, duplication = std::move(duplication)](std::stop_token stop) mutable {
            int retries = 0;
            while (!stop.stop_requested()) {
                DXGI_OUTDUPL_FRAME_INFO frame{};
                com_ptr<IDXGIResource> resource;
                auto result = duplication->AcquireNextFrame(25, &frame, resource.put());
                if (result == DXGI_ERROR_WAIT_TIMEOUT) continue;
                if (result == DXGI_ERROR_ACCESS_LOST) {
                    duplication = nullptr;
                    while (!stop.stop_requested() && retries++ < 4) {
                        Sleep(100);
                        try { duplication = openDuplication(monitor); break; }
                        catch (...) { result = to_hresult(); }
                    }
                    if (duplication) continue;
                    if (stop.stop_requested()) break;
                }
                std::lock_guard lock(mutex);
                if (FAILED(result)) {
                    fail(result);
                } else {
                    retries = 0;
                    try {
                        // Ignore mouse-only updates. No staging resource or CPU readback.
                        if (frame.LastPresentTime.QuadPart && frame.LastPresentTime.QuadPart != lastTimestamp) {
                            lastTimestamp = frame.LastPresentTime.QuadPart;
                            ++stats.captured;
                            ++cadence.unique;
                            if (frame.AccumulatedFrames > 1) {
                                const int missed = static_cast<int>(frame.AccumulatedFrames - 1);
                                quality.backlog += missed;
                                stats.skipped += missed;
                            }
                            auto incoming = resource.as<ID3D11Texture2D>();
                            D3D11_TEXTURE2D_DESC desc{};
                            incoming->GetDesc(&desc);
                            const auto now = Clock::now();
                            constexpr auto tolerance = std::chrono::microseconds(950);
                            const bool softwareCap = fps > 60 && fps < viewerHz;
                            if (canPresent(now, softwareCap, tolerance))
                                render(incoming.get(), {static_cast<int>(desc.Width), static_cast<int>(desc.Height)},
                                    now, softwareCap, tolerance);
                        }
                    } catch (...) { fail(to_hresult()); }
                    resource = nullptr;
                    const HRESULT release = duplication->ReleaseFrame();
                    if (release == DXGI_ERROR_ACCESS_LOST) {
                        try { duplication = openDuplication(monitor); }
                        catch (...) { fail(to_hresult()); }
                    } else if (FAILED(release)) fail(release);
                }
                snapshot.store(stats, std::memory_order_relaxed);
                qualitySnapshot.store(quality, std::memory_order_relaxed);
                cadenceSnapshot.store(cadence, std::memory_order_relaxed);
                if (stats.state == 4) break;
            }
        });
    }

    Stats read() {
        const auto result = snapshot.load(std::memory_order_relaxed);
        if (result.state == 2 && source && IsIconic(source) &&
            !minimizeQueued.exchange(true, std::memory_order_relaxed)) {
            auto work = new (std::nothrow) std::weak_ptr<Projection>(weak_from_this());
            if (!work || !TrySubmitThreadpoolCallback([](PTP_CALLBACK_INSTANCE, void* context) {
                std::unique_ptr<std::weak_ptr<Projection>> request(static_cast<std::weak_ptr<Projection>*>(context));
                if (auto self = request->lock()) {
                    std::lock_guard lock(self->mutex);
                    if (!self->stopping && self->stats.state == 2 && IsIconic(self->source)) {
                        self->stats.state = 5;
                        try { self->clear(); } catch (...) { self->fail(to_hresult()); }
                        self->snapshot.store(self->stats, std::memory_order_relaxed);
                    }
                    self->minimizeQueued.store(false, std::memory_order_relaxed);
                }
            }, work, nullptr)) {
                delete work;
                minimizeQueued.store(false, std::memory_order_relaxed);
            }
        }
        return result;
    }

    void stop() noexcept {
        if (duplicationWorker.joinable()) { duplicationWorker.request_stop(); duplicationWorker.join(); }
        {
            std::lock_guard lock(mutex);
            stopping = true;
        }
        if (item && closedToken.value) item.Closed(closedToken);
        if (pool && frameToken.value) pool.FrameArrived(frameToken);
        try { if (session) session.Close(); } catch (...) {}
        try { if (pool) pool.Close(); } catch (...) {}
        // Remove the flip chain before another projection can reuse this display.
        image = nullptr;
        renderTarget = nullptr;
        if (context) { context->ClearState(); context->Flush(); }
        swap = nullptr;
        if (frameReady) { CloseHandle(frameReady); frameReady = nullptr; }
        if (window) DestroyWindow(window);
    }
};

std::shared_ptr<Projection> current;
}

API int dp_project_refresh(HWND source, HMONITOR monitor, int fps, int refresh, int x, int y, int w, int h,
    const wchar_t* wallpaper, int borderless) {
    if (current) { current->stop(); current.reset(); }
    lastBorder = {};
    auto next = std::make_shared<Projection>();
    try {
        next->start(source, monitor, fps, refresh, x, y, w, h, wallpaper, borderless != 0);
        current = std::move(next);
        return 0;
    } catch (...) {
        const auto error = to_hresult();
        next->stop();
        return error;
    }
}

API int dp_project_configured(HWND source, HMONITOR monitor, int fps, int x, int y, int w, int h,
    const wchar_t* wallpaper, int borderless) {
    return dp_project_refresh(source, monitor, fps, 0, x, y, w, h, wallpaper, borderless);
}

API int dp_project(HWND source, HMONITOR monitor, int fps, int x, int y, int w, int h) {
    return dp_project_configured(source, monitor, fps, x, y, w, h, L"", 0);
}

API void dp_stop_projection() {
    if (current) { current->stop(); current.reset(); }
}

API Stats dp_projection_stats() {
    return current ? current->read() : Stats{};
}

API Quality dp_projection_quality() {
    return current ? current->qualitySnapshot.load(std::memory_order_relaxed) : Quality{};
}

API Cadence dp_projection_cadence() {
    return current ? current->cadenceSnapshot.load(std::memory_order_relaxed) : Cadence{};
}

API int dp_session_border() {
    try { return current && current->session ? (current->session.IsBorderRequired() ? 1 : 0) : -1; }
    catch (...) { return -1; }
}

static int startMirror(HMONITOR source, int fps, int refresh, int x, int y, int w, int h,
    bool duplication, int renderHeight) {
    dp_stop_projection();
    lastBorder = {};
    if (!source || MonitorFromPoint({x + w / 2, y + h / 2}, MONITOR_DEFAULTTONULL) == source)
        return E_INVALIDARG;
    auto next = std::make_shared<Projection>();
    try {
        next->start(nullptr, source, fps, refresh, x, y, w, h, L"", false, duplication != 0, renderHeight);
        current = std::move(next);
        return S_OK;
    } catch (...) {
        const auto error = to_hresult();
        next->stop();
        return error;
    }
}

API int dp_project_mirror(HMONITOR source, int fps, int refresh, int x, int y, int w, int h) {
    return startMirror(source, fps, refresh, x, y, w, h, true, 0);
}

#ifdef DP_EXPERIMENT
API int dp_project_experiment(HMONITOR source, int fps, int refresh, int x, int y, int w, int h,
    int duplication, int renderHeight) {
    return startMirror(source, fps, refresh, x, y, w, h, duplication != 0, renderHeight);
}
#endif

API BorderDetails dp_border_details() {
    return lastBorder;
}

struct VideoMemoryInfo {
    uint64_t localUsage{}, localBudget{}, nonLocalUsage{}, nonLocalBudget{};
    int error{};
};

API VideoMemoryInfo dp_video_memory(HMONITOR monitor) {
    VideoMemoryInfo report;
    try {
        com_ptr<IDXGIFactory1> factory;
        check_hresult(CreateDXGIFactory1(IID_PPV_ARGS(factory.put())));
        for (UINT index = 0;; ++index) {
            com_ptr<IDXGIAdapter1> adapter;
            const auto code = factory->EnumAdapters1(index, adapter.put());
            if (code == DXGI_ERROR_NOT_FOUND) break;
            check_hresult(code);
            bool matches = !monitor;
            for (UINT j = 0; !matches; ++j) {
                com_ptr<IDXGIOutput> output;
                if (FAILED(adapter->EnumOutputs(j, output.put()))) break;
                DXGI_OUTPUT_DESC desc{};
                matches = SUCCEEDED(output->GetDesc(&desc)) && desc.Monitor == monitor;
            }
            if (!matches) continue;
            auto budget = adapter.as<IDXGIAdapter3>();
            DXGI_QUERY_VIDEO_MEMORY_INFO local{}, other{};
            check_hresult(budget->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &local));
            check_hresult(budget->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &other));
            return {local.CurrentUsage, local.Budget, other.CurrentUsage, other.Budget, 0};
        }
        report.error = DXGI_ERROR_NOT_FOUND;
    } catch (...) { report.error = to_hresult(); }
    return report;
}
