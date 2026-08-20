# HyperSDK 概述

## 定位

HyperSDK 是项目的业务层，**不引用 Avalonia**。UI 层通过 HyperSDK/Abstractions/ 中的接口访问业务服务。

## 项目结构

`
HyperSDK/
├── Abstractions/       # 接口定义（UI 通过此层访问服务）
│   ├── IAccountService.cs
│   ├── IContentService.cs
│   ├── IGameRegistry.cs
│   ├── IGameSelectionService.cs
│   ├── ISettingsService.cs
│   └── ...
├── Api/                # 启动器 HTTP API 客户端
│   ├── LauncherApiClient.cs
│   ├── LauncherApiOptions.cs
│   ├── LauncherHttpClientFactory.cs
│   └── DTOs 与 JSON 源生成上下文
├── Content/            # 媒体缓存与内容解析
│   ├── MediaFileCache.cs
│   ├── DiskResponseCache.cs
│   └── ContentService.cs
├── Download/           # 下载引擎
│   ├── DownloadEngine.cs (IDownloadEngine)
│   ├── DownloadTransferBudget.cs
│   ├── TokenBucket.cs
│   └── ResumeState.cs
├── Games/              # 游戏注册与启动
│   ├── GameRegistry.cs
│   ├── GameProcessLauncher.cs
│   ├── KnownGames.cs
│   └── GameCatalogService.cs
├── Install/            # 安装与更新
│   ├── GameInstaller.cs
│   ├── IntegrityVerifier.cs
│   ├── PathSafety.cs
│   └── InstallJournal.cs
├── Localization/       # 多语言
│   └── LocalizationService.cs
├── Models/             # 领域模型
├── Orchestration/      # 编排层
│   ├── DownloadHost.cs
│   ├── PrimaryAction.cs
│   ├── PreDownloadService.cs
│   └── GameActionService.cs
├── Platform/           # 平台抽象
│   ├── HardwareInfo.cs
│   ├── WindowsRunAtLoginService.cs
│   └── ShortcutService.cs
├── Selection/          # 游戏选择
│   └── GameSelectionService.cs
├── Session/            # 账号会话
│   ├── AccountService.cs
│   └── TokenStore.cs
└── Storage/            # 设置存储
    └── SettingsService.cs
`

## 分层约束

- **HyperSDK** 不引用 Avalonia 或任何 UI 框架
- **HyperSDK/Abstractions/** 定义所有 UI 需要的接口
- **HyperLauncher** 引用 HyperSDK，通过 DI 获取服务实例
- **HyperSDK.Tests** 独立测试业务逻辑，无需 UI

## 响应式约束

HyperSDK 只能引用不含 Avalonia 的 ReactiveUI.Primitives。使用 Signal<T>、StateSignal<T>、ISequencer 等 lean API。不得引入 System.Reactive。

## 测试

单元测试 (HyperSDK.Tests/) 覆盖：
- 三款游戏的启动参数构造
- 能力门禁（渲染模式等）
- 媒体缓存（默认目录、容量、LRU）
- 下载设置与开机注册
- 官方更新格式（AES 分卷、HDIFFSF20）
- 渠道配置与差异规划