# ZML (ZeroModLoader / ZMDModLoader)

适用于《明日方舟：终末地》的轻量级 Windows x64 模组加载器，提供官方启动器集成、在线模组索引、DLL 插件注入、IL2CPP 解析与 Lua 脚本热修补管线。

## 安装与更新

1. 从 [最新版发布页](https://github.com/sakevel/Endfield-ModLoader/releases/latest) 下载 **`ZMLSetup-…-win-x64.exe`**。安装器不包含模组；另一个 `ZML-…-win-x64.zip` 是独立框架，不能替代启动器集成。
2. 退出游戏和鹰角启动器（包括托盘），选择启动器根目录，点击「安装 / 修复」。从旧版升级也用这个入口，无需先卸载。不要把 ZIP 覆盖到安装目录。
3. 重新打开鹰角启动器，在「模组」→「获取模组」安装所需模组。勾选「加载模组」，再点击「开始游戏」。不勾选时按原方式启动。

若官方更新覆盖了启动器入口，请重新执行「安装 / 修复」。ZML 会核验更新后的官方入口，保留已安装模组和设置。若提示文件冲突，请保留备份，不要强行替换。详见[安装与卸载说明](https://github.com/sakevel/Endfield-ModLoader/blob/main/docs/INSTALLER.md)。

ZML 是非官方项目。请仅安装可信来源的模组，使用前了解游戏规则与账号风险。

## 功能特性

- **官方启动器无缝集成**：内置图形化管理面板，支持模组开关切换、启动前自检与在线模组一键下载安装。
- **动态 IL2CPP 解析与插件注入**：在游戏启动时注入 Native 插件，提供标准模组生命周期管理与拓扑依赖解析。
- **Lua 源码拦截修补管线**：支持在游戏加载 Lua 模块时拦截明文源码并进行动态插桩转换。
- **运行中动态切换**：支持兼容模组在游戏运行期间进行动态启停，在启动器修改启用状态后自动应用。详见 [运行时启停](docs/RUNTIME_TOGGLE.md)。
- **声明式配置服务**：提供统一的 INI 配置管理，支持游戏内原生配置菜单生成与热重载。
- **可选后台控制与临时隔离**：兼容模组可按需获取游戏画面和提交输入。隔离期间可指定一个已启用的协作模组，并保留双方依赖，不改写玩家的模组开关。

---

## 命令行启动

先用新版 ZMLSetup 安装或修复鹰角启动器集成。以下命令在启动器目录的 `ZML` 子目录中执行：

```powershell
.\ZMLModLoader.exe --official --dry-run  # 只校验本地组件，绝不启动
.\ZMLModLoader.exe --official            # 通过官方按钮启动，并为本次加载模组
```

已集成时，不带参数或使用 `--game` 指定已登记的游戏路径也走官方流程。请选中终末地，关闭模组面板，手动完成更新和登录。命令不会更改 DX11 或「加载模组」偏好，也不会在失败后直接启动客户端。

返回 `Official runtime loaded into PID <pid>.` 表示已核实新游戏进程和运行库加载，不代表已登录或已有可用画面。

---

## 模组开发

> 💡 **重要建议：编写模组请直接让 AI 开发**
>
> 终末地模组涉及底层 Unity IL2CPP 逆向、Native Hook、内存偏移以及游戏上层 Lua 的拦截注入。对于人类开发者而言手写样板代码极为繁琐。
>
> **强烈建议**：直接使用 [模组开发模板 (Endfield-ModTemplate)](https://github.com/sakevel/Endfield-ModTemplate)，将接口头文件 [`include/zml_plugin.h`](include/zml_plugin.h) 与你的具体需求直接提供给 AI，让 AI 编写 Native 逻辑和 Lua 补丁代码，而不是自己从头手啃反编译代码。

- **开发教程**：参见 [模组开发指南](https://github.com/sakevel/Endfield-ModLoader/blob/main/docs/DEVELOPMENT.md)。
- **API 规范**：参见 [Mod API 文档](docs/MOD_API.md)。
- **项目模板**：[Endfield-ModTemplate](https://github.com/sakevel/Endfield-ModTemplate)。
