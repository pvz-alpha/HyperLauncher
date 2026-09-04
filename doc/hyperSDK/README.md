# HyperSDK 概述

> 核对日期：2026-09-02。HyperSDK 是可独立测试的业务层，任何 UI 主题、窗口和 Avalonia 类型都必须留在 HyperLauncher。

## 定位

HyperSDK 是项目的业务层，**不引用 Avalonia**。UI 层通过 HyperSDK/Abstractions/ 中的接口访问业务服务。

## 项目结构

```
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
```
## 分层约束

- **HyperSDK** 不引用 Avalonia 或任何 UI 框架
- **HyperSDK/Abstractions/** 定义所有 UI 需要的接口
- **HyperLauncher** 引用 HyperSDK，通过 DI 获取服务实例
- **HyperSDK.Tests** 独立测试业务逻辑，无需 UI

## 数据和副作用边界

API/Content 负责生产接口、签名 URL 和内容/媒体缓存；Games 负责安装探测、加密 `config.ini` 识别渠道和启动进程；
Download 负责 HTTP 传输、断点、并发和限速；Install 负责清单、AES 分卷、HDiff、完整文件回退、校验和事务；
Orchestration 只组合这些服务的状态并提供主按钮/预下载状态；Session/Storage 负责 DPAPI 会话和 settings JSON。
这样可以在没有官方安装目录的情况下运行大部分单元测试，也避免 UI 事件直接操作游戏文件。

## 版本和渠道身份

更新请求必须绑定游戏 UUID、AppCode、channel/sub_channel、源版本和目标版本。预下载只缓存无密码的 AES 分卷；正式更新
在获得 `cd_key` 且缓存完整匹配时才解密它们，否则下载 `patch.url` 的普通 ZIP。渠道切换使用当前和目标清单比较，不把
`settings.json` 的兼容字段当成硬盘当前渠道。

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
