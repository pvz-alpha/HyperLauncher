# 状态机与业务编排（`HyperSDK/Orchestration/`）

## 1. 主按钮状态机（`MainButtonStateMachine`）

[HyperSDK/Orchestration/MainButtonStateMachine.cs](../../HyperSDK/Orchestration/MainButtonStateMachine.cs) 为纯函数状态机，按优先级将安装状态、远端更新、活动任务、队列、预约、停服与买断资格折叠为唯一 `MainButtonState`：

`QueuingDownload` → `Downloading` → `CheckingDownloadZip` → `Installing` → `CheckingGameComplete` → `PrepareStartGame` → `InGame` → `GameServiceStopped` → `DisableDownload` → `DownloadPaused` → `DownloadExcept` → `Unbook` → `Booked` → `NeedPurchase` → `NeedLogin` → `ContinueDownload` → `UpdateGame` → `StartGame` → `DownloadGame`

- `ButtonCaptions` 负责把各状态映射为本地化文案键；`ProgressDisplay` 统一格式化字节数、百分比、速率与剩余时间。
- UI 侧由 `PrimaryActionViewModel` 投影状态、`HoverLabel`、`Ratio`、悬停 `DownloadCardModel` 与 `PreDownloadButtonPresentation`，并通过 `GamePrimaryActionFlow` 处理确认弹窗与前置检查。

---

## 2. `DownloadHost` 与多任务调度

[HyperSDK/Orchestration/DownloadHost.cs](../../HyperSDK/Orchestration/DownloadHost.cs) 统筹全部下载与安装运行时资源：

- **共享传输预算（`DownloadTransferBudget`）**：`BindSettings(ISettingsService)` 订阅 `LauncherSettings.MaxParallelDownloads`（限幅 1–16）与 `DownloadSpeedLimit`（字节/秒），实时作用于正在进行和新建的 `EngineFileDownloader`（通过无参 `CreateFileDownloader()` 获取）。
- **后台下载队列（`BackgroundDownloadQueue`）**：在 `OrchestrationOptions.ScheduleGameDownloads = true` 时（GUI 默认开启），同一时刻仅执行一个游戏下载任务；用户手动启动另一款游戏的下载时，前台任务自动抢占并暂停当前可暂停的下载任务入队，完成后自动续作。
- **防休眠保护（`SystemSleepRequest`）**：当 `KeepSystemAwakeDuringGameTasks = true` 时，下载/安装/校验期间向 Windows 申请电源防休眠请求，任务结束自动释放。
- **安装路径校验（`InstallLocations`）**：同文件提供默认安装根目录计算与 `CheckInstallLocation`（禁止安装到启动器目录及路径过长检查）。

---

## 3. 核心编排服务

### `GameActionService`（主操作编排）
- 统筹首次安装、正式更新（`EstimateUpdateAsync` / `StartUpdateAsync`）、完整性修复（`StartIntegrityCheckForInstallationAsync`）、游戏启动（`InvokeAsync` / `LaunchRegisteredGameAsync`）与卸载（`TryUninstallAsync`）。
- 实现 `IStagedDataOwner`；内部维护 `ThrottledPublisher<T>` 节流发布进度与状态快照（`GameActionSnapshotReader`）。
- 正式更新优先走 `patch.patches[]`（复用校验通过的本地/预下载分卷、异步 `ZipArchiveEntry.OpenAsync` AES 解密、`NativeHdiffPatchApplier` 差分及 `verify_files` 复检修复），无 `patch.patches` 时回退单包 `patch.url`；中断后依据 `OfficialUpdateState`（`update_state.data`）和 `OfficialSdkTransfer` 前向续作。
- 维护操作前按安装路径申请跨进程互斥锁 `InstallLock`，防止多工具同时修改同一游戏目录。

### `PreDownloadService`（独立预下载编排）
- 管理 `PreDownloadPlan`（`Available` / `Expired` / `Unavailable`），使用 `BackgroundDownloadQueue` 与 `OfficialSdkTransfer` 在 `launcher_tmp/<UUID>/predownload` 下载并校验加密分卷，完成后发布至 `launcher_tmp/<UUID>/preload`（不解压）。
- 实现 `IStagedDataOwner` 与 `StopTransferForUninstallAsync`，预下载进行中允许继续启动当前版本游戏。

### `IntegrityService`、`ChannelSwitchService` 与 `DownloadCacheService`
- **`IntegrityService`**（`HyperSDK/Orchestration/IntegrityService.cs`）：封装 `GameInstaller.VerifyAsync` 与修复流程，向 GUI 与 CLI 统一输出 `IntegrityReport`。
- **`ChannelSwitchService`**（`HyperSDK/Orchestration/ChannelSwitchService.cs`）：规划并执行官服/哔哩哔哩服等渠道的清单差异替换（支持暂停、恢复、取消与进度发布）。
- **`DownloadCacheService`**（`HyperSDK/Orchestration/DownloadCacheService.cs`）：协调全部 `IStagedDataOwner`（`GameActionService` 与 `PreDownloadService`），统计并清理各游戏 `launcher_tmp/<UUID>` 暂存、`OfficialUpdateState` 及孤立传输目录。
- **`GameCatalogService` & `OfficialGameCatalogSource`**：融合本地注册表与远端批量状态（停服、预约、下载开关），以 `IGameCatalogService` / `IGameStateSink` 驱动左侧栏、全部游戏页与主按钮。
