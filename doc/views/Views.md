# 视图与自定义控件清单

本清单汇总 `HyperLauncher/Views/` 与 `HyperLauncher/Controls/` 中当前全部视图与控件的实际位置和职责。

---

## 1. 壳层与页面视图（`HyperLauncher/Views/`）

| 视图 | 位置 | 职责与结构要点 |
| :--- | :--- | :--- |
| `MainWindow` | `Views/MainWindow.axaml(.cs)` | 固定 `1312×754` 透明无框窗口；外框边距 `16,16,16,18`（`HlWindowFrameMargin`）、圆角 `24px`、内边距 `11,12`；`88,8,*` 主网格配双独立投影层；顶栏含账号下拉 `Popup`、充值、BIOS 微代码提醒 `Popup`、设置、沉浸开关、最小化与关闭；右侧承载 `GameHomeView`、`AllGamesView`、404 不可用占位与 `DialogHost`（内含 `ToastHost`） |
| `WindowVisibilityTransition` | `Views/WindowVisibilityTransition.cs` | 最小化、托盘隐藏与恢复时的 `260ms` `OpacityMask` 渐隐/渐显 |
| `GameHomeView` | `Views/Pages/GameHomeView.axaml(.cs)` | 始终驻留底层以保留壁纸；底层为 `BackgroundArt` + `FfmpegVideoSurface`（默认无全局遮罩）；顶部 `180×80` `WallpaperHotZone` 呼出 `90px` 顶部渐暗与 `BackdropBlur 4px` 的 `WallpaperSwitch` 胶囊；`IsPageActive` 前景层包含 `HomeFeed`（轮播+公告）、`PreDownloadButton`（按普通样式类 `Classes.endfield`/`arknights`/`popucom` 着色）+ `PrimaryActionButton` + 各自 `HoverPopup` 下载卡、`DashboardPanel`（绑定 `IsOpen`）、`HotspotPanel` 与 `MediaRail` |
| `AllGamesView` | `Views/Pages/AllGamesView.axaml(.cs)` | 透明根容器 `Panel#Root`（不遮断主页底层壁纸）；`Panel#CatalogueBackdrop` 含 `BackgroundArt#CatalogueArt`（`400ms` 淡入与 `1→1.027` 缩放）；`ListBox#RowList` 展示 `GameCard` 横向网格与拖拽 `DropIndicator`，悬停 `200ms` 触发背景预览与主页预取 |
| `DashboardPanel` | `Views/Panels/DashboardPanel.axaml(.cs)` | `ReactiveUserControl<DashboardViewModel>`，官方 1.6.0 样式 `100px` 高度（`80px` 主体 + `20px` 弧形凸起），组合 `DashboardVector`、`DashboardTaskBar` 与 `arknights-pattern.png` |
| `ThemeIcons` | `Views/Panels/ThemeIcons.cs` | 按游戏主题提供对应图标与视觉映射 |

---

## 2. 对话框框架与弹窗视图（`HyperLauncher/Views/Dialogs/`）

| 分组 | 视图 | 说明 |
| :--- | :--- | :--- |
| 容器 | `DialogHost.axaml(.cs)`、`DialogFrame.axaml(.cs)` | 经 `DialogViewModelFactory` 按 `DialogRequest` 构建弹窗并托管到 `OverlayLayer`，支持嵌套 `ConfirmLayer` 与 `ToastHost`，同时实现 `IDialogPlatform`（文件/目录选择自动释放 `IStorageItem` COM 句柄、WebView2 验证、剪贴板、外链） |
| `Accounts/` | `LoginView`、`PersonalCenterView`、`AccountRestrictionView`、`AccountVerificationWindow.cs` | 登录（密码/短信/扫码）、个人中心角色、账号受限提示及 WebView2 极验验证窗口 |
| `Confirmations/` | `ConfirmView` | 统一确认框，按 `ConfirmViewModel.Detail` 模板化渲染安装位置、更新确认、卸载问卷、MCP 工具一览、协议确认等详情 |
| `Notifications/` | `MessageCenterView`、`MicrocodeNoticeView`、`SingleEntView` | 消息中心、BIOS 微代码提醒与活动详情弹窗 |
| `Settings/` | `LauncherSettingsView`、`AboutView`、`GameSettingsView`、`InjectionSettingsView` | 启动器设置（含关于页与 MCP 设置）、游戏设置（管理/高级/日志/终末地审计模式 `Games.exe` 启动/开发模式 DLL 注入页） |

---

## 3. 自定义控件（`HyperLauncher/Controls/`）

| 分组 | 控件 | 职责 |
| :--- | :--- | :--- |
| `Rendering/` | `FfmpegVideoSurface`、`HighResolutionWaiter`、`BackgroundArt`（含 `ArtworkCache`）、`BackdropBlur` | FFmpeg D3D11VA/软解视频控件、高精度等待器、高分静态壁纸缓存绘制、Skia 镜像边界背景模糊 |
| `Games/` | `GameRail`（含共享 `ReorderGesture`）、`GameCard`、`GameStateBadge`、`PrimaryActionButton`、`ActionPillButton`、`ActionMenuButton`（含 `FadingMenuFlyout`）、`DownloadProgressCard`、`ProgressVisuals`（`ActionProgressRing`、`HatchedProgressBar`） | 左栏游戏切换与纵向排序、全部游戏卡片与徽章、主按钮与外圈进度环、三横线↔X 菜单按钮、320px 下载进度浮卡与斜纹进度条 |
| `Home/` | `BannerCarousel`、`NoticePanel`、`MediaRail`、`MediaRailHighlight`、`HotspotPanel`、`SidebarFlyout`、`DashboardVisuals`（`DashboardVector`、`DashboardTaskBar`） | 轮播图、公告板、右侧 `56px` 玻璃媒体栏与共用 `30px` 悬停高亮、双层热点、工具/二维码跨窗口弹层与看板矢量绘制 |
| `Overlays/` | `HoverPopup`、`HoverTip`、`TooltipBubble`、`ToastHost`、`ToastCard` | 跨层悬停弹层（支持模态层抑制）、全局自定义文本提示气泡与底部 Toast 堆栈 |
