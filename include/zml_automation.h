#pragma once
#include "zml_plugin.h"
#ifdef __cplusplus
extern "C" {
#endif
// Optional extension. All buffers are callback-owned; no allocations cross DLLs.
// Begin/pump/end run on Unity's Lua thread; submit/capture run on workers only.
// Coordinates: client pixels, top-left origin. key: UnityEngine.KeyCode (not VK).
// The loader resolves Beyond's corresponding enum values from metadata.
enum ZmlInputKind { ZML_KEY_DOWN=1, ZML_KEY_UP=2, ZML_POINTER_DOWN=3,
    ZML_POINTER_MOVE=4, ZML_POINTER_UP=5, ZML_SCROLL=6, ZML_RESET_INPUT=7,
    ZML_POINTER_RELATIVE=8 }; // x/y are deltas; absolute position stays fixed.
typedef struct ZmlInputV1 { uint32_t size,kind; int32_t key,x,y,contact; } ZmlInputV1;
typedef void (*ZmlFrameSink)(void* writer,const uint8_t* bgr,uint32_t width,uint32_t height,uint64_t serial);
typedef struct ZmlAutomationV1 {
    uint32_t size,abi;
    uint64_t (*begin)(void* owner);
    void (*end)(uint64_t session);
    int (*pump)(uint64_t session);
    int (*submit)(uint64_t session,const ZmlInputV1* input,uint32_t timeout_ms);
    int (*capture)(uint64_t session,ZmlFrameSink sink,void* writer,uint32_t timeout_ms);
} ZmlAutomationV1;
typedef const ZmlAutomationV1* (*ZmlAutomationEntry)(void);
// ZMLRuntime.dll!ZML_GetAutomationV1. begin returns 0 if the verified contract is unavailable.
// Optional separate exports. Resolve by name; the Automation V1 table is unchanged.
// ZML_SetEngineViewportV1 is for an iconic game HWND only. The caller's
// dimensions must agree with Unity's current screen or live camera target.
typedef int (*ZmlClientViewportEntry)(uint64_t session, void* window);
typedef int (*ZmlEngineViewportEntry)(uint64_t session, void* window, int32_t width, int32_t height);
#ifdef __cplusplus
}
#endif
