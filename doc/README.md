# HyperLauncher 技术文档

本文档描述 HyperLauncher 项目的技术栈、架构设计和关键实现细节。
文档基于 2026-08-20 的代码现状编写，与 AGENTS.md 和代码保持一致。

## 文档结构

### 架构

| 文档 | 内容 |
|------|------|
| [架构概览](architecture/01-overview.md) | 项目分层、技术栈、关键设计决策 |
| [DI 容器](architecture/02-di-container.md) | AppHost、AddServices/AddViewModels、泛型注册与 AOT |
| [ViewModel 层](architecture/03-viewmodel-layer.md) | ReactiveUI 模式、属性通知、派生属性、生命周期 |
| [View 层](architecture/04-view-layer.md) | Avalonia 视图、XAML 绑定、动画、过渡效果 |
| [服务层](architecture/05-services.md) | Settings、Localization、TrayLifecycle 等服务实现 |

### ViewModel 详解

| 文档 | 内容 |
|------|------|
| [MainViewModel](viewmodels/MainViewModel.md) | 根 ViewModel，导航、用户、沉浸模式、媒体链接 |
| [GameHomeViewModel](viewmodels/GameHomeViewModel.md) | 游戏主页，壁纸、内容加载、视频源管理 |
| [GameRailViewModel](viewmodels/GameRailViewModel.md) | 游戏栏 + AllGamesViewModel，游戏瓷砖、排序 |
| [PrimaryActionViewModel](viewmodels/PrimaryActionViewModel.md) | 主按钮状态机，下载/启动/更新/校验 |
| [DashboardViewModel](viewmodels/DashboardViewModel.md) | 角色看板，角色数据、选择、筛选 |
| [公告与对话框](viewmodels/NoticePanelAndDialogs.md) | NoticePanel、BannerCarousel、Dialog ViewModels |

### View 详解

| 文档 | 内容 |
|------|------|
| [全部视图](views/Views.md) | MainWindow、GameHomeView、AllGamesView、GameRail、MediaRail、HotspotPanel、DashboardPanel、PrimaryActionButton、NoticePanel、BannerCarousel、ToastHost、DialogHost、SidebarFlyout |

### 服务详解

| 文档 | 内容 |
|------|------|
| [服务实现](services/SettingsAndServices.md) | SettingsService、LocalizationService、TrayLifecycleService、NavigationService、DialogService、ToastService、ShortcutService、RunAtLoginService、HardwareInfo、MicrocodeService、Telemetry |

### 功能

| 文档 | 内容 |
|------|------|
| [媒体管线](features/media-pipeline.md) | FFmpeg.AutoGen 视频解码、双缓冲、内存源、缓存策略 |
| [UI 动画与过渡](features/ui-animations.md) | 背景切换、轮播、入场动画、拖拽回弹 |
| [FfmpegVideoSurface](features/ffmpeg-video-surface.md) | 自定义视频控件，FFmpeg 解码、双缓冲、内存源、线程模型 |

### HyperSDK

| 文档 | 内容 |
|------|------|
| [HyperSDK 概述](hyperSDK/README.md) | 业务层架构、分层约束 |
| [API 客户端](hyperSDK/api-client.md) | 启动器 HTTP API、JSON 源生成、内容服务 |
| [媒体缓存](hyperSDK/content-cache.md) | MediaFileCache、LRU 淘汰、内存下载 |
| [游戏系统](hyperSDK/games.md) | GameRegistry、启动、渠道切换 |
| [编排层](hyperSDK/orchestration.md) | 主按钮、下载引擎、校验、更新 |
| [下载/安装/会话](hyperSDK/download-install-session.md) | DownloadEngine、InstallJournal、TokenStore、AccountService |