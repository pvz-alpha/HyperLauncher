# 服务层与跨层接口

服务分为三部分：
1. **`HyperSDK/Abstractions/` 与实现**：无 UI 依赖的核心业务契约与 Windows 平台实现，供 GUI、CLI、MCP 与独立 SDK 共用。
2. **`HyperLauncher/Services/`**：GUI 专用的导航、弹窗协调、区域账号路由、卸载/校验/启动交互门禁与系统唤醒监听。
3. **`HyperLauncher/Integrations/Mcp/` 与 `HyperSDK.Mcp/`**：跨宿主共享 MCP 工具与 GUI 专用 HTTP 监听/窗口交互扩展。

---

## 1. GUI 应用服务（`HyperLauncher/Services/`）

| 分组 | 服务 | 职责 |
| :--- | :--- | :--- |
| `Accounts/` | `RegionalAccountService` | 实现 `IAccountService`，按 `LauncherSettings.Publisher` 在国服与 Keyed 国际服 `AccountService` 间路由并转发会话流 |
| `Accounts/` | `CharacterBindingService`、`CharacterLookup` | 管理国际服多服务器角色绑定（持久化到 `LauncherSettings.GameRoleBindings`）与默认角色解析 |
| `Content/` | `ContentLinkService`、`SafeLink` | 校验 HTTPS 白名单并按 `need_token` 换取官方浏览器短时登录码；`SafeLink.Open` 返回 `bool` |
| `Dialogs/` | `DialogService` | 暴露 `IDialogService`（`closed record DialogRequest`、确认弹窗 `ConfirmAsync(ConfirmRequest)` 与待确认状态） |
| `Games/` | `GamePrimaryActionFlow` | 协调主按钮/预下载前的协议确认、购买校验、显卡驱动建议、更新空间确认与运行中游戏检查 |
| `Games/` | `GameIntegrityFlow`、`GameUninstallFlow`、`GameUninstallSurveyService` | 完整性校验确认流、卸载确认与卸载问卷拉取（含运行中进程与活动传输检查） |
| `Games/` | `GamePurchaseGate`、`EndfieldDriverAdvisory`、`RunningGameGuard`、`LauncherShortcutService` | 买断资格检查、终末地驱动规则提醒、关闭运行中游戏提示、桌面快捷方式创建 |
| `Notifications/` | `ToastService` | `IToastService` 底部轻提示流 |
| `Shell/` | `NavigationService`、`LauncherProtocolGate`、`SystemResumeMonitor`、`TrayLifecycleService` | 页面导航（含 `AllGames` 退场过渡）、协议版本核对、系统休眠恢复/网络变化监听、托盘关闭与单实例激活 |

---

## 2. MCP 服务边界（`HyperSDK.Mcp/` & `HyperLauncher/Integrations/Mcp/`）

- **共享层（`HyperSDK.Mcp`）**：`GameMcpStateReader`、`GameMcpToolset`、`GameMcpTools`、`GameVersionMcpTools`、`GameMaintenanceMcpTools`、`GameHomeMcpTools`、`AnnouncementMcpTools`、`AccountMcpTools`、`SettingsMcpTools`、`GameManifestFileLookup`。
- **GUI 宿主层（`HyperLauncher/Integrations/Mcp`）**：`GuiMcpServer`（监听 `127.0.0.1` Streamable HTTP + Bearer Token）、`GuiMcpDispatch`（切到 UI 线程）、`GuiMcpOperations`、`GuiMcpPresentationTools`、`GuiMcpAccountTools`、`GuiMcpCharacterTools`、`GuiMcpSettingsTools`（扩展开发模式、DLL 注入门禁与游戏设置页打开）。

---

## 3. HyperSDK 核心抽象契约（`HyperSDK/Abstractions/`）

### `ISettingsService` & `ILocalizationService`（`ISettingsService.cs` / `Settings.cs`）
- `ISettingsService`：提供 `Launcher`、`LauncherChanged`、`GameChanged`（新订阅回放已有游戏设置）、`GetGame(appCode)`、`UpdateLauncherAsync(mutate)`、`UpdateGameAsync(appCode, mutate)`、`LoadAsync`、`FlushAsync`。
  - `LauncherSettings` 含语言、发行方（`Publisher`）、安装根目录、桌面快捷方式偏好、上次选中游戏、游戏排序、角色绑定、协议接受记录、下载并发（默认 8）与限速（字节/秒）、托盘偏好（`CloseToTrayPreference`）、开机自启、沉浸态、动态壁纸、减少动效、`AuditMode`、`DevMode`、`McpEnabled`/`McpPort`/`McpToken`、窗口位置与微代码确认标记。
  - `GameSettings` 含 `AppCode`、安装路径、版本、自动更新预留、渲染模式（默认 `Vulkan`）、驱动提醒静默时间戳、启动参数、预约状态、渠道/服务器 ID、自动预下载、`DeepProfiler`/`DeepProfilerLaunchCount`、问卷更新时间、`UseGamesExeLaunch`（终末地专用）与 `Injection`（`GameInjectionSettings`）。
- `ILocalizationService`：提供 `Language`、`Available`、`LanguageChanged`（`StateSignal<string>`）、索引器 `this[key]`、`Get(key)`、`Format(key, args)`、`SetLanguage(tag)`。嵌入式 JSON 资源位于 `HyperSDK/Resources/i18n/`，支持 **14 种语言**（`zh-CN`、`zh-TW`、`en-US`、`ja-JP`、`ko-KR`、`ru-RU`、`es-MX`、`pt-BR`、`de-DE`、`fr-FR`、`th-TH`、`vi-VN`、`id-ID`、`it-IT`），回退 `en-US`，支持 Qt `%1`/`%2` 占位符。

### `IAccountService` & `IContentService`（`IAccountService.cs`）
- `IAccountService`：`User`、`SessionExpired`（`IObservable<RxVoid>`）、`SessionRestricted`（`IObservable<AccountRestriction>`）、`CurrentUser`、`RestoreAsync`、`ValidateSessionAsync`、`SendPhoneCodeAsync`、`SignInWithPasswordAsync`、`SignInWithPhoneCodeAsync`、`CreateScanLoginAsync`、`PollScanLoginAsync`、`CreateBrowserSignInLinkAsync`、`CreateRecoveryLinkAsync`、`SignOutAsync`。同文件亦定义 `IThirdPartySignIn`、`IAccountAgreementService` 与 `ITokenStore`（`ReadAsync`/`WriteAsync`/`ClearAsync`）。
- `IContentService`：`Content`、`Updates`（`IObservable<ContentUpdate>`，携带 `AppCode`/`Language`/`Content`/`Publisher`）、`CurrentContent`、`CurrentUpdate`、`LoadAsync(appCode, language, ct)`、`RefreshAsync`、`PreloadAsync`、`LoadGameImagesAsync`、`LoadDashboardAsync`、`LoadSurveyAsync`、`LoadGameAccountsAsync`。

### `IGameCatalogService`、`IGameRegistry` & `IGameSelectionService`（`ICatalogServices.cs`）
- `IGameCatalogService`：维护游戏目录列表与状态聚合。
- `IGameRegistry`：探测并按 `appcode` 聚合多渠道安装实例（`InstalledGame` + `Installations`），后台通过 `DirectorySize.MeasureAsync` 统计占用空间。
- `IGameSelectionService`：管理当前选中游戏并持久化 `LastGameAppCode` 与 `GameOrder`。

### `IGameProcessLauncher` & `IGameInjectionService`（`IPlatformServices.cs`）
- `IGameProcessLauncher`：`Running`、`Exited`、`IsRunning(appCode)`、`LaunchAsync(game, settings, ct)`、`ReattachAsync`、`ScanInstalledProcessesAsync`、`CloseTrackedGameAsync`。
  - `GameProcessLauncher` 集成终末地 512 MiB 启动空间检查、`EndfieldLauncherMetadata.WriteAsync`、`DeepProfiler` 10 次启动自动关闭、`GamesExeParentLauncher`（终末地 `UseGamesExeLaunch`）与 `RunningGameStore` 进程跨重启重连。
- `IGameInjectionService`：`Inject(int processId, GameInjectionSettings settings)`。
  - `WindowsGameInjectionService` 仅接受明确配置的本地绝对 `.dll` 路径（拒绝相对路径与 NTFS ADS），校验 64 位目标进程（`IsWow64Process`），按本地 RVA + 目标进程 `kernelbase.dll` 基址解析导出，支持 `RemoteThread`（`LoadLibraryW` + `Module32FirstW` 回查）与 `ThreadContext`（`Iced` 生成 `cld` + `LoadLibraryExW` + `GetLastError` + `pause` 自旋桩，代码页 `RW -> RX` + `FlushInstructionCache`，完成后恢复原始 `CONTEXT_FULL_AMD64` 与挂起计数）。

### 编排、更新与平台辅助服务
- `IGameActionService` / `IPreDownloadService` / `IIntegrityService` / `IDownloadCacheService` / `IChannelSwitchService`：共用 `DownloadHost`（并发/限速预算、`BackgroundDownloadQueue`、`SystemSleepRequest`）、官方暂存（`OfficialStaging` / `OfficialSdkTransfer` / `OfficialUpdateState`）与 `IPatchApplier`（`NativeHdiffPatchApplier` + `HDiff/hdiff.lib`）。
- `IMicrocodeService` / `IHardwareInfo` / `LauncherHardwareRulesClient`：硬件探测、远端显卡驱动与 Intel 13/14 代 `0x12B` 微代码检测。
- `IShortcutService` / `IRunAtLoginService` / `ISingleInstanceGuard` / `ITelemetry`：桌面快捷方式（源生成 COM）、当前用户开机自启（含校验回滚）、单实例命名管道与滚动文件日志 `FileTelemetry`。
- `HyperSdkClient`（`HyperSDK/HyperSdkClient.cs`）：面向独立 .NET 11 宿主的高层 SDK 门面（封装 `Account`、`Content`、`Media`、`Deployment`）。
