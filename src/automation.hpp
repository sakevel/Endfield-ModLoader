#pragma once
#include "il2cpp.hpp"
#include "zml_automation.h"
namespace zml::automation {
void request();
bool requested();
bool install(Il2Cpp& api);
uint64_t begin();
void end(uint64_t token);
int pump(uint64_t token);
int clientViewport(uint64_t token, HWND window);
int engineViewport(uint64_t token, HWND window, int32_t width, int32_t height);
int submit(uint64_t token,const ZmlInputV1* input,uint32_t timeout);
int capture(uint64_t token,ZmlFrameSink sink,void* writer,uint32_t timeout);
}
