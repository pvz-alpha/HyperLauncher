# 下载引擎、安装/热更新管线与账号会话

## 1. 下载引擎与共享预算（`HyperSDK/Download/`）

- **`IDownloadEngine` / `DownloadEngine`**（[HyperSDK/Download/DownloadEngine.cs](../../HyperSDK/Download/DownloadEngine.cs)）：
  - 接口提供 `IsRunning`、`SpeedLimitBytesPerSecond`、`RunAsync(items, progress, ct)`、`Pause()` 与 `Cancel(bool deletePartialFiles = false)`。
  - 采用**按文件并发**模型（`DownloadEngineOptions.MaxConcurrentFiles` 默认 20，由 `DownloadHost` 按设置限幅在 1–16），单文件使用单路 HTTP GET 配合 `Range: bytes={offset}-` 与 `If-Range` 顺序断点续传。
  - 断点持久化由 `ResumeState.cs`（`PartialFileState` + `ResumeStore`）通过 `DurableFile.WriteAllBytesAtomicAsync` 写入 `.hlpart.state`；当 `DownloadItem.UseDestinationAsPartial = true` 时（用于 `OfficialSdkTransfer`），直接以目标文件当前长度作为续传起点，与官方下载器互通断点。
- **`DownloadTransferBudget` & `TokenBucket`**：
  - `DownloadTransferBudget`（internal）组合 `AdjustableConcurrencyLimiter` 与 `TokenBucket`，暴露 `MaxParallelDownloads`、`SpeedLimitBytesPerSecond`（单位：**字节/秒**，`0` 为不限速）、`AcquireTransferSlotAsync`、`AcquireBytesAsync` 与 `ReturnBytes`。
  - `TokenBucket.AcquireAtMostAsync` 保留 16 KiB 最小授予下限，防止极低限速下读循环饥饿。
- **`IntegrityVerifier`**（[HyperSDK/Download/IntegrityVerifier.cs](../../HyperSDK/Download/IntegrityVerifier.cs)）：
  - 实现 `IIntegrityVerifier`，按清单并行计算 MD5，通过 `IProgress<DownloadState>?` 汇报进度，区分缺失文件、大小不符与哈希不符。

---

## 2. 安装、官方 v2 热更新与原生 HDiff 差分（`HyperSDK/Install/`）

### 官方暂存目录与前向续作
安装、正式更新与预下载均放弃旧版回滚日志（`InstallJournal` 已移除），统一使用官方目录布局 `launcher_tmp/<UUID>/`：
- `download/`：下载分卷与 `download_sdk_config`（`OfficialSdkTransfer`）
- `decompress/`：解压与 `patch_tmp` 差分输出
- `predownload/` 与 `preload/`：预下载工作区与校验后改名为 `<FileName>.tmp` 的预下载成品
- `update_state.data`（`OfficialUpdateState`）：记录当前更新步骤（`Patch` / `Verification`）与状态（`Started` / `Finished`），支持中断后直接从当前阶段续作。
- 所有写入经 `DurableFile`（支持 `LongPath.Io` 长路径前缀与跨卷原子替换）提交，最后原子更新加密 `config.ini`。

### 整包安装、正式热更新与预下载流程
1. **整包安装（`GameInstaller.OfficialInstall.cs`）**：具备 `OfficialCacheId` 与 `Packages` 时在 `launcher_tmp/<UUID>/{download,decompress}` 下执行官方分卷下载与异步解压（使用 .NET 11 `ZipArchive.CreateAsync` + `OpenAsync`）；非官方回退路径使用 `%TEMP%\HyperLauncher\transfer\<RootKey>`。
2. **预下载**：通过 `OfficialSdkTransfer` 下载加密分卷并校验 MD5，完成后经 `OfficialSdkTransfer.PublishAsync` 移入 `preload/`，不提前解压。
3. **正式 v2 热更新（`GameInstaller.OfficialUpdate.cs`）**：
   - 优先按 `patch.patches[]` 规划分卷并自动复用 `download`/`decompress`/`preload` 中已通过校验的本地分卷，缺失或损坏分卷用当次正式响应 URL 补下；仅当响应缺少 `patch.patches` 时才回退 `patch.url` 普通单包。
   - 使用服务端返回的 `cd_key` 异步解密 WinZip AES-256 分卷，解析 `patch.json` 与 `verify_files`。
   - **差分补丁（`HyperSDK/Install/Patching/`）**：`NativeHdiffPatchApplier` 在 Native AOT（`!RuntimeFeature.IsDynamicCodeSupported`）下直接调用静态链接的 `HDiff/hdiff.lib`（`hdiff_apply`），支持 `HDIFFSF20`、`HDIFF13`/`HDIFF19`、`HDIFFW26` 及无压缩/zlib/zstd/LZMA/bzip2/LZ4；Debug/JIT 环境下回退托管 `ManagedSingleStreamPatchApplier`（无压缩/zlib `HDIFFSF20`）。
   - 应用差分与复制完整文件后，按 `verify_files` 做最终校验，对缺失或损坏项自动从 CDN 拉取完整文件修复，最后执行删除清单并提交 `config.ini`。

### 路径安全、独立部署与卸载组件
- **`PathSafety`**（`HyperSDK/Install/Storage/InstallPaths.cs`）：拦截目录穿越、非法字符、末尾点/空格、Windows 保留设备名以及祖先目录重解析点/联结点。
- **`GameDeploymentService`**（`HyperSDK/Install/GameDeploymentService.cs`）：供 `HyperSdkClient` 独立调用的 `InstallAsync` / `CheckUpdateAsync` / `UpdateAsync` 门面。
- **`GameUninstallComponent`**（`HyperSDK/Install/GameUninstallComponent.cs`）：卸载终末地前对 `AntiCheatExpert/ACE-Setup64.exe` 执行 Authenticode 签名校验后再静默调用 `-q`。

---

## 3. 账号会话与选择状态（`HyperSDK/Session/` & `Selection/`）

- **`ITokenStore` / `TokenStore`**（[HyperSDK/Session/TokenStore.cs](../../HyperSDK/Session/TokenStore.cs)）：
  - 提供 `ReadAsync`、`WriteAsync`、`ClearAsync`，使用 Windows DPAPI（`DataProtectionScope.CurrentUser`）加密读写 `session.bin`（国服与国际服按各自 `BootstrapContext` 隔离保存）。
- **`AccountService`**（[HyperSDK/Session/AccountService.cs](../../HyperSDK/Session/AccountService.cs)）：
  - 实现 `IAccountService`、`IThirdPartySignIn` 与 `IAccountAgreementService`，通过 `AccountApiClient` 处理认证通信。
  - 状态与通知：`User`（`StateSignal<UserInfo?>`）、`SessionExpired`（`Signal<RxVoid>`）、`SessionRestricted`（`Signal<AccountRestriction>`），登录后每 30 分钟经 `/user/info/v1/basic` 校验会话。
  - 登录与换码：`RestoreAsync`、`ValidateSessionAsync`、`SendPhoneCodeAsync`、`SignInWithPasswordAsync`、`SignInWithPhoneCodeAsync`（均接受可选 `AccountSecurityVerifier` 处理极验 WebView2）、`CreateScanLoginAsync` / `PollScanLoginAsync`（国服扫码）、`CreateBrowserSignInLinkAsync`、`CreateRecoveryLinkAsync`、`SignOutAsync`、`SignInWithProviderAsync`（国际服第三方登录）及 `AcceptUpdatedAgreementAsync`。
- **`GameSelectionService`**（[HyperSDK/Selection/GameSelectionService.cs](../../HyperSDK/Selection/GameSelectionService.cs)）：
  - 维护当前选中游戏 `Current`（`StateSignal<Game?>`），`SelectAsync` 持久化 `LastGameAppCode`，`ReorderAsync` 直接更新 `LauncherSettings.GameOrder`。
