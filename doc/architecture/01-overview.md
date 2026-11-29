# 架构总览与工程分层

## 1. 技术栈与运行约束

| 维度 | 当前实现 |
| :--- | :--- |
| 运行时与语言 | Windows x64（`win-x64`）、`.NET 11`（`net11.0`，C# 15：`closed`、`union`、`field`、`Lock`、集合表达式） |
| 桌面 UI 框架 | `Avalonia 12.1.6`（`Desktop`、`Themes.Fluent`、`Fonts.Inter`、`Skia`）+ `Avalonia.Controls.WebView 12.1.2`（登录交互验证） |
| 响应式框架 | `ReactiveUI.Avalonia 12.1.7` + `ReactiveUI.Primitives 10.0.0`（lean 管线，零 `System.Reactive` 依赖） |
| 依赖注入 | `Microsoft.Extensions.DependencyInjection 11.0.0`（支持 Keyed Services 与 AOT 友好构造） |
| 视频解码 | `FFmpeg.AutoGen 9.0.1.1` + `HyperLauncher/runtimes/win-x64/native/`（LGPL-3.0 共享库，D3D11VA 硬解 + 软件回退） |
| 原生差分库 | `HDiffPatch 5.1.3`（`HDiff/hdiff.vcxproj` 编译为静态库 `hdiff.lib`，AOT 下经 `DirectPInvoke` 静态链接） |
| Win32 / 底层互操作 | `Microsoft.Windows.CsWin32 0.3.371`（`useSafeHandles: false`）、源生成 COM（`BuiltInComInteropSupport=false`）、`Iced 1.22.0` |
| MCP 与命令行 | `ModelContextProtocol 2.4.0` / `ModelContextProtocol.AspNetCore 2.4.0`、`System.CommandLine 3.0.0`、`QRCoder 1.8.1` |
| 构建与发布约束 | `Directory.Build.props` 开启 AOT/裁剪/单文件分析，一方 `IL2xxx`/`IL3xxx` 视为错误；禁用反射 JSON 序列化（`JsonSerializerIsReflectionEnabledByDefault=false`） |

---

## 2. 解决方案与目录结构

`HyperLauncher.slnx` 包含 5 个 .NET 工程，配合原生 C 补丁工程 `HDiff/` 与安装器脚本 `packaging/`：

```text
HyperLauncher/
├── HyperLauncher/                  # Avalonia Windows x64 桌面应用（PublishAot=true）
│   ├── Assets/                     # 图标、封面、背景与面板纹理（AvaloniaResource）
│   ├── Composition/                # AppHost、DialogViewModelFactory、LauncherBootstrap、命令行/协议清理
│   ├── Controls/
│   │   ├── Games/                  # GameRail、GameCard、GameStateBadge、PrimaryActionButton、ActionMenuButton、DownloadProgressCard、ProgressVisuals
│   │   ├── Home/                   # BannerCarousel、NoticePanel、MediaRail、MediaRailHighlight、HotspotPanel、SidebarFlyout、DashboardVisuals
│   │   ├── Overlays/               # HoverPopup、HoverTip、TooltipBubble、ToastHost、ToastCard
│   │   └── Rendering/              # FfmpegVideoSurface、HighResolutionWaiter、BackgroundArt(+ArtworkCache)、BackdropBlur
│   ├── Integrations/Mcp/           # GuiMcpServer（Streamable HTTP）及 GUI 专用 MCP 工具与调度
│   ├── Licenses/                   # 第三方与 GPL/LGPL/OFL/Apache 许可正文
│   ├── Presentation/               # Motion、RemoteImage
│   ├── runtimes/win-x64/native/    # FFmpeg 原生动态库（LGPL-3.0-or-later）
│   ├── Services/                   # Accounts/、Content/、Dialogs/、Games/、Notifications/、Shell/
│   ├── Themes/                     # Palette、Typography、Animations、Geometry、Icons、DashboardArt、MediaIcons、Assets、Controls/
│   ├── ViewModels/                 # Shell/、Home/、Games/、Dialogs/{Accounts,Confirmations,Notifications,Settings}/
│   └── Views/                      # MainWindow、WindowVisibilityTransition、Pages/、Panels/、Dialogs/
│
├── HyperSDK/                       # 无 UI 依赖的核心业务 SDK（严禁引用 Avalonia）
│   ├── Abstractions/               # 服务接口、Settings 与共享业务契约
│   ├── Api/                        # LauncherApiClient、源生成 JSON 上下文、ResponseCache
│   ├── Content/                    # ContentService、DiskResponseCache、MediaFileCache、OfficialMetadataCodec
│   ├── Download/                   # EngineFileDownloader、DownloadRateLimiter、ProgressPump、LimitedReadStream
│   ├── Games/                      # KnownGames、GameProbe、GameRegistry、GameProcessLauncher、GamesExeParentLauncher、WindowsGameInjectionService、DirectorySize
│   ├── Install/                    # Archives/、Manifests/、Official/、Patching/、Storage/、Transfers/、GameInstaller、GameDeploymentService
│   ├── Localization/               # LocalizationService 与 Qt 占位符格式化
│   ├── Models/                     # 游戏、账号、内容、下载与安装共享模型
│   ├── Orchestration/              # MainButtonStateMachine、GameActionService、PreDownloadService、IntegrityService、ChannelSwitchService、DownloadHost
│   ├── Platform/                   # HardwareInfo、HardwareProbe、MicrocodeService、ShortcutService、RunAtLogin、SingleInstanceGuard、Interop/
│   ├── Resources/i18n/             # 14 种语言嵌入式 JSON 词条
│   ├── Selection/                  # GameSelectionService
│   ├── Session/                    # AccountService、TokenStore（DPAPI）
│   ├── Storage/                    # SettingsService、StorageJsonContext、FileTelemetry
│   └── HyperSdkClient.cs           # 面向独立宿主的高层 SDK 门面
│
├── HyperSDK.Mcp/                   # 可跨宿主复用的 MCP 工具集（仅依赖 HyperSDK + ModelContextProtocol）
├── HyperLauncher.Cli/              # 无界面命令行入口（仅依赖 HyperSDK，PublishAot=true）
├── HyperSDK.Tests/                 # xUnit 单元测试与回归测试（19 个测试文件 / 64 项用例）
├── HDiff/                          # HDiffPatch 5.1.3 + zlib/zstd/LZMA/bzip2/LZ4 静态库 C 工程
└── packaging/                      # Inno Setup 7 安装器脚本与构建脚本
```

---

## 3. 分层与依赖边界

```text
  HyperLauncher (GUI)       HyperLauncher.Cli (CLI)       独立 SDK 宿主
     │          │                      │                        │
     │          ▼                      │                        │
     │    HyperSDK.Mcp ────────────────┼───────────────────────►│
     │          │                      │                        │
     ▼          ▼                      ▼                        ▼
                    HyperSDK (无 UI 依赖，纯 Windows x64 业务层)
                                       │
                        (AOT 发布静态链接 hdiff.lib / HDiff)
```

- **`HyperSDK` 保持 UI 无关**：不引用 Avalonia、ReactiveUI.Avalonia 或 GUI ViewModel；UI 与 CLI 仅通过 `HyperSDK.Abstractions` 接口和模型与之交互。
- **`HyperSDK.Mcp` 共享协议与工具**：封装游戏状态、版本与清单查询/单文件直链、公告、账号/角色与通用设置工具；窗口导航、弹窗确认、开发模式/DLL 注入门禁与 Streamable HTTP 监听留在 `HyperLauncher/Integrations/Mcp/`。
- **`HyperLauncher.Cli` 独立组合**：拥有独立的 `CliHost`，不加载 Avalonia 或任何 GUI 资产。

---

## 4. AOT、原生互操作与工程硬约束

1. **Native AOT 与裁剪安全**：
   - 全仓库禁止反射 JSON 序列化，所有模型统一注册到各模块的 `JsonSerializerContext`。
   - Avalonia XAML 开启编译绑定（`x:CompileBindings="True"` + 显式 `x:DataType`）。
   - 优先使用 C# 15 `closed` 类型层次、`union` 穷尽结果与 `field` 属性关键字，减少动态分发和无效状态。
2. **原生互操作规范**：
   - Win32 API 统一通过 `CsWin32` 生成（`NativeMethods.json` 设置 `"useSafeHandles": false`，调用方在 `finally`/`Dispose` 中显式关闭句柄）。
   - COM（如桌面快捷方式 `ShellLinkCom.cs`）在 `BuiltInComInteropSupport=false` 下使用源生成绑定。
   - `HDiff/hdiff.lib` 在 `PublishAot=true` 时通过 `HDiff/hdiff.targets` 触发 MSBuild 编译并以 `DirectPInvoke` 静态链接 `hdiff_apply`；Debug 运行时自动回退到托管补丁器 `ManagedSingleStreamPatchApplier`。
3. **原生视频管线**：
   - `FfmpegVideoSurface` 懒加载 `runtimes/win-x64/native/` 下的 FFmpeg DLL，优先使用 D3D11VA 硬件解码（失败时进程内自动回退最多 4 线程软件解码），按控件实际像素缩小输出并使用高精度可等待计时器 `HighResolutionWaiter` 控制帧节拍。
