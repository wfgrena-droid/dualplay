#include <windows.h>
#include <d3d11.h>
#include <dxgi1_3.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <roapi.h>
#include <array>
#include <atomic>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;
using Clock = std::chrono::steady_clock;

struct Display { wchar_t id[128], name[64], device[32]; int active, available, x, y, w, h, primary, tech; double hz; };
struct Stats { int width, height, captured, displayed, skipped, error, state; };
struct Quality { int backlog, busy, repeated, direct, session; };
struct Cadence { int unique, limited, interval, fps, refresh, waitable; long long lastCapture, lastPresent; };

struct Device {
    ComPtr<ID3D11Device> d3;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGIAdapter> adapter;
    bool Open() {
        if (FAILED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr,0,D3D11_SDK_VERSION,&d3,nullptr,&context))) return false;
        ComPtr<IDXGIDevice> dxgi;
        return SUCCEEDED(d3.As(&dxgi)) && SUCCEEDED(dxgi->GetAdapter(&adapter));
    }
};

static double FrameLow(std::vector<double> periods, double proportion) {
    if (periods.empty()) return 0;
    std::sort(periods.rbegin(), periods.rend());
    const auto count = static_cast<size_t>(std::ceil(periods.size()*proportion));
    double sum = 0;
    for (size_t i=0;i<count;++i) sum += periods[i];
    return 1000.0*count/sum;
}

struct Source {
    static constexpr unsigned capacity=4096, colorStep=0x1B873593u;
    std::array<std::atomic<LONGLONG>, capacity> stamps{};
    std::atomic<bool> stop{};
    std::atomic<unsigned> count{};
    std::atomic<int> error{};
    std::thread worker;

    void Start(HWND hwnd, bool load = false) {
        worker = std::thread([this, hwnd, load] {
            Device d;
            ComPtr<IDXGIFactory2> factory;
            ComPtr<IDXGISwapChain1> swap;
            ComPtr<IDXGISwapChain2> latency;
            ComPtr<ID3D11Texture2D> texture;
            ComPtr<ID3D11RenderTargetView> target;
            DXGI_SWAP_CHAIN_DESC1 desc{};
            desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.SampleDesc.Count=1;
            desc.BufferCount=2;
            desc.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;
            desc.SwapEffect=DXGI_SWAP_EFFECT_FLIP_DISCARD;
            desc.Flags=DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
            if (!d.Open() || FAILED(d.adapter->GetParent(IID_PPV_ARGS(&factory))) ||
                FAILED(factory->CreateSwapChainForHwnd(d.d3.Get(),hwnd,&desc,nullptr,nullptr,&swap)) ||
                FAILED(swap.As(&latency)) || FAILED(latency->SetMaximumFrameLatency(1)) ||
                FAILED(swap->GetBuffer(0,IID_PPV_ARGS(&texture))) ||
                FAILED(d.d3->CreateRenderTargetView(texture.Get(),nullptr,&target))) {error=1;return;}
            HANDLE ready=latency->GetFrameLatencyWaitableObject();
            if (!ready) {error=2;return;}
            ComPtr<ID3D11PixelShader> pixel;
            ComPtr<ID3D11VertexShader> vertex;
            if (load) {
                constexpr char shader[] = R"(
                    float4 vs(uint id: SV_VertexID): SV_Position {
                        return float4(float2((id << 1) & 2, id & 2)*float2(2,-2)+float2(-1,1),0,1);
                    }
                    float4 ps(float4 p: SV_Position): SV_Target {
                        float x = dot(p.xy,float2(.011,.013));
                        [loop] for (int i=0; i<96; ++i) x = sin(x*1.17+i)*.91 + cos(x*1.31+p.x*.03);
                        return float4(frac(x+.4),frac(x+.5),frac(x+.6),1);
                    })";
                ComPtr<ID3DBlob> buffer;
                if (FAILED(D3DCompile(shader,sizeof shader-1,nullptr,nullptr,nullptr,"vs","vs_4_0",0,0,&buffer,nullptr)) ||
                    FAILED(d.d3->CreateVertexShader(buffer->GetBufferPointer(),buffer->GetBufferSize(),nullptr,&vertex)) ||
                    FAILED(D3DCompile(shader,sizeof shader-1,nullptr,nullptr,nullptr,"ps","ps_4_0",0,0,buffer.ReleaseAndGetAddressOf(),nullptr)) ||
                    FAILED(d.d3->CreatePixelShader(buffer->GetBufferPointer(),buffer->GetBufferSize(),nullptr,&pixel))) {
                    error=3;CloseHandle(ready);return;
                }
                d.context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                d.context->VSSetShader(vertex.Get(),nullptr,0);
                d.context->PSSetShader(pixel.Get(),nullptr,0);
            }
            while (!stop) {
                if (WaitForSingleObject(ready,100)!=WAIT_OBJECT_0) continue;
                const unsigned serial=count.load()+1;
                const unsigned color=serial*colorStep;
                const float fill[]{((color>>16)&255)/255.f,((color>>8)&255)/255.f,(color&255)/255.f,1.f};
                d.context->ClearRenderTargetView(target.Get(),fill);
                if (load) {
                    D3D11_TEXTURE2D_DESC dims{};
                    texture->GetDesc(&dims);
                    // Leave the central marker exposed. The remaining area is a repeatable GPU workload.
                    D3D11_VIEWPORT viewport{0,0,static_cast<float>(dims.Width),dims.Height*.46f,0,1};
                    d.context->RSSetViewports(1,&viewport);
                    d.context->OMSetRenderTargets(1,target.GetAddressOf(),nullptr);
                    for (int draw=0;draw<6;++draw) d.context->Draw(3,0);
                }
                LARGE_INTEGER submitted{};
                QueryPerformanceCounter(&submitted);
                const auto hr=swap->Present(1,DXGI_PRESENT_DO_NOT_WAIT);
                if (hr==DXGI_ERROR_WAS_STILL_DRAWING || hr==DXGI_STATUS_OCCLUDED) continue;
                if (FAILED(hr)) {error=hr;break;}
                stamps[serial%capacity]=submitted.QuadPart;
                count=serial;
            }
            CloseHandle(ready);
        });
    }
    void Stop() {stop=true;if(worker.joinable())worker.join();}

    std::vector<double> Periods(unsigned from, unsigned to) const {
        std::vector<double> result;
        LARGE_INTEGER frequency{};
        QueryPerformanceFrequency(&frequency);
        for (auto serial=from+1;serial<=to;++serial) {
            const auto time=stamps[serial%capacity].load(), prior=stamps[(serial-1)%capacity].load();
            if (prior>0 && time>prior) result.push_back(1000.0*(time-prior)/frequency.QuadPart);
        }
        return result;
    }

    LONGLONG Match(unsigned color) const {
        const auto latest=count.load();
        for (unsigned offset=0;offset<std::min(latest,128u);++offset) {
            auto serial=latest-offset;
            if (((serial*colorStep)&0xffffff)==color) return stamps[serial%capacity].load();
        }
        return 0;
    }
};

struct Sample { unsigned unique, same, missed, state; };
struct ViewerProbe {
    std::atomic<bool> stop{};
    std::atomic<bool> measure{};
    std::atomic<unsigned> unique{}, same{}, missed{}, error{};
    std::vector<double> periods, latency;
    std::thread worker;

    void Start(HMONITOR monitor, POINT sample, const Source* source=nullptr) {
        worker=std::thread([this,monitor,sample,source] {
            Device d;
            if(!d.Open()){error=1;return;}
            ComPtr<IDXGIOutput1> output;
            for(UINT i=0;;++i) {
                ComPtr<IDXGIOutput> current;
                if(FAILED(d.adapter->EnumOutputs(i,&current))) break;
                DXGI_OUTPUT_DESC description{};
                if(SUCCEEDED(current->GetDesc(&description)) && description.Monitor==monitor) {
                    current.As(&output);break;
                }
            }
            ComPtr<IDXGIOutputDuplication> duplication;
            if(!output){error=2;return;}
            auto hr=output->DuplicateOutput(d.d3.Get(),&duplication);
            if(FAILED(hr)){error=hr;return;}
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width=desc.Height=desc.ArraySize=desc.MipLevels=desc.SampleDesc.Count=1;
            desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.Usage=D3D11_USAGE_STAGING;
            desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
            ComPtr<ID3D11Texture2D> pixel;
            if(FAILED(hr=d.d3->CreateTexture2D(&desc,nullptr,&pixel))){error=hr;return;}
            unsigned previous=0x1000000;
            LONGLONG previousTick=0;
            LARGE_INTEGER frequency{};
            QueryPerformanceFrequency(&frequency);
            while(!stop) {
                DXGI_OUTDUPL_FRAME_INFO frame{};
                ComPtr<IDXGIResource> desktop;
                hr=duplication->AcquireNextFrame(80,&frame,&desktop);
                if(hr==DXGI_ERROR_WAIT_TIMEOUT) continue;
                if(FAILED(hr)){error=hr;return;}
                ComPtr<ID3D11Texture2D> image;
                if(frame.AccumulatedFrames && SUCCEEDED(desktop.As(&image))) {
                    D3D11_TEXTURE2D_DESC full{};
                    image->GetDesc(&full);
                    const UINT x=sample.x >= 0 ? static_cast<UINT>(sample.x) : full.Width/2;
                    const UINT y=sample.y >= 0 ? static_cast<UINT>(sample.y) : full.Height/2;
                    if(x>=full.Width || y>=full.Height){error=3;duplication->ReleaseFrame();return;}
                    D3D11_BOX box{x,y,0,x+1,y+1,1};
                    d.context->CopySubresourceRegion(pixel.Get(),0,0,0,0,image.Get(),0,&box);
                    D3D11_MAPPED_SUBRESOURCE map{};
                    if(SUCCEEDED(d.context->Map(pixel.Get(),0,D3D11_MAP_READ,0,&map))) {
                        const unsigned color=*static_cast<unsigned*>(map.pData)&0xffffff;
                        if(color==previous)++same;
                        else {
                            ++unique;
                            const auto tick=frame.LastPresentTime.QuadPart;
                            if(measure && tick>0){
                                if(previousTick>0 && tick>previousTick)
                                    periods.push_back(1000.0*(tick-previousTick)/frequency.QuadPart);
                                previousTick=tick;
                                const auto sent=source?source->Match(color):0;
                                if(sent>0 && tick>sent) latency.push_back(1000.0*(tick-sent)/frequency.QuadPart);
                            }
                        }
                        previous=color;
                        d.context->Unmap(pixel.Get(),0);
                    }
                    missed+=frame.AccumulatedFrames-1;
                }
                duplication->ReleaseFrame();
            }
        });
    }
    Sample Read() const {return {unique,same,missed,error};}
    void Stop() {stop=true;if(worker.joinable())worker.join();}
    static double Percentile(std::vector<double>& values, double proportion){
        if(values.empty())return 0;
        std::sort(values.begin(),values.end());
        return values[static_cast<size_t>((values.size()-1)*proportion)];
    }
};

void Wait(int ms) {
    const auto end=Clock::now()+std::chrono::milliseconds(ms);
    while(Clock::now()<end) {
        MSG message;
        while(PeekMessageW(&message,nullptr,0,0,PM_REMOVE)){TranslateMessage(&message);DispatchMessageW(&message);}
        Sleep(1);
    }
}

template<class T> T Load(HMODULE module,const char* name){return reinterpret_cast<T>(GetProcAddress(module,name));}

int wmain(int argc, wchar_t** argv) {
    if(argc<2) return 1;
    const bool proof = argc>2;
    const bool compare = argc>2 && wcscmp(argv[2],L"compare")==0;
    const bool sameScreen = argc>3 && wcscmp(argv[3],L"same")==0;
    const bool shortProof = argc>3 && wcscmp(argv[3],L"timing")==0;
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    RoInitialize(RO_INIT_MULTITHREADED);
    HMODULE module=LoadLibraryW(argv[1]);
    if(!module) return 2;
    auto getDisplays=Load<int(*)(Display*,int)>(module,"dp_displays");
    auto project=Load<int(*)(HWND,HMONITOR,int,int,int,int,int,int,const wchar_t*,int)>(module,"dp_project_refresh");
    auto stop=Load<void(*)()>(module,"dp_stop_projection");
    auto experiment=Load<int(*)(HMONITOR,int,int,int,int,int,int,int,int)>(module,"dp_project_experiment");
    auto clone=Load<LONG(*)(int)>(module,"dp_validate_clone");
    if (compare && (!experiment || !clone)) return 3;
    if (compare) fprintf(stderr,"strict-clone-validation,%ld,%ld\n",clone(0),clone(1));
    auto stats=Load<Stats(*)()>(module,"dp_projection_stats");
    auto cadence=Load<Cadence(*)()>(module,"dp_projection_cadence");
    auto quality=Load<Quality(*)()>(module,"dp_projection_quality");
    if(!project || !stats || !cadence || !quality || !getDisplays || !stop) return 3;
    std::array<Display,32> list{};
    const auto count=getDisplays(list.data(),static_cast<int>(list.size()));
    if(count<2) return 4;
    std::array<Display,2> screens{};
    int active=0;
    for(int i=0;i<count && active<2;++i) if(list[i].active) screens[active++]=list[i];
    if(active!=2) return 4;

    WNDCLASSW cls{};
    cls.hInstance=GetModuleHandleW(nullptr);cls.lpfnWndProc=DefWindowProcW;cls.lpszClassName=L"DualPlay.HighRateSource";
    RegisterClassW(&cls);
    puts("epochMs,qpcMs,seconds,sourceHz,viewerHz,mode,limit,sourceFrames,captureFrames,uniqueStamps,submitted,skipped,repeatStamps,gpuBusy,direct,interval,waitable,viewerUniqueRgb,viewerSameRgb,probeMissed,probeError,sourceError,viewerP95ms,viewerP99ms,source1Low,sourcePoint1Low,viewer1Low,viewerPoint1Low,latencySamples,latencyMedianMs,latencyP95Ms");
    for(int side=0;side<2;++side) {
        const auto& input=screens[side];
        if(sameScreen && input.hz < 150) continue;
        auto output=screens[sameScreen?side:1-side];
        POINT sample{-1,-1};
        if(sameScreen){
            const int offset=output.w/2;
            output.x+=offset;
            output.y+=80;
            output.w=offset-60;
            output.h=output.h/2;
            sample={offset+output.w/2,80+output.h/2};
        }
        HWND hwnd=CreateWindowExW(WS_EX_TOPMOST|WS_EX_TOOLWINDOW|WS_EX_NOACTIVATE,cls.lpszClassName,L"DualPlay FPS QA",WS_POPUP|WS_VISIBLE,
            compare?input.x:input.x+100,compare?input.y:input.y+100,compare?input.w:896,compare?input.h:504,
            nullptr,nullptr,cls.hInstance,nullptr);
        if(!hwnd) return 5;
        Source source;
        source.Start(hwnd,compare);
        const auto inputMonitor=MonitorFromPoint({input.x+1,input.y+1},MONITOR_DEFAULTTONULL);
        const auto monitor=MonitorFromPoint({output.x+1,output.y+1},MONITOR_DEFAULTTONULL);
        const int refresh=static_cast<int>(std::lround(output.hz));
        const std::vector<int> modes=compare?std::vector<int>{-1,60,61,120,121}:std::vector<int>{-1,30,60,120,180,0};
        for(const int mode:modes) {
            if(proof && mode==-1 && !compare) continue;
            if(sameScreen && mode!=180) continue;
            if(shortProof && mode<60) continue;
            const int limit=compare?std::min(mode<100?60:120,refresh):mode==0?refresh:std::min(mode,refresh);
            int err=0;
            if (mode>=0) {
                err=compare?experiment(inputMonitor,limit,refresh,output.x,output.y,output.w,output.h,mode==61||mode==121,0):
                    project(hwnd,nullptr,limit,refresh,output.x,output.y,output.w,output.h,L"",0);
            }
            if(err){
                fprintf(stderr,"projection-error,%.0f,%d,0x%08X\n",input.hz,mode,static_cast<unsigned>(err));
                if (compare) continue;
                source.Stop();DestroyWindow(hwnd);return 6;
            }
            ViewerProbe probe;
            if(proof && mode>=0)probe.Start(monitor,sample,compare?&source:nullptr);
            Wait(1000);
            const auto s0=stats();const auto c0=cadence();const auto q0=quality();const auto p0=probe.Read();
            const auto n0=source.count.load();
            const auto wall=std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count();
            const auto start=Clock::now();
            const auto qpcMs=std::chrono::duration<double,std::milli>(start.time_since_epoch()).count();
            probe.measure=true;
            Wait(compare?9000:proof?5000:8000);
            const auto seconds=std::chrono::duration<double>(Clock::now()-start).count();
            const auto s=stats();const auto c=cadence();const auto q=quality();const auto n=source.count.load();const auto p=probe.Read();
            probe.Stop();
            auto sourcePeriods=source.Periods(n0,n);
            printf("%lld,%.3f,%.3f,%.3f,%.3f,%d,%d,%u,%d,%d,%d,%d,%d,%d,%d,%d,%d,%u,%u,%u,0x%08X,0x%08X,%.3f,%.3f,%.3f,%.3f,%.3f,%.3f,%zu,%.3f,%.3f\n",
                wall,qpcMs,seconds,input.hz,output.hz,mode,limit,n-n0,s.captured-s0.captured,c.unique-c0.unique,s.displayed-s0.displayed,
                s.skipped-s0.skipped,q.repeated-q0.repeated,q.busy-q0.busy,q.direct-q0.direct,c.interval,c.waitable,
                p.unique-p0.unique,p.same-p0.same,p.missed-p0.missed,p.state,static_cast<unsigned>(source.error.load()),
                probe.Percentile(probe.periods,.95),probe.Percentile(probe.periods,.99),
                FrameLow(sourcePeriods,.01),FrameLow(sourcePeriods,.001),
                FrameLow(probe.periods,.01),FrameLow(probe.periods,.001),probe.latency.size(),
                probe.Percentile(probe.latency,.5),probe.Percentile(probe.latency,.95));
            fflush(stdout);
            stop();
        }
        source.Stop();DestroyWindow(hwnd);
    }
    RoUninitialize();
}

