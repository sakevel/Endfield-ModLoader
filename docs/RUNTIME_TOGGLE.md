# 运行时模组启停规范

ZML 0.5.0 起支持模组在游戏运行期间进行动态启停，玩家在启动器中切换模组开关后即可在游戏内自动应用。

## 机制说明

- **常驻代码控制**：声明支持运行时切换的模组在游戏启动时完成加载与类型绑定，并在启用状态发生变化时通过生命周期接口撤销或重新激活功能。
- **状态与依赖安全**：
  - 启停顺序遵循依赖拓扑：先停用依赖方，后停用被依赖库；启用时反之。
  - 模组可在关键业务交互（如编辑界面打开中）时推迟启停，待安全时机再行切换。
  - 本地存档与配置文件在停用期间保持完好。
- **新模组安装**：首次安装新模组或替换 DLL 文件仍需重启游戏生效。

---

## 模组接入契约

### 1. Manifest 声明
在模组 `mod.ini` 中声明：
```ini
runtime_toggle=true
```

### 2. Native 接口 (`include/zml_activation.h`)
Native 插件通过 `ZMLRuntime.dll!ZML_GetActivationV1` 获取状态查询服务：

```c
typedef struct ZmlActivationV1 {
    uint32_t size, abi;
    int (*is_active)(void* owner);        // 查询自身是否处于激活状态（无锁）
    int (*is_mod_active)(const char* id); // 查询指定模组是否处于激活状态
} ZmlActivationV1;
```

在拦截钩子与事件回调中，模组应先检查 `is_active`，非激活状态下直接放行原版函数逻辑。

### 3. Lua 生命周期接口
通过 `ZML/Api` 注册启停回调：

```lua
-- 检查模组是否已启用
local active = ZML.is_enabled('my-mod')

-- 注册生命周期处理器
ZML.register_lifecycle('my-mod', {
    -- 安全点检查（返回 true 允许切换，返回 false + 原因推迟切换）
    prepare = function(enabled)
        return not is_editing, '请先关闭编辑界面'
    end,
    -- 状态变更回调
    changed = function(enabled)
        if enabled then
            enable_features()
        else
            restore_clean_state()
        end
    end,
})

-- 监听任意模组运行时状态变更
local unsubscribe = ZML.subscribe_runtime(function(id, enabled)
    refresh_ui()
end)
```

## 自动化的临时隔离租约（0.6.1 起）

`ZML.begin_isolation(id)` 成功时返回 token，失败时返回 `nil, error`。申请者须已启用且支持运行时启停。隔离保留申请者与递归依赖，暂时停用其他活动模组。需要调用 `ZML.sync_runtime()` 并等安全点和清理成功后才能开始自动化。无法安全停用的旧模组会让申请失败；不会强行卸载 DLL。

0.6.1 起，可用 `ZML.begin_isolation_with(id, peer)` 一次申请一个协作模组。两者必须不同、当前均已启用且支持运行时启停；保留双方及其依赖，其他模组仍隔离。不能启用已停用的模组。缺失、同名、协作者不兼容或已有租约时拒绝；调用方可显式降级为单模组隔离。沿用同一套心跳、到期清理及结束接口，不改变磁盘启用状态。

`ZML.heartbeat_isolation(token)` 续期 10 秒；`ZML.end_isolation(token)` 释放并同步恢复当前磁盘目标列表，返回同步结果。异常路径也必须结束租约；已过期时调用 `sync_runtime()` 恢复。不修改任何用户 `mod.ini` 或设置，结束时不覆盖用户在任务期间作出的持久开关变更。

同一时间只有一份租约，过期或不匹配的 token 不能续期或结束当前租约。过期后在下一次激活同步时恢复；若 Unity/Lua 主循环暂停，恢复也须等它重新运行。此功能协调可信模组的生命周期，不是安全沙箱。
