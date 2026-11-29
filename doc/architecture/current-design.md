# HyperLauncher 当前设计说明

本文档按执行链路串联当前仓库（`.NET 11` / C# 15 / `Avalonia 12.1.6` / `ReactiveUI.Primitives 10.0.0`）的桌面端、SDK、MCP、CLI 与原生补丁库设计。

---

## 1. 进程启动与宿主生命周期

- **`HyperLauncher/Program.cs`**：
  - 调用 `LauncherArguments.Parse(args)` 解析命令行与自定义协议参数（`--game=...`、`--reason=...`、`hyperlauncher://open?ta=...` 及安装器调用的 `--register-links`、`--unregister-links`、`--enable-run-at-login`、`--remove-managed-games`）。
  - 通过 `SingleInstanceGuard` 维持单实例；若已有主实例运行，将本次激活命令转发给主实例后退出。
  - 启动 Avalonia 桌面运行时（注：FFmpeg 原生库路径不在 `Program.cs` 初始化，而是在 `FfmpegVideoSurface` 首次使用时懒加载）。
- **`HyperLauncher/App.axaml.cs`**：
  - `Initialize()` 加载 `App.axaml` 主题并启用 `HoverTip.UseForTextTips()`。
  - `OnFrameworkInitializationCompleted()` 构建 `AppHost`、加载设置、对齐开机自启、应用启动激活游戏参数、创建 `MainWindow` 与 `TrayLifecycleService`。
  - 并发执行初始化：恢复国服/国际服账号会话、刷新游戏目录与注册表、重连并扫描运行中游戏（`ReattachAsync` / `ScanInstalledProcessesAsync`），订阅下载/预下载交互请求、会话过期/受限事件、`SystemResumeMonitor`、5 分钟定时刷新与 5 秒进程扫描，以及按 `LauncherSettings.McpEnabled` 启停 `GuiMcpServer`。
  - 应用退出时经 `AppHost.Shutdown()` 释放所有托管服务与后台计时器。

---

## 2. 依赖注入与多宿主边界

- **GUI 组合根（`AppHost`）**：区分 `AddServices` 与 `AddViewModels`；使用 Keyed Services 隔离国际服 `LauncherApiClient` / `AccountService` 及无重定向账号 `HttpClient`；短生命周期弹窗由 `DialogViewModelFactory` 按 `DialogRequest` 构造。
- **CLI 组合根（`HyperLauncher.Cli/Composition/CliHost.cs`）**：仅引用 `HyperSDK`、`Microsoft.Extensions.DependencyInjection` 与 `System.CommandLine`，完全不加载 Avalonia。
- **独立 SDK 门面（`HyperSDK/HyperSdkClient.cs`）**：供第三方 .NET 11 应用直接复用账号、内容缓存、媒体缓存与部署服务。
- **共享 MCP 工具（`HyperSDK.Mcp`）**：提供游戏列表/状态、版本与清单文件搜索/直链、下载维护、主页/公告、账号/角色与通用设置工具；GUI 宿主的 HTTP 监听、窗口导航、弹窗确认与开发模式/DLL 注入门禁留在 `HyperLauncher/Integrations/Mcp/`。

---

## 3. 响应式数据流与 ViewModel

- 全仓库采用 lean `ReactiveUI.Primitives`（`Signal<T>`、`StateSignal<T>`、`ReplaySignal<T>`、`RxVoid`、`MultipleDisposable`、`.SwitchTo()`），无 `System.Reactive` 依赖。
- 核心 ViewModel：
  - `MainViewModel`：页面导航（`GameHome`、`AllGames`、`NotAvailable`）、顶栏账号下拉菜单、充值入口、终末地 BIOS 微代码提醒弹层与会话级沉浸态切换。
  - `GameHomeViewModel`：联合响应游戏选择、界面语言与发行方变化，管理静态/动态壁纸、双层热点（`StaticHotspot` / `VideoHotspot`）、右侧媒体栏（`MediaLinks`）、问卷入口（`SurveyViewModel`）与角色看板（`DashboardViewModel`）。
  - `GameRailViewModel` & `AllGamesViewModel`：共享 `GameListViewModel`，驱动左侧游戏栏与全部游戏页网格、批量远端封面/背景拉取、悬停预览/预取与拖拽排序。
  - `PrimaryActionViewModel`：映射 `MainButtonStateMachine`、`PreDownloadButtonPresentation` 与悬停 `DownloadCardModel`，交互确认交由 `GamePrimaryActionFlow` / `GameIntegrityFlow`。
  - `BannerCarouselViewModel` & `NoticePanelViewModel`：8 张轮播预载与自动轮播、公告页签切换与 MCP 条目定位。

---

## 4. 界面渲染、壁纸与对话框架构

- **窗口与页面**：固定 `1312 × 754` 透明外框（`16,16,16,18` 边距、`24px` 圆角、双面板独立投影）。主页壁纸默认无全局渐变遮罩；有动态壁纸时顶部 `180 × 80` 热区触发 `300ms` 壁纸切换胶囊（`BackdropBlur 4px`）与 `90px` 顶部渐暗层。右侧媒体栏使用 `BackdropBlur 6px` 与独立圆角阴影层。
- **视频与静态图**：`BackgroundArt` 使用 `ArtworkCache` 全分辨率解码并按 `Overscan = 1.027` 居中裁剪；`FfmpegVideoSurface` 优先 D3D11VA 硬解（失败自动回退 4 线程软解）、按显示像素缩小输出、用 `HighResolutionWaiter` 控制帧节拍并尊重 Skia `CurrentOpacity`，支持切换游戏 `300ms` 淡出与同游戏切静态 `800ms` 淡出（`CloseDelay`）。
- **对话框与覆盖层**：`IDialogService` 使用 C# 15 `closed record DialogRequest`（8 种请求）和结构化 `ConfirmRequest`；`DialogHost` 经 `DialogViewModelFactory` 实例化视图模型，通过 `OverlayLayer` 居中显示弹窗、管理 `HoverPopup` 模态遮蔽并承载 `ToastHost`，同时实现 `IDialogPlatform`（含 WebView2 极验验证窗口 `AccountVerificationWindow`）。

---

## 5. 下载、官方 v2 热更新与差分补丁

- **共享调度（`DownloadHost`）**：通过 `DownloadTransferBudget`（并发上限 1–16 + 令牌桶限速）、`BackgroundDownloadQueue`（单活动下载队列，前台任务自动抢占挂起后台任务）和 `SystemSleepRequest` 统一管理所有下载与更新任务。
- **官方暂存与断点互通**：整包安装、正式热更新与预下载直接读写目标游戏目录下的 `launcher_tmp/<UUID>/{download,decompress,predownload,preload,tmp}`、`download_sdk_config`（`OfficialSdkTransfer`）与 `update_state.data`（`OfficialUpdateState`），支持与官方启动器跨边续传。
- **差分与修复**：
  - 正式更新按 `patch.patches[]`（缺失该字段时回退单包 `patch.url`）复用已校验分卷并用 `cd_key` 解密 WinZip AES-256 归档。
  - AOT 发布通过 `HDiff/hdiff.lib`（`NativeHdiffPatchApplier`）支持 `HDIFFSF20`、`HDIFF13`、`HDIFFW26` 差分（无压缩/zlib/zstd/LZMA/bzip2/LZ4）；Debug 下自动回退托管 `ManagedSingleStreamPatchApplier`。
  - 提交后按 `verify_files` 校验，损坏或缺失文件自动从 CDN 完整文件回补；`config.ini` 最后原子提交，保证中断可前向续作。
- **渠道管理（`ChannelSwitchService`）**：支持按 `appcode` 聚合官服（`1/1`）、哔哩哔哩服（`2/2`）与国际服（`6/6`）安装实例，已有目标渠道安装时仅切换活动实例，未安装时按清单差异规划并原子替换。

---

## 6. 账号、游戏进程与辅助能力

- **账号会话**：`AccountService` 覆盖国服密码/短信/扫码登录、极验 WebView2 验证、DPAPI 加密持久化、30 分钟周期校验、会话过期与受限账号（封禁/待删除/注销冷静期）处理、浏览器短时登录码换取，以及国际服第三方登录与协议确认；GUI 通过 `RegionalAccountService` 统一路由。
- **游戏进程管理（`GameProcessLauncher`）**：
  - 严格按官方顺序生成启动参数，支持终末地 512 MiB 空间预检、`Launcher.meta` 写入、异常排查 10 次自动关闭、进程 PID 跨重启重连（`RunningGameStore`）与后台进程扫描。
  - 终末地支持审计模式下的 `UseGamesExeLaunch`（`GamesExeParentLauncher`）：将游戏目录 `PlatformProcess.exe` 校验复制为启动器同目录 `Games.exe`，挂起启动并经 `PROC_THREAD_ATTRIBUTE_PARENT_PROCESS` 作为父进程启动游戏，通过 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` 与 `TrackedProcess` 保证游戏或启动器退出时清理 `Games.exe`。
  - 支持按游戏配置的 Windows x64 DLL 注入（`WindowsGameInjectionService`，`RemoteThread` / `ThreadContext`）。
- **验证基线**：`HyperSDK.Tests` 包含 19 个测试文件、64 项自动化回归用例，覆盖命令行、能力门禁、设置、缓存、账号、MCP、官方 v2 更新、HDiff、DLL 注入与 `Games.exe` 父进程启动；UI 与真实大文件下载另需实窗实盘验证。
