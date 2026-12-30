# 测试与验证指南

本文档汇总 Endfield Mod Loader 的自动化测试套件与功能验证方法。

## 0.6.2 模组更新检查

- 在本地测试索引中经「获取模组 → 更新」验证版本变化和开关保留。旧版目录保存在扫描范围外，管理器和 CLI 均只应识别一份模组。
- 覆盖 ZIP 根目录与单层子目录两种布局、启用或停用偏好与包默认值相反、缺少 DLL 时交换后回滚，以及真实重复 ID 拒绝覆盖。

## 0.6.1 发布检查

- **升级和卸载**：从上一公开版安装器提取原始载荷，用独立启动器目录和测试客户端验证升级、中断回滚、重复安装、`--official --dry-run` 及卸载。检查原入口、模组数据和设置；对官方更新覆盖入口、替换网页、删除旧版本目录的情况，保留已验证的新基线，拒绝覆盖来源不明的文件。
- **启动器**：在本地 Chromium 测试页联调真实 CLI 和桥接服务，覆盖冷启动与复用、只点一次原按钮、取消无重放、保留 DX11 和加载模组偏好。其他游戏、登录、更新、遮罩和禁用按钮不应触发启动。原生 Qt 隐藏窗口另测图标补全、保留原图标与托盘窗口不被唤出。
- **可选接口**：`automation_state`、`automation_capture` 验证键鼠状态、真实 D3D11 WARP 隐藏交换链的 BGR 读回、视口初始化、并发超时和旧会话失效。`isolation`、`activation_lua` 验证单个协作模组、双方依赖保留、心跳、到期恢复以及隔离期间玩家修改开关后的恢复。
- **发行文件**：独立 ZIP 和安装器内的同名运行库、CLI、Lua API 应完全一致；面板、更新检查、文件属性和包名应对应同一版本。安装器不含模组、官方客户端、Qt DLL 或本机安装记录。

这些检查不使用真实游戏账号，不能替代在线登录、任务栏显示、最小化后的持续渲染和模组业务任务实测。

---

## 自动化测试体系

本项目包含单元测试、注入测试、服务集成测试以及启动器 Web UI 的端到端测试。

### 1. CTest 核心测试套件

构建完成后，在 `build` 目录下运行 CTest 即可执行所有本地自动化测试：

```powershell
ctest --test-dir build -C Release --output-on-failure
```

测试套件涵盖以下模块：

- **CoreTests (`tests/core_tests.cpp`)**：
  - XXTEA 加密 / 解密与 Base64 编解码 roundtrip 测试。
  - Lua 脚本补丁注入与锚点唯一性校验。
  - 模组 Manifest（`mod.ini`）解析、格式校验与非法路径隔离。
  
- **DependencyTests (`tests/dependency_tests.cpp`)**：
  - 模组依赖图分析与拓扑排序算法。
  - 循环依赖检测、缺失依赖拒绝与禁用依赖处理。

- **ServicesTests (`tests/services_tests.cpp`)**：
  - 模组配置注册表（Registry）与声明式 INI 配置存取校验。
  - Lua API 映射及数据类型转换测试。

- **InjectionFixture (`tests/injection_fixture.cpp` / `tests/injection_e2e.ps1`)**：
  - 独立 Win32 进程上的 DLL 远程注入与卸载回滚验证。
  - 插件初始化异常时的安全退出与子进程资源清理机制。

---

### 2. 启动器与安装器测试

#### 安装器单元测试 (`tests/installer_tests.cs`)

覆盖安装引擎、备份机制与卸载恢复：

```powershell
.\tools\build-installer.ps1
```

测试点包含：
- 启动器目录定位与文件哈希校验。
- 官方启动器文件的安全备份与冲突处理。
- 卸载流程中的状态还原与自定义模组数据保留。

#### 启动器 Web 界面测试 (`tests/installer_web_tests.py`)

使用 Playwright 测试嵌入官方启动器中的模组管理界面：

```powershell
python tests/installer_web_tests.py --start build/installer/InstallerTests.exe build/installer/payload.zip build/tests/Release/InjectionFixture.exe
```

测试点包含：
- 启动器胶囊按钮的嵌入与展开。
- 模组管理侧边栏的弹出、搜索、筛选与开关切换。
- DOM 变更与主题自适应。

---

## 手动与实机验证清单

在真机环境下部署时，可按照以下清单验证核心交互：

1. **安装器流程**：
   - 安装器能正确检测启动器路径。
   - 安装完成后启动器主界面出现「模组」按钮及「加载模组」复选框。

2. **启动与注入**：
   - 勾选「加载模组」并点击「开始游戏」，客户端能顺利加载已启用的模组。
   - 未勾选时按原生模式启动，不加载任何模组 DLL。

3. **模组热修补**：
   - 模组声明的 Lua 变换能在游戏加载阶段正常生效。
   - 修改模组配置后能在游戏内正常热重载。
4. **运行时启停**：
   - 在启动器中切换模组开关，游戏内可在不重启的情况下应用生效。
   - 依赖项与主模组遵循正确的启停拓扑顺序。

---

### 3. 运行时启停测试

- **ActivationTests (`tests/activation_tests.cpp`)**：
  - 模组运行状态无锁查询接口验证。
  - 常驻模组拓扑排序与可选包依赖隔离。
  - 活动状态提交、重入保护与原子变更。

- **Lua 运行时生命周期测试 (`tests/activation_lua.py`)**：
  - Lua 主线程生命周期回调调度与状态同步。
  - 安全点检查（`prepare`）推迟与重试机制。
  - 依赖关系反向停用与正向启动验证。

