# 游戏探测、启动、渠道与进程管理

## 1. 已知游戏定义（`KnownGames`）

[HyperSDK/Games/KnownGames.cs](../../HyperSDK/Games/KnownGames.cs) 以官方 `appcode` 作为跨渠道稳定标识，声明三款支持游戏及能力开关：

| 游戏 | 国服 `AppCode` | 国际服 `GlobalAppCode` | `ProductName` | 默认 / 官方目录名 | 专属能力 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| 明日方舟 | `GzD1CpaWgmSq1wew` | — | `Arknights` | `Arknights` / `Arknights Game` | — |
| 明日方舟：终末地 | `6LL0KJuqHBVz33WK` | `YDUTE5gscDZ229CW` | `Endfield` | `Arknights Endfield` / `Endfield Game` | `SupportsRenderMode`、`SupportsDeepProfiler`、`SupportsGamesExeLaunch` |
| 泡姆泡姆 | `Vp2jukCCSUGztqli` | — | `POPUCOM` | `POPUCOM` / `POPUCOM Game` | — |

`KnownGames.PublisherAppCode(appCode, LauncherRegion)` 按发行方映射对应 `appcode`；所有远端 CDN 地址均由运行时接口下发，不写死在 `KnownGames` 中。

---

## 2. 安装探测与注册表聚合（`GameProbe` & `GameRegistry`）

- **`GameProbe`**（[HyperSDK/Games/GameProbe.cs](../../HyperSDK/Games/GameProbe.cs)）：
  - 解析安装目录中的加密 `config.ini`（`GameConfigIni`）、Unity `<ProductName>_Data/app.info` 与可执行文件路径，识别渠道、子渠道与版本。
  - `FindInstallForRelinkAsync` 支持在用户手选目录或其子目录中定位有效安装以便重关联。
- **`GameRegistry`**（[HyperSDK/Games/GameRegistry.cs](../../HyperSDK/Games/GameRegistry.cs)）：
  - 汇总 `GameSettings.InstallPath`、`GameRegistryOptions.AdditionalRoots`、`InstallLocations.ParentRoot` 以及 `OfficialInstallLocator.FindLauncherRoots`（同时读取 `HKCU\Software\Hypergryph\Launcher`、`HKCU\Software\GRYPHLINK\Launcher` 及 Uninstall 注册表项）。
  - 按 `appcode` 将同一游戏多个渠道目录聚合为一个 `InstalledGame`（内含 `Installations` 列表与活动实例），后台调用 `DirectorySize.MeasureAsync`（基于 `FileSystemEnumerable<long>` 并跳过重解析点）异步统计磁盘占用。

---

## 3. 命令行构造与进程启动（`GameProcessLauncher`）

[HyperSDK/Games/GameProcessLauncher.cs](../../HyperSDK/Games/GameProcessLauncher.cs) 实现 `IGameProcessLauncher`（暴露 `Running`、`Exited`、`IsRunning`、`LaunchAsync`、`ReattachAsync`、`ScanInstalledProcessesAsync`、`CloseTrackedGameAsync`）：

### 启动参数顺序（`GameCommandLineBuilder` & `GameLaunchProfile`）
按官方模板顺序拼接（不把 `AppCode` 作为命令行参数）：
1. 语言：`-launcher_lang={0}`
2. 渲染模式（仅终末地支持）：`DirectX11` 时附加 `-force-d3d11`（`Vulkan` 默认不附加开关）
3. 异常排查模式（仅终末地支持）：开启时附加 `-BeyondGameDeepProfiler`，成功启动累计 10 次后自动关闭（`DeepProfilerLaunchCount`）
4. 用户自定义参数：`GameSettings.LaunchArguments`（按字符数上限 `MaxUserArgumentLength = 500` 截断）
5. 可选追踪参数：`-tracking_code="{0}"`
6. 子渠道：`-launcher_sub_channel={0}`

### 启动前后行为
- **安全门禁与磁盘预检**：拒绝启动外部启动器二进制（`Launcher.exe`、`Games.exe`、`Updater.exe`、`Patch.exe`、`Uninstall.exe`）；终末地启动前检查目标卷至少 512 MiB 可用空间（不足时返回 `IsBlockedByLowDiskSpace = true`）。
- **权限与启动方式**：默认使用普通 `CreateProcess`（继承启动器当前用户权限），独立宿主遇到 `ERROR_ELEVATION_REQUIRED (740)` 时自动回退 `runas`。
- **终末地 `Games.exe` 父进程启动（`GamesExeParentLauncher`）**：当 `GameSettings.UseGamesExeLaunch` 为真且游戏支持 `SupportsGamesExeLaunch` 时，按 SHA-256 校验将游戏目录的 `PlatformProcess.exe` 原子复制为启动器运行目录下的 `Games.exe`，以 `CREATE_SUSPENDED | CREATE_NO_WINDOW` 启动并通过 `PROC_THREAD_ATTRIBUTE_PARENT_PROCESS` 启动游戏；创建完成后将 `Games.exe` 纳入 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` 作业对象并移交 `TrackedProcess`，游戏或启动器退出时自动终止 `Games.exe` 且不影响运行中的游戏。
- **元数据写入**：GUI 宿主开启 `writeLauncherMetadata: true`，启动终末地成功后将渠道对应的启动器 `appCode` 编码写入 `U8Data/config/Launcher.meta`（`EndfieldLauncherMetadata`）。
- **进程追踪与跨重启重连**：通过 `RunningGameStore` 持久化 PID、启动时间与映像路径；启动器重启后经 `ReattachAsync` 核对启动时间与映像路径恢复追踪，周期性 `ScanInstalledProcessesAsync` 使用 512 字符栈缓冲 + `ArrayPool<char>` 回退的 `QueryFullProcessImageName` 发现外部启动的游戏。

---

## 4. Windows x64 DLL 注入（`WindowsGameInjectionService`）

[HyperSDK/Games/WindowsGameInjectionService.cs](../../HyperSDK/Games/WindowsGameInjectionService.cs) 实现 `IGameInjectionService`：
- 仅当 `GameSettings.Injection.Enabled == true` 且 `DllPaths` 非空时触发；前置校验全部绝对 `.dll` 路径（拒绝相对路径、不存在文件与 NTFS ADS），并在失败时如实汇报 `InjectedCount = 0`。
- 通过 `IsWow64Process` 拒绝 32 位目标进程，等待 loader 就绪后以本地 RVA + 目标进程 `kernelbase.dll` 基址（`Module32FirstW`/`Module32NextW`）解析导出地址。
- 支持两种策略：
  - **`RemoteThread`**：分配远程路径页并以 `CreateRemoteThread` 调用 `LoadLibraryW`；超时或等待失败时保留远程页避免 UAF，`GetExitCodeThread` 为 0 时回查远程模块完整路径处理 4 GiB 边界截断。
  - **`ThreadContext`**：使用 `Iced` 生成 `cld` + `sub rsp, 0x20` + `LoadLibraryExW(LOAD_WITH_ALTERED_SEARCH_PATH)` + `GetLastError` + `pause` 自旋桩；单页对齐数据块、代码页 `PAGE_READWRITE -> PAGE_EXECUTE_READ` + `FlushInstructionCache`；在统一 `finally` 中先暂停并恢复原始 `CONTEXT_FULL_AMD64`，确认脱钩后再释放远程内存与恢复挂起计数。
- 注入失败或调用取消时，`GameProcessLauncher` 立即终止刚创建的游戏进程（及挂起的 `Games.exe`）且不登记为运行中。

---

## 5. 多渠道与渠道转换（`ChannelSwitchService`）

- `GameChannel`（[HyperSDK/Orchestration/ChannelSwitchModels.cs](../../HyperSDK/Orchestration/ChannelSwitchModels.cs)）定义已知渠道：`Official`（`1/1`，国服）、`Bilibili`（`2/2`，国服）与 `Gryphline`（`6/6`，国际服，启动器 `appCode = "TiaytKBUIEdoEwRT"`）。
- 目标渠道已存在本地安装目录时，设置页仅通过 `IGameRegistry.SelectInstallationAsync` 切换活动实例；目标渠道未安装时，由 `ChannelSwitchService` 拉取源/目标正式清单计算差异，规划后经 `GameInstaller.UpdateAsync` 原子替换差异文件并移除源渠道独有文件。
