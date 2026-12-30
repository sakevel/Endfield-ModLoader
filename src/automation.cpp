#include "automation.hpp"
#include "automation_state.hpp"
#include <MinHook.h>
#ifndef ZML_AUTOMATION_ENGINE_ONLY
#include <d3d11.h>
#include <dxgi.h>
#include <wrl/client.h>
#endif
#include <atomic>
#include <vector>
#include <condition_variable>
#include <deque>
#include <mutex>
#include <chrono>
#include <cstring>
#include <unordered_map>
namespace zml::automation {
#ifndef ZML_AUTOMATION_ENGINE_ONLY
using Microsoft::WRL::ComPtr;
#endif
namespace {
std::atomic_bool wanted=false,ready=false;
std::mutex mutex;std::condition_variable cv;
std::atomic_uint64_t session=0;
uint64_t serial=0,ack=0,frameSerial=0,inputEpoch=0,frameTicket=0;
size_t frameWaiters=0;
std::atomic<DWORD> mainThread=0;bool frameRequest=false;
InputState input;
struct Pending {uint64_t sequence;ZmlInputV1 input;};
std::deque<Pending> queue;
std::vector<uint8_t> frame;uint32_t width=0,height=0;
Il2Cpp* api=nullptr;
ManagedMethod mouseGet,keyboardGet,deviceId,queueEvent,frameCount,inputTime;
std::array<int,512> keyboardBits{};int keyboardSize=0,mouseSize=30;
std::unordered_map<int,int> beyondKeys;int escapeWithMouse=-1;
int lastFrame=-1;
using KeyFn=bool(*)(int,const void*);
KeyFn keyOriginal[3]{};
bool keyQuery(int key,int mode){
    std::lock_guard lock(mutex);if(!session)return false;
    auto test=[&](int unity){return mode==0?input.held[unity]:mode==1?input.down[unity]:input.up[unity];};
    if(key==escapeWithMouse)return test(27)||test(324);
    auto found=beyondKeys.find(key);return found!=beyondKeys.end()&&test(found->second);
}
bool keyHeld(int k,const void* m){return session?keyQuery(k,0):keyOriginal[0](k,m);}
bool keyDown(int k,const void* m){return session?keyQuery(k,1):keyOriginal[1](k,m);}
bool keyUp(int k,const void* m){return session?keyQuery(k,2):keyOriginal[2](k,m);}
#ifndef ZML_AUTOMATION_ENGINE_ONLY
using PresentFn=HRESULT(WINAPI*)(IDXGISwapChain*,UINT,UINT);
PresentFn originalPresent=nullptr;
#endif
// Official Unity InputSystem StateEvent + MouseState layouts; no game object offsets.
#pragma pack(push,1)
struct MouseEvent {
    uint32_t type=0x53544154;uint16_t size=54,id=0;double time=0;uint32_t eventId=0;
    uint32_t format=0x4d4f5553;float x=0,y=0,dx=0,dy=0,sx=0,sy=0;
    uint16_t buttons=0,display=0,clicks=0,padding=0;
};
#pragma pack(pop)
static_assert(sizeof(MouseEvent)==56); // room for IL2CPP tail alignment padding
bool unboxInt(void* obj,int& out){auto value=api->unbox(obj);if(!value)return false;std::memcpy(&out,value,4);return true;}
// QueueEvent receives an already serialized event, not the InputEvent constructor.
// Convert the public InputState clock to the same time base as InputEvent.internalTime.
double eventTime(){
    auto raw=api->unbox(api->call(inputTime));
    if(!raw)throw std::runtime_error("Input clock unavailable");
    double seconds=0,offset=0;
    std::memcpy(&seconds,raw,sizeof seconds);
    if(!api->static_double("Unity.InputSystem.dll","UnityEngine.InputSystem.LowLevel","InputRuntime",
        "s_CurrentTimeOffsetToRealtimeSinceStartup",offset)||!std::isfinite(seconds+offset)||seconds+offset<0)
        throw std::runtime_error("Input clock epoch unavailable");
    return seconds+offset;
}
void releaseMouse(const InputState& current,uint32_t h) {
    if(!api)return;
    auto mouse=api->call(mouseGet);if(!mouse)return;ManagedRoot root(*api,mouse);int id;
    if(!unboxInt(api->call(deviceId,mouse),id)||id<1||id>65535)return;
    MouseEvent event;event.time=eventTime();event.size=static_cast<uint16_t>(24+mouseSize);event.id=static_cast<uint16_t>(id);event.x=current.x;event.y=static_cast<float>(h)-current.y;
    void* ptr=&event;void* args[]{&ptr};api->call(queueEvent,nullptr,args);
}
void queueKeyboard(const InputState& current) {
    auto keyboard=api->call(keyboardGet);if(!keyboard)return;ManagedRoot root(*api,keyboard);int id;
    if(!unboxInt(api->call(deviceId,keyboard),id)||id<1||id>65535)return;
    std::vector<uint8_t> data(24+keyboardSize,0);MouseEvent header;header.time=eventTime();header.id=static_cast<uint16_t>(id);header.size=static_cast<uint16_t>(data.size());header.format=0x4b455953;
    memcpy(data.data(),&header,24);
    for(size_t key=0;key<current.held.size();++key)if(current.held[key]&&keyboardBits[key]>0) {
        auto bit=keyboardBits[key];data[24+bit/8]|=uint8_t(1<<(bit%8));
    }
    void* ptr=data.data();void* args[]{&ptr};api->call(queueEvent,nullptr,args);
}
#ifndef ZML_AUTOMATION_ENGINE_ONLY
HRESULT WINAPI present(IDXGISwapChain* swap,UINT sync,UINT flags) {
    bool copy=false;uint64_t token=0,ticket=0;
    {std::lock_guard lock(mutex);copy=session&&frameRequest;token=session;ticket=frameTicket;}
    if(copy) try {
        DXGI_SWAP_CHAIN_DESC desc{};DWORD pid=0;
        if(SUCCEEDED(swap->GetDesc(&desc)) && desc.OutputWindow) GetWindowThreadProcessId(desc.OutputWindow,&pid);
        if(pid==GetCurrentProcessId() && desc.BufferDesc.Width>=640 && desc.BufferDesc.Height>=360) {
            ComPtr<ID3D11Device> dev;ComPtr<ID3D11DeviceContext> ctx;ComPtr<ID3D11Texture2D> back,staging;
            if(SUCCEEDED(swap->GetDevice(IID_PPV_ARGS(&dev))) && SUCCEEDED(swap->GetBuffer(0,IID_PPV_ARGS(&back)))) {
                dev->GetImmediateContext(&ctx);D3D11_TEXTURE2D_DESC td{};back->GetDesc(&td);
                bool bgra=td.Format==DXGI_FORMAT_B8G8R8A8_UNORM || td.Format==DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
                bool rgba=td.Format==DXGI_FORMAT_R8G8B8A8_UNORM || td.Format==DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
                if((bgra||rgba)&&td.Width<=4096&&td.Height<=2160&&td.SampleDesc.Count==1) {
                    td.Usage=D3D11_USAGE_STAGING;td.BindFlags=0;td.CPUAccessFlags=D3D11_CPU_ACCESS_READ;td.MiscFlags=0;
                    if(SUCCEEDED(dev->CreateTexture2D(&td,nullptr,&staging))) {
                        ctx->CopyResource(staging.Get(),back.Get());D3D11_MAPPED_SUBRESOURCE mapped{};
                        if(SUCCEEDED(ctx->Map(staging.Get(),0,D3D11_MAP_READ,0,&mapped))) {
                            std::vector<uint8_t> result(size_t(td.Width)*td.Height*3);
                            for(UINT y=0;y<td.Height;++y)for(UINT x=0;x<td.Width;++x) {
                                auto p=static_cast<uint8_t*>(mapped.pData)+size_t(y)*mapped.RowPitch+x*4;
                                auto q=result.data()+(size_t(y)*td.Width+x)*3;q[0]=p[bgra?0:2];q[1]=p[1];q[2]=p[bgra?2:0];
                            }
                            ctx->Unmap(staging.Get(),0);
                            std::lock_guard lock(mutex);
                            if(session==token && frameRequest && frameTicket==ticket) {
                                frame=std::move(result);width=td.Width;height=td.Height;
                                ++frameSerial;frameRequest=false;cv.notify_all();
                            }
                        }
                    }
                }
            }
        }
    }catch(...){/* Never unwind across a graphics callback. */}
    return originalPresent(swap,sync,flags);
}
bool installCapture() {
    const wchar_t* cls=L"ZMLCaptureContract";auto instance=GetModuleHandleW(nullptr);
    WNDCLASSW wc{};wc.lpfnWndProc=DefWindowProcW;wc.hInstance=instance;wc.lpszClassName=cls;
    if(!RegisterClassW(&wc)&&GetLastError()!=ERROR_CLASS_ALREADY_EXISTS)return false;
    HWND window=CreateWindowW(cls,L"",WS_POPUP,0,0,16,16,nullptr,nullptr,instance,nullptr);
    if(!window)return false;
    DXGI_SWAP_CHAIN_DESC desc{};desc.BufferCount=1;desc.BufferDesc.Format=DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;desc.OutputWindow=window;desc.SampleDesc.Count=1;desc.Windowed=TRUE;
    ComPtr<IDXGISwapChain> swap;ComPtr<ID3D11Device> dev;ComPtr<ID3D11DeviceContext> ctx;
    HRESULT h=D3D11CreateDeviceAndSwapChain(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,nullptr,0,D3D11_SDK_VERSION,&desc,&swap,&dev,nullptr,&ctx);
    if(FAILED(h))h=D3D11CreateDeviceAndSwapChain(nullptr,D3D_DRIVER_TYPE_WARP,nullptr,0,nullptr,0,D3D11_SDK_VERSION,&desc,&swap,&dev,nullptr,&ctx);
    bool ok=false;
    if(SUCCEEDED(h)) {
        auto entry=(*reinterpret_cast<void***>(swap.Get()))[8];
        if(MH_CreateHook(entry,reinterpret_cast<void*>(&present),reinterpret_cast<void**>(&originalPresent))==MH_OK) {
            ok=MH_EnableHook(entry)==MH_OK;if(!ok)MH_RemoveHook(entry);
        }
    }
    swap.Reset();ctx.Reset();dev.Reset();DestroyWindow(window);return ok;
}
#endif
}
void request(){wanted=true;}
bool requested(){return wanted.load();}
bool install(Il2Cpp& runtime) {
    api=&runtime;
    if(!api->value_access_available())return false;
    mouseGet=api->method("Unity.InputSystem.dll","UnityEngine.InputSystem","Mouse","get_current","UnityEngine.InputSystem.Mouse",{});
    keyboardGet=api->method("Unity.InputSystem.dll","UnityEngine.InputSystem","Keyboard","get_current","UnityEngine.InputSystem.Keyboard",{});
    deviceId=api->method("Unity.InputSystem.dll","UnityEngine.InputSystem","InputDevice","get_deviceId","System.Int32",{});
    queueEvent=api->method("Unity.InputSystem.dll","UnityEngine.InputSystem","InputSystem","QueueEvent","System.Void",{"UnityEngine.InputSystem.LowLevel.InputEventPtr"});
    frameCount=api->method("UnityEngine.CoreModule.dll","UnityEngine","Time","get_frameCount","System.Int32",{});
    inputTime=api->method("Unity.InputSystem.dll","UnityEngine.InputSystem.LowLevel","InputState","get_currentTime","System.Double",{});
    if(!inputTime.entry||!mouseGet.entry||!keyboardGet.entry||!deviceId.entry||!queueEvent.entry||!frameCount.entry)return false;
    mouseSize=api->value_size("Unity.InputSystem.dll","UnityEngine.InputSystem.LowLevel","MouseState");
    if(mouseSize!=30&&mouseSize!=32)return false;
    keyboardSize=api->value_size("Unity.InputSystem.dll","UnityEngine.InputSystem.LowLevel","KeyboardState");
    if(keyboardSize<8||keyboardSize>64)return false;
    auto map=[&](int unity,const std::string& key){int bit=0;bool ok=api->enum_value("Unity.InputSystem.dll","UnityEngine.InputSystem","Key",key.c_str(),bit);
        if(!ok||bit<1||bit>=keyboardSize*8)return false;keyboardBits[unity]=bit;
        std::string beyond=key;
        if(key.starts_with("Digit"))beyond="Alpha"+key.substr(5);
        else if(key.starts_with("Numpad"))beyond="Keypad"+key.substr(6);
        else if(key=="Enter")beyond="Return";
        else if(key=="Escape")beyond="EscapeOnly";
        else if(key=="LeftCtrl")beyond="LeftControl";
        else if(key=="RightCtrl")beyond="RightControl";
        int value=0;if(!api->enum_value("Input.Beyond.dll","Beyond.Input","KeyboardKeyCode",beyond.c_str(),value))return false;
        beyondKeys[value]=unity;return true;};
    for(int n=0;n<26;++n)if(!map(97+n,std::string(1,char('A'+n))))return false;
    for(int n=0;n<10;++n)if(!map(48+n,"Digit"+std::to_string(n)))return false;
    for(int n=0;n<10;++n)if(!map(256+n,"Numpad"+std::to_string(n)))return false;
    for(int n=0;n<15;++n)if(!map(282+n,"F"+std::to_string(n+1)))return false;
    for(auto pair:{std::pair{32,"Space"},{13,"Enter"},{9,"Tab"},{27,"Escape"},{8,"Backspace"},{127,"Delete"},
         {273,"UpArrow"},{274,"DownArrow"},{275,"RightArrow"},{276,"LeftArrow"},{304,"LeftShift"},{303,"RightShift"},
         {306,"LeftCtrl"},{305,"RightCtrl"},{308,"LeftAlt"},{307,"RightAlt"},{45,"Minus"},{61,"Equals"},
         {278,"Home"},{279,"End"},{280,"PageUp"},{281,"PageDown"},{277,"Insert"}})if(!map(pair.first,pair.second))return false;
    for(int n=0;n<5;++n){int value;if(!api->enum_value("Input.Beyond.dll","Beyond.Input","KeyboardKeyCode",("Mouse"+std::to_string(n)).c_str(),value))return false;beyondKeys[value]=323+n;}
    if(!api->enum_value("Input.Beyond.dll","Beyond.Input","KeyboardKeyCode","EscapeWithRightMouse",escapeWithMouse))return false;
    void* detours[]{reinterpret_cast<void*>(&keyHeld),reinterpret_cast<void*>(&keyDown),reinterpret_cast<void*>(&keyUp)};
    const char* names[]{"GetKey","GetKeyDown","GetKeyUp"};std::vector<void*> installed;
    for(int i=0;i<3;++i) {
        auto m=api->method("Input.Beyond.dll","Beyond.Input","KeyboardHandler",names[i],"System.Boolean",{"Beyond.Input.KeyboardKeyCode"});
        bool created=m.entry&&api->is_static(m)&&MH_CreateHook(m.entry,detours[i],reinterpret_cast<void**>(&keyOriginal[i]))==MH_OK;
        if(!created||MH_EnableHook(m.entry)!=MH_OK) {
            if(created)MH_RemoveHook(m.entry);
            for(auto entry:installed){MH_DisableHook(entry);MH_RemoveHook(entry);}return false;
        }
        installed.push_back(m.entry);
    }
#ifndef ZML_AUTOMATION_ENGINE_ONLY
    if(!installCapture()){for(auto entry:installed){MH_DisableHook(entry);MH_RemoveHook(entry);}return false;}
#endif
    ready=true;return true;
}
uint64_t begin(){std::lock_guard lock(mutex);if(!ready||session)return 0;mainThread=GetCurrentThreadId();session=++serial;input={};queue.clear();frame.clear();width=height=0;frameRequest=false;lastFrame=-1;return session;}
void end(uint64_t token){
    InputState last;uint32_t h;
    {std::lock_guard lock(mutex);if(token!=session||!session)return;last=input;h=height;input={};queue.clear();session=0;frameRequest=false;frame.clear();cv.notify_all();}
    if(api&&GetCurrentThreadId()==mainThread)try{releaseMouse(last,h);queueKeyboard({});}catch(...){}
}
int clientViewport(uint64_t token, HWND window){
    DWORD owner=0;
    RECT r{};
    if(!token||GetCurrentThreadId()!=mainThread||!window||
       !GetWindowThreadProcessId(window,&owner)||owner!=GetCurrentProcessId()||
       GetAncestor(window,GA_ROOT)!=window||!GetClientRect(window,&r)||
       r.right<1||r.bottom<1||r.right>16384||r.bottom>16384)return 0;
    std::lock_guard lock(mutex);
    if(token!=session||frameRequest||!frame.empty()||!queue.empty()||width||height)return 0;
    width=r.right;height=r.bottom;return 1;
}
namespace {
bool ownMinimizedPlayer(HWND window) {
    DWORD owner = 0;
    wchar_t cls[64]{};
    return window && GetWindowThreadProcessId(window, &owner) && owner == GetCurrentProcessId() &&
           GetAncestor(window, GA_ROOT) == window && !GetWindow(window, GW_OWNER) &&
           IsWindowVisible(window) && IsIconic(window) &&
           GetClassNameW(window, cls, 64) && !wcscmp(cls, L"UnityWndClass");
}
bool matchRenderSize(int32_t expectedW, int32_t expectedH) {
    // Only use live renderer values, never desktop resolution, a guessed
    // window border size, cached pixels or caller-supplied dimensions alone.
    constexpr auto core = "UnityEngine.CoreModule.dll";
    auto read = [&](const char* cls, const char* name, void* object, int& result) {
        auto getter = api->method(core, "UnityEngine", cls, name, "System.Int32", {});
        return getter.metadata && api->is_static(getter) == (object == nullptr) &&
               unboxInt(api->call(getter, object), result);
    };
    int w{}, h{};
    if (!read("Screen", "get_width", nullptr, w) || !read("Screen", "get_height", nullptr, h)) return false;
    if (w <= 1 || h <= 1) {
        auto main = api->method(core, "UnityEngine", "Camera", "get_main", "UnityEngine.Camera", {});
        if (!main.metadata || !api->is_static(main)) return false;
        auto camera = api->call(main);
        if (!camera) return false;
        ManagedRoot root(*api, camera);
        if (!read("Camera", "get_pixelWidth", camera, w) || !read("Camera", "get_pixelHeight", camera, h))
            return false;
    }
    return w == expectedW && h == expectedH;
}
}
int engineViewport(uint64_t token, HWND window, int32_t w, int32_t h) {
    if (!token || token != session || GetCurrentThreadId() != mainThread || !api ||
        w < 2 || h < 2 || w > 16384 || h > 16384 || !ownMinimizedPlayer(window)) return 0;
    // Unity calls can re-enter the game; never hold the session mutex there.
    try {
        if (!matchRenderSize(w, h)) return 0;
    } catch (...) { return 0; }
    if (!ownMinimizedPlayer(window)) return 0;
    std::lock_guard lock(mutex);
    if (token != session || frameRequest || !frame.empty() || !queue.empty() || width || height) return 0;
    width = static_cast<uint32_t>(w);
    height = static_cast<uint32_t>(h);
    return 1;
}
int pump(uint64_t token) {
    if(GetCurrentThreadId()!=mainThread)return 0;
    try {
        int count;if(!unboxInt(api->call(frameCount),count))return 0;
        InputState current;uint64_t processed=0;uint32_t h=0;
        {std::lock_guard lock(mutex);if(!token||session!=token)return 0;if(count==lastFrame)return 1;lastFrame=count;input.frame();
         // Process at most one edge per frame so down/up can never collapse.
         if(!queue.empty()){auto e=queue.front();queue.pop_front();input.apply(e.input);processed=e.sequence;}current=input;h=height;}
        auto mouse=api->call(mouseGet);if(!mouse)return 0;ManagedRoot root(*api,mouse);int id;
        if(!unboxInt(api->call(deviceId,mouse),id)||id<1||id>65535)return 0;
        MouseEvent event;event.time=eventTime();event.size=static_cast<uint16_t>(24+mouseSize);event.id=static_cast<uint16_t>(id);event.x=current.x;event.y=static_cast<float>(h)-current.y;
        event.dx=current.dx;event.dy=-current.dy;event.sx=current.sx;event.sy=current.sy;event.buttons=current.buttons;
        void* ptr=&event;void* args[]{&ptr};api->call(queueEvent,nullptr,args);
        queueKeyboard(current);
        {std::lock_guard lock(mutex);if(session==token)ack=processed?processed:ack;}cv.notify_all();return 1;
    }catch(...){return 0;}
}
int submit(uint64_t token,const ZmlInputV1* e,uint32_t timeout) {
    if(!e||!timeout||timeout>3000||GetCurrentThreadId()==mainThread)return 0;
    InputState check;if(!check.apply(*e))return 0;
    if((e->kind==ZML_KEY_DOWN||e->kind==ZML_KEY_UP)&&keyboardBits[e->key]<=0)return 0;
    std::unique_lock lock(mutex);if(!token||session!=token||queue.size()>=64)return 0;
    if(e->kind>=ZML_POINTER_DOWN&&e->kind<=ZML_POINTER_UP && (e->x<0||e->y<0||e->x>=static_cast<int>(width)||e->y>=static_cast<int>(height)))return 0;
    const auto seq=++serial,epoch=inputEpoch;queue.push_back({seq,*e});
    cv.wait_for(lock,std::chrono::milliseconds(timeout),[&]{
        return session!=token || inputEpoch!=epoch || ack>=seq;
    });
    // A cancelled worker must never clear a later session's queue. Wake the
    // whole cancelled batch so a newer acknowledgement cannot validate it.
    if(session!=token || inputEpoch!=epoch)return 0;
    if(ack>=seq)return 1;
    ++inputEpoch;queue.clear();input={};cv.notify_all();return 0;
}
int capture(uint64_t token,ZmlFrameSink sink,void* writer,uint32_t timeout) {
    if(!sink||!timeout||timeout>3000||GetCurrentThreadId()==mainThread)return 0;
    std::vector<uint8_t> bytes;uint32_t w,h;uint64_t seq;
    {
        std::unique_lock lock(mutex);
        if(!token||session!=token)return 0;
        if(!frameRequest){++frameTicket;frameWaiters=0;frameRequest=true;}
        const auto ticket=frameTicket,old=frameSerial;
        ++frameWaiters;
        cv.wait_for(lock,std::chrono::milliseconds(timeout),[&]{return session!=token || frameSerial>old;});
        if(session!=token)return 0;
        // A timed-out request must not block viewport initialization, consume
        // a future Present or cancel another worker still waiting for a frame.
        if(ticket==frameTicket && --frameWaiters==0)frameRequest=false;
        if(frameSerial==old || frame.empty())return 0;
        bytes=frame;w=width;h=height;seq=frameSerial;
    }
    sink(writer,bytes.data(),w,h,seq);return 1;
}
#ifdef ZML_AUTOMATION_FIXTURE
bool testCaptureInstall(){ready=installCapture();return ready;}
size_t testPendingInputs(){std::lock_guard lock(mutex);return queue.size();}
size_t testPendingFrames(){std::lock_guard lock(mutex);return frameRequest?frameWaiters:0;}
void testViewportEngine(Il2Cpp* fixture){api=fixture;ready=fixture!=nullptr;}
#endif
}
