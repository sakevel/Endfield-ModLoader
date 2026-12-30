#include "automation.hpp"
#include <MinHook.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <thread>
#include <future>
#include <vector>
#include <iostream>
namespace zml::automation{bool testCaptureInstall();size_t testPendingInputs();size_t testPendingFrames();}
using namespace zml::automation;
using Microsoft::WRL::ComPtr;
void check(bool v){if(!v)throw std::runtime_error("Capture assertion failed");}
void waitFor(size_t (*count)(),size_t expected) {
    const auto deadline=GetTickCount64()+1500;
    while(count()!=expected && GetTickCount64()<deadline)Sleep(5);
    check(count()==expected);
}
void sink(void* p,const uint8_t* bytes,uint32_t w,uint32_t h,uint64_t){check(w==640&&h==360);static_cast<std::vector<uint8_t>*>(p)->assign(bytes,bytes+size_t(w)*h*3);}
int main(){try{
    check(MH_Initialize()==MH_OK);check(testCaptureInstall());
    auto cls=L"ZMLCaptureFixture";WNDCLASSW wc{};wc.lpfnWndProc=DefWindowProcW;wc.lpszClassName=cls;wc.hInstance=GetModuleHandleW(nullptr);RegisterClassW(&wc);
    auto window=CreateWindowW(cls,L"",WS_POPUP,0,0,640,360,nullptr,nullptr,wc.hInstance,nullptr);check(window!=nullptr);
    DXGI_SWAP_CHAIN_DESC desc{};desc.BufferDesc.Width=640;desc.BufferDesc.Height=360;desc.BufferDesc.Format=DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.BufferCount=1;desc.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;desc.OutputWindow=window;desc.SampleDesc.Count=1;desc.Windowed=TRUE;
    ComPtr<IDXGISwapChain> swap;ComPtr<ID3D11Device> dev;ComPtr<ID3D11DeviceContext> ctx;ComPtr<ID3D11Texture2D> back;ComPtr<ID3D11RenderTargetView> view;
    check(SUCCEEDED(D3D11CreateDeviceAndSwapChain(nullptr,D3D_DRIVER_TYPE_WARP,nullptr,0,nullptr,0,D3D11_SDK_VERSION,&desc,&swap,&dev,nullptr,&ctx)));
    check(SUCCEEDED(swap->GetBuffer(0,IID_PPV_ARGS(&back))));check(SUCCEEDED(dev->CreateRenderTargetView(back.Get(),nullptr,&view)));
    float color[]{.25f,.5f,.75f,1};ctx->ClearRenderTargetView(view.Get(),color);
    auto trial=begin();check(trial!=0);
    std::vector<uint8_t> empty;
    check(!std::async(std::launch::async,[&]{return capture(trial,sink,&empty,40);}).get());
    check(empty.empty() && !testPendingFrames());
    check(!clientViewport(trial,nullptr));check(!clientViewport(trial+1,window));
    check(clientViewport(trial,window));check(!clientViewport(trial,window));
    const ZmlInputV1 move{sizeof(ZmlInputV1),ZML_POINTER_MOVE,0,120,90,0};
    auto delayed=std::async(std::launch::async,[&]{return submit(trial,&move,3000);});
    waitFor(testPendingInputs,1);
    check(!std::async(std::launch::async,[&]{return submit(trial,&move,50);}).get());
    check(delayed.wait_for(std::chrono::seconds(1))==std::future_status::ready);
    check(!delayed.get() && !testPendingInputs());
    end(trial);check(!clientViewport(trial,window));
    std::cout<<"PASS capture timeout releases viewport, input timeout cancels all pending workers\n";
    auto token=begin();check(token!=0);std::vector<uint8_t> frame;int result=0;
    auto worker=std::async(std::launch::async,[&]{return capture(token,sink,&frame,3000);});
    waitFor(testPendingFrames,1);
    check(!std::async(std::launch::async,[&]{return capture(token,sink,&empty,50);}).get());
    check(testPendingFrames()==1 && empty.empty());
    swap->Present(0,0);result=worker.get();
    check(result==1&&frame.size()==640*360*3);check(frame[0]>=190&&frame[0]<=192&&frame[1]>=127&&frame[1]<=129&&frame[2]>=63&&frame[2]<=65);
    end(token);check(!capture(token,sink,&frame,50));DestroyWindow(window);MH_Uninitialize();
    std::cout<<"PASS hidden DX11 swapchain, real GPU readback, RGBA-to-BGR and expired-session rejection\n";return 0;
}catch(const std::exception& e){std::cerr<<e.what()<<'\n';return 1;}}
