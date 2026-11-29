# 设置持久化、本地化与宿主平台服务

## 1. 设置服务（`SettingsService`）

[HyperSDK/Storage/SettingsService.cs](../../HyperSDK/Storage/SettingsService.cs) 实现 `ISettingsService` 与 `IDisposable`：

- **存储路径**：`<DataDirectory>\settings.json`（默认 `%LOCALAPPDATA%\HyperLauncher\settings.json`），结构由 `SettingsDocument`（`schema_version = 1`、`launcher`、`games`）经 `StorageJsonContext` 源生成序列化（snake_case，带缩进）。
- **单写入者与防抖落盘**：`UpdateLauncherAsync(mutate)` 与 `UpdateGameAsync(appCode, mutate)` 在 `Lock _gate` 下原子更新内存快照并立即推送 `LauncherChanged`（`StateSignal<LauncherSettings>`）与 `GameChanged`（新订阅时自动回放当前所有游戏设置）；磁盘写入经 500ms 防抖（最大延迟 2 秒）和 `DurableFile` 原子替换提交；损坏文件会被隔离到备份路径而不直接覆写。
- **首次运行官方导入**：当 `importOfficialOnFirstRun: true` 且本地尚无 `settings.json` 时，通过 `OfficialConfigReader` 导入官方启动器的基础偏好。

### `LauncherSettings` 与 `GameSettings` 字段概览（[HyperSDK/Abstractions/Settings.cs](../../HyperSDK/Abstractions/Settings.cs)）

- **`LauncherSettings`**：
  - 基础与展示：`Language`（默认 `"zh-CN"`）、`Publisher`（默认 `LauncherRegion.China`）、`InstallRoot`（可空）、`CreateDesktopShortcutOnInstall`（默认 `true`）、`LastGameAppCode`、`GameOrder`、`ImmersionMode`、`DynamicWallpaper`（默认 `true`）、`ReduceMotion`、`Window`（`WindowPlacement?`）。
  - 下载与系统：`MaxParallelDownloads`（默认 `8`）、`DownloadSpeedLimit`（`long`，单位**字节/秒**，0 为不限速）、`LastDownloadSpeedLimit`、`CloseToTrayPreference`（`bool?`，`CloseToTray` 为 `[JsonIgnore]` 投影，首次关闭可弹窗询问）、`RunAtLogin`、`MicrocodeNoticeAcknowledged`（`microcode_notice_ack`）。
  - 账号/协议与扩展：`GameRoleBindings`（`GameRoleBinding` 列表）、`AcceptedProtocolVersions`（按 `LauncherRegion` 映射）、`AuditMode`、`DevMode`、`McpEnabled`、`McpPort`（默认 `7999`）、`McpToken`。
- **`GameSettings`**：
  - `AppCode`、`InstallPath`、`InstalledVersion`、`AutoUpdate`、`RenderMode`（默认 `RenderMode.Vulkan`）、`NvidiaDriverWarningSnoozedUntil`、`GpuDriverWarningSnoozedUntil`、`LaunchArguments`、`IsBooked`、`ServerId`、`AutoPreDownload`、`DeepProfiler`、`DeepProfilerLaunchCount`、`SurveyLastUpdate`、`UseGamesExeLaunch`（仅终末地，以 `Games.exe` 父进程启动）及 `Injection`（`GameInjectionSettings`：`Enabled`、`Method` = `RemoteThread`/`ThreadContext`、`DllPaths`，`init` 访问器用 C# 15 `field` 自动归一化 `null`）。

---

## 2. 本地化服务（`LocalizationService`）

[HyperSDK/Localization/LocalizationService.cs](../../HyperSDK/Localization/LocalizationService.cs) 从 `HyperSDK/Resources/i18n/*.json`（嵌入为 `HyperSDK.i18n.<tag>.json`）加载 **14 种语言**：

`zh-CN`、`zh-TW`、`en-US`、`ja-JP`、`ko-KR`、`ru-RU`、`es-MX`、`pt-BR`、`de-DE`、`fr-FR`、`th-TH`、`vi-VN`、`id-ID`、`it-IT`（缺词回退 `en-US`）。

- `LanguageChanged` 由 `StateSignal<string>` 驱动（订阅即得当前语言）；支持 `this[key]`、`Get(key)`、`Format(key, args)` 与 `QtPlaceholders`（`%1`–`%9` 占位符）。
- 对话框与页面 ViewModel 直接订阅 `LanguageChanged` 刷新绑定，不依赖 `System.Reactive`。

---

## 3. 托盘、单实例与桌面平台服务

- **`TrayLifecycleService`**（`HyperLauncher/Services/Shell/TrayLifecycleService.cs`）：
  - 拦截主窗口 `Closing` 事件（`WindowCloseReason.WindowClosing`）：首次关闭（`CloseToTrayPreference is null`）弹确认窗询问最小化到托盘还是退出；存在活跃下载/校验/安装时退出前二次确认；托盘隐显经 `MainWindow.HideToTray()` / `ShowAndActivate()` 执行渐隐渐显。
  - 监听 `ISingleInstanceGuard.ActivationRequested`，收到第二实例参数（含 `--game=...` 或 `hyperlauncher://open?ta=...`）时切换目标游戏并唤醒主窗口。
- **`IShortcutService` / `ShortcutService` & `LauncherShortcutService`**：
  - `IShortcutService` 提供 `CreateDesktopShortcutAsync(name, targetPath, arguments, iconPath, ct)` 与 `DesktopShortcutExists(name)`（通过源生成 COM `ShellLinkCom.cs` 写入 `.lnk`）。
  - GUI 的 `LauncherShortcutService` 提取对应游戏图标，创建指向 `HyperLauncher.exe --game={ProductName} --reason=4` 的快捷方式。
- **`WindowsRunAtLoginService`**（`HyperSDK/Platform/WindowsRunAtLoginService.cs`）：读写当前用户 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，无需管理员权限，并在写入失败时回滚状态。
- **`MicrocodeService` & `HardwareInfo`**：通过 `HardwareProbe`、`CpuId` 与 `LauncherHardwareRulesClient` 检测 Intel 第 13/14 代处理器及 `0x12B` 微代码阈值。
- **`FileTelemetry`**（`HyperSDK/Platform/FileTelemetry.cs`）：异步队列写入 `<DataDirectory>\logs\launcher.log`，单文件 2 MiB 滚动保留 4 份历史日志。
- **`SystemResumeMonitor`**（`HyperLauncher/Services/Shell/SystemResumeMonitor.cs`）：监听系统唤醒（`WM_POWERBROADCAST`）、会话切换（`WM_WTSSESSION_CHANGE`）与网络状态变化，触发主页内容刷新。

---

## 4. GUI 专属流程与门禁服务（`HyperLauncher/Services/`）

| 服务 | 职责 |
| :--- | :--- |
| `RegionalAccountService`、`CharacterBindingService`、`CharacterLookup` | 国服/国际服双账号路由与国际服多服务器角色绑定 |
| `ContentLinkService`、`SafeLink` | 白名单 HTTPS 链接校验与登录态换码外跳 |
| `NavigationService`、`DialogService`、`ToastService` | `GameHome`/`AllGames`/`NotAvailable` 导航、`closed record DialogRequest` 与确认弹窗、底部 Toast |
| `GamePrimaryActionFlow`、`GameIntegrityFlow`、`GameUninstallFlow`、`GameUninstallSurveyService` | 围绕 `GameActionService` 组织安装/更新确认、完整性校验、卸载与卸载问卷流程 |
| `GamePurchaseGate`、`EndfieldDriverAdvisory`、`RunningGameGuard`、`LauncherProtocolGate` | 买断资格校验、终末地驱动提醒、关闭运行中游戏引导与地区协议版本核对 |
| `GuiMcpServer`（`Integrations/Mcp/`） | 按 `LauncherSettings` 启停本机 Streamable HTTP MCP 服务，桥接共享 `HyperSDK.Mcp` 与 GUI 扩展工具 |
