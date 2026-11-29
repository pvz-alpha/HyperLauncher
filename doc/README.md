# HyperLauncher 代码架构与设计文档

本目录面向开发者与维护者，按当前仓库代码结构记录 `HyperLauncher` 桌面应用、`HyperSDK` 核心库、`HyperSDK.Mcp` 共享 MCP 工具集、`HyperLauncher.Cli` 命令行与 `HDiff` 原生补丁库的设计与模块边界。

- **当前平台与技术栈**：Windows x64（`win-x64`）、`.NET 11`（`net11.0`，C# 15）、`Avalonia 12.1.6`、`ReactiveUI.Avalonia 12.1.7` + `ReactiveUI.Primitives 10.0.0`（lean 响应式管线，不依赖 `System.Reactive`）、`Microsoft.Extensions.DependencyInjection 11.0.0`、`FFmpeg.AutoGen 9.0.1.1`、`ModelContextProtocol 2.4.0`、`CsWin32 0.3.371`、`HDiffPatch 5.1.3`（`HDiff/hdiff.lib`）。
- **开源协议**：全仓库采用 `GPL-3.0-or-later`，详见根目录 [LICENSE](../LICENSE) 与 [HyperLauncher/THIRD-PARTY-NOTICES.md](../HyperLauncher/THIRD-PARTY-NOTICES.md)。

---

## 文档导航

### 1. 整体架构
- [架构总览与分层](architecture/01-overview.md) — 解决方案工程分布、技术栈、依赖边界与构建特性。
- [当前设计说明](architecture/current-design.md) — 端到端主链路：启动、DI、状态管理、UI 渲染、下载/热更新、账号、游戏进程与 MCP。
- [依赖注入容器（AppHost / CliHost）](architecture/02-di-container.md) — GUI 与 CLI 组合根注册模式、Keyed 服务与 `DialogViewModelFactory`。
- [ViewModel 与响应式层](architecture/03-viewmodel-layer.md) — `ReactiveUI.Primitives`（`Signal`/`StateSignal`/`SwitchTo`/`MultipleDisposable`）、`ViewModelBase` 与激活生命周期。
- [View 与主题控件层](architecture/04-view-layer.md) — 固定窗口外框、主题资源、自绘控件、背景模糊与浮层管理。
- [服务层与跨层接口](architecture/05-services.md) — `HyperLauncher/Services`、`Integrations/Mcp` 与 `HyperSDK/Abstractions` 契约说明。

### 2. 核心 SDK 与服务
- [HyperSDK 模块总览](hyperSDK/README.md) — 独立 `HyperSdkClient` 入口、目录分层与 `HyperSDK.Mcp` / CLI 复用关系。
- [API 客户端与缓存](hyperSDK/api-client.md) — `LauncherApiClient`、源生成 JSON、`ResponseCache` / `DiskResponseCache` 与区域配置。
- [内容解析与媒体缓存](hyperSDK/content-cache.md) — `ContentService`、`MediaFileCache`、`RemoteImage` 与多语言本地化。
- [下载、安装、更新与会话](hyperSDK/download-install-session.md) — 分块下载、官方 v2 热更新、`NativeHdiffPatchApplier` 与国服/国际服会话。
- [游戏探测、启动与注入](hyperSDK/games.md) — `GameProbe`、`GameRegistry`、`GameProcessLauncher`、`GamesExeParentLauncher` 与 `WindowsGameInjectionService`。
- [状态机与业务编排](hyperSDK/orchestration.md) — `MainButtonStateMachine`、`GameActionService`、`PreDownloadService`、`IntegrityService`、`ChannelSwitchService` 与 `DownloadHost`。
- [设置与本地服务](services/SettingsAndServices.md) — `SettingsService`、运行状态持久化、桌面快捷方式、自启、托盘与 MCP 宿主服务。

### 3. 专题与界面模块
- [FFmpeg 动态壁纸控件](features/ffmpeg-video-surface.md) — `FfmpegVideoSurface` 的 D3D11VA 硬解、软件回退、动态缩放、`HighResolutionWaiter` 与双缓冲绘制。
- [媒体与背景管线](features/media-pipeline.md) — 静态图/视频缓存、内存源回退、`ArtworkCache` 与壁纸切换衔接。
- [界面动效与过渡](features/ui-animations.md) — 壁纸交叉淡化、双层热点、沉浸过渡、看板入场、轮播、弹层与拖拽排序。
- [视图与自定义控件清单](views/Views.md) — `MainWindow`、页面视图、对话框视图及各自定义控件职责。
- ViewModel 专题：
  - [MainViewModel](viewmodels/MainViewModel.md)
  - [GameHomeViewModel](viewmodels/GameHomeViewModel.md)
  - [GameRailViewModel & AllGamesViewModel](viewmodels/GameRailViewModel.md)
  - [PrimaryActionViewModel](viewmodels/PrimaryActionViewModel.md)
  - [DashboardViewModel](viewmodels/DashboardViewModel.md)
  - [NoticePanel、BannerCarousel 与对话框 ViewModel](viewmodels/NoticePanelAndDialogs.md)

---

## 核心执行链路速览

1. **启动与初始化**：`Program.Main` 解析命令行/协议参数（含 `--register-links`、`--enable-run-at-login`、`--remove-managed-games`、`--game`、`hyperlauncher://open?ta=...`）并通过 `SingleInstanceGuard` 保持单实例；`App.Initialize` 启用全局 `HoverTip.UseForTextTips()`；`App.OnFrameworkInitializationCompleted` 构建 `AppHost`、加载设置、创建 `MainWindow` 与 `TrayLifecycleService`，同时启动进程重连/扫描、5 分钟内容刷新、系统恢复监听与按设置启停的 `GuiMcpServer`。
2. **主页内容与呈现**：`GameHomeViewModel` 联合观察当前选中游戏、界面语言与发行方变化，触发 `IContentService.LoadAsync(appCode, language, token)` 并通过 `.SwitchTo()` 自动取消过期请求；壁纸静态图经 `BackgroundArt` + `ArtworkCache` 渲染，动态视频由 `FfmpegVideoSurface`（优先 D3D11VA 硬解）播放，热点按静态/动态壁纸分为 `StaticHotspot` 与 `VideoHotspot` 两层。
3. **安装、官方 v2 热更新与预下载**：`GameActionService` 与 `PreDownloadService` 共用 `DownloadHost` 的后台调度队列、限速预算与系统防休眠请求；更新与预下载直接复用官方 `launcher_tmp/<UUID>` 暂存结构与 `OfficialUpdateState`（`update_state.data`），AOT 发布下通过静态链接的 `HDiff/hdiff.lib`（`NativeHdiffPatchApplier`）应用 `HDIFFSF20` / `HDIFF13` / `HDIFFW26` 差分，缺失或损坏项按 `verify_files` 回退完整文件修复。
4. **游戏启动与辅助链路**：`GameProcessLauncher` 构造官方参数顺序的命令行，支持终末地 512 MiB 启动空间检查、`Launcher.meta` 写入、异常排查自动计数、可选 `Games.exe` 父进程启动（`GamesExeParentLauncher`）及 Windows x64 DLL 注入（`WindowsGameInjectionService`）。

---

## 本地构建与验证基线

```powershell
# Debug 构建与单元测试（HyperSDK.Tests 当前包含 19 个测试文件 / 64 项用例）
dotnet restore HyperLauncher.slnx
dotnet build HyperLauncher.slnx -c Debug
dotnet test HyperLauncher.slnx -c Debug --no-build

# Native AOT 发布（GUI 发布需 Visual Studio「使用 C++ 的桌面开发」工具链编译 HDiff/hdiff.lib）
dotnet publish HyperLauncher.Cli\HyperLauncher.Cli.csproj -c Release -r win-x64 /p:PublishAot=true
dotnet publish HyperLauncher\HyperLauncher.csproj -c Release -r win-x64 /p:PublishAot=true
```
