# HyperSDK 模块总览

`HyperSDK` 是面向 Windows x64（`net11.0` / C# 15）的无 UI 核心业务库，不依赖 Avalonia 或 `System.Reactive`，仅使用 `ReactiveUI.Primitives 10.0.0`、`Microsoft.Windows.CsWin32 0.3.371`、`Iced 1.22.0` 与 `System.Security.Cryptography.ProtectedData 11.0.0`。

它同时服务四个调用方：
1. **`HyperLauncher`**（Avalonia 桌面 GUI）
2. **`HyperSDK.Mcp`**（跨宿主可复用的 MCP 工具集，仅依赖 `HyperSDK` + `ModelContextProtocol 2.4.0`）
3. **`HyperLauncher.Cli`**（无界面命令行工具，仅依赖 `HyperSDK` + `System.CommandLine 3.0.0`）
4. **独立 .NET 11 应用**（通过门面 [HyperSdkClient.cs](../../HyperSDK/HyperSdkClient.cs) 接入）

---

## 1. 目录结构

```text
HyperSDK/
├── HyperSdkClient.cs               # 独立宿主高层门面（Account / Content / Media / Deployment）
├── NativeMethods.txt / .json       # CsWin32 声明（useSafeHandles: false）
├── Abstractions/
│   ├── BootstrapContext.cs         # 启动器数据目录、渠道、设备 ID 与版本上下文
│   ├── IAccountService.cs          # IAccountService、IThirdPartySignIn、IAccountAgreementService、ITokenStore、IContentService、ContentUpdate
│   ├── ICatalogServices.cs         # IGameCatalogService、IGameRegistry、InstalledGame、GameInstallation、IGameSelectionService
│   ├── IChannelSwitchService.cs    # 渠道切换规划与执行契约
│   ├── IGameActionService.cs       # IGameActionService、IPreDownloadService、IIntegrityService、IntegrityReport、IDownloadCacheService
│   ├── IPlatformServices.cs        # IGameProcessLauncher、IShortcutService、IGameInjectionService、IMicrocodeService、IHardwareInfo、ISingleInstanceGuard、ITelemetry
│   ├── IRunAtLoginService.cs       # 当前用户开机自启契约
│   ├── ISettingsService.cs         # ISettingsService、ILocalizationService、LocaleInfo
│   └── Settings.cs                 # LauncherSettings、GameSettings、GameInjectionSettings、InjectionMethod
├── Api/                            # LauncherApiClient、LauncherHttpClientFactory、LauncherApiOptions、LauncherHardwareRulesClient、ResponseCache、ApiJsonContext 及请求/响应 DTO
├── Content/                        # ContentService、DiskResponseCache、MediaFileCache、LiveGameContentResolver、ManifestCrypto、OfficialMetadataCodec、ContentJsonContext / GameContentJsonContext
├── Download/                       # DownloadEngine、DownloadTransferBudget、TokenBucket、ResumeState、IntegrityVerifier、DiskSpacePreflight、ProgressPump、CdnUrlBuilder
├── Games/                          # KnownGames、GameProbe、GameRegistry、OfficialInstallLocator、GameConfigIni、GameCommandLine、GameLaunchProfile、GameProcessLauncher、GamesExeParentLauncher、WindowsGameInjectionService、RunningGameStore、DirectorySize、EndfieldLauncherMetadata、GameDashboard
├── Install/
│   ├── GameInstaller.cs            # 安装、校验与更新核心入口
│   ├── GameDeploymentService.cs    # SDK 独立部署门面（Install / CheckUpdate / Update）
│   ├── GameUninstallComponent.cs   # Authenticode 校验的终末地卸载组件调用
│   ├── Archives/                   # ArchiveExtractor（.NET 11 异步 ZIP + AES）、MultiVolumeArchive
│   ├── Manifests/                  # GameManifest、ManifestParser
│   ├── Official/                   # GameInstaller.OfficialInstall / OfficialUpdate、OfficialSdkTransfer、OfficialStaging、OfficialUpdateModels、OfficialUpdateState
│   ├── Patching/                   # IPatchApplier、NativeHdiffPatchApplier（AOT 链接 HDiff/hdiff.lib）、ManagedSingleStreamPatchApplier、NotSupportedPatchApplier
│   ├── Storage/                    # DurableFile、InstallPaths（PathSafety/LongPath）、InstallLock、DiskSpace、StorageMedia
│   └── Transfers/                  # IFileDownloader、LocalFileDownloader
├── Localization/                   # LocalizationService、QtPlaceholders
├── Models/                         # 跨层业务模型与 HyperSdkJsonContext
├── Orchestration/                  # MainButtonStateMachine、ButtonCaptions、GameActionService、GameActionSnapshotReader、PreDownloadService、IntegrityService、ChannelSwitchService、DownloadHost（含 InstallLocations）、BackgroundDownloadQueue、DownloadCacheService、GameCatalogService、OfficialGameCatalogSource、EngineFileDownloader、ProgressDisplay、ThrottledPublisher
├── Platform/                       # FileTelemetry、HardwareInfo、HardwareProbe、MicrocodeService、ShortcutService、WindowsRunAtLoginService、SingleInstanceGuard、SystemSleepRequest、Interop/（Authenticode、CpuId、RegistryReader、ShellLinkCom）
├── Resources/i18n/                 # 14 种语言嵌入式 JSON 资源
├── Selection/                      # GameSelectionService
├── Session/                        # AccountService、AccountApiClient、TokenStore（DPAPI）、PersistedSession
└── Storage/                        # SettingsService、SettingsDocument、StorageJsonContext、StoragePaths、OfficialConfigReader、OfficialConfigContainer
```

---

## 2. 相关配套工程

- **`HyperSDK.Mcp/`**：提供跨宿主复用的 MCP 工具集（`GameMcpToolset`、`GameMcpStateReader`、`GameMcpTools`、`GameVersionMcpTools`、`GameMaintenanceMcpTools`、`GameHomeMcpTools`、`AnnouncementMcpTools`、`AccountMcpTools`、`SettingsMcpTools`、`GameManifestFileLookup` 与 `McpToolJsonContext`），统一源生成 JSON 协议。
- **`HyperLauncher.Cli/`**：无界面命令行入口（`list`、`launch`、`install`、`update`、`predownload`、`verify`、`repair`、`channel`），支持 `--json`、`--quiet`、`--timeout`、`--log`，使用 C# 15 `union` 表示命令结果。
- **`HDiff/`**：`hdiff.vcxproj` 编译 Windows x64 静态库 `hdiff.lib`（HDiffPatch 5.1.3 + zlib 1.3.2 / Zstandard 1.5.7 / LZMA / bzip2 / LZ4），AOT 发布下由 `NativeHdiffPatchApplier` 经 `DirectPInvoke` 调用 `hdiff_apply`。

---

## 3. 核心设计原则与测试覆盖

- **前向可续作的官方暂存**：安装、正式热更新与预下载直接复用官方 `launcher_tmp/<UUID>/{download,decompress,predownload,preload,tmp}`、`download_sdk_config`（`OfficialSdkTransfer`）与 `update_state.data`（`OfficialUpdateState`）；文件替换走 `DurableFile.ReplaceAsync` 且最后原子提交 `config.ini`，无需旧版回滚日志。
- **单文件与分卷热更新**：正式更新优先按 `patch.patches[]` 复用校验通过的分卷并按需补下缺失分卷，用 `cd_key` 解密并应用 HDiff 差分，缺少 `patch.patches` 时回退单包 `patch.url`；提交后按 `verify_files` 复检并用完整文件回补异常条目。
- **单元测试（`HyperSDK.Tests`）**：19 个测试文件、64 项用例，覆盖命令行构造、能力门禁、渠道切换、设置与缓存、账号与会话过期、内容解析、官方 v2 更新、HDiff 差分、预下载、DLL 注入、`Games.exe` 父进程启动、开机自启回滚与 MCP 清单检索。
