# View 与主题控件层

## 1. 窗口壳层与外框结构（`MainWindow`）

[HyperLauncher/Views/MainWindow.axaml](../../HyperLauncher/Views/MainWindow.axaml) 实现固定 `1312 × 754`（`CanResize=False`）的无边框透明窗口：

- **外层透明边距与半透明外框**：外层 `Border` 使用 `Margin="{StaticResource HlWindowFrameMargin}"`（`16,16,16,18`）、`Padding="11,12"`、`CornerRadius="{StaticResource HlCornerRadiusWindow}"`（`24`），底色 `HlWindowFrameBrush`（`rgba(189,189,189,88)`），边线 `1px HlWindowFrameBorderBrush`。
- **双面板投影与裁剪**：内容网格为 `88,8,*`（中间 `8px` 透出外框）。两块独立的 `Border.window-pane-shadow` 在外框上分别绘制左栏与右侧主区域的投影；左栏与右侧页面各自按 `18px`（`HlCornerRadiusPane`）圆角裁剪。
- **右侧页面层次**：
  - `GameHomeView` 始终保留在底层（通过 `IsPageActive` 与 `IsPageImmersed` 控制显隐与沉浸态），切换全部游戏页时不销毁壁纸。
  - `AllGamesView` 叠加在上方，透明根容器 + 目录背景层按 `400ms` 淡入淡出。
  - 不可用/404 回退视图（`ShellConverters.IsNotAvailable`）。
  - 顶栏按钮：账号入口与下拉 `Popup`（个人中心 / 游戏角色 / 退出登录）、充值中心、微代码提醒铃铛与 `365px` 硬件提醒 `Popup`（仅 `HasMicrocodeNotice` 时显示）、启动器设置、沉浸模式切换（仅主页显示）、最小化、关闭。
  - `DialogHost` 位于右侧面板容器内，打开时将 `PART_Root`（含 `ToastHost`）托管至 Avalonia `OverlayLayer`，覆盖整块外框。
- **窗口显隐过渡**：[WindowVisibilityTransition.cs](../../HyperLauncher/Views/WindowVisibilityTransition.cs) 负责最小化、托盘隐藏与恢复时的 `260ms` `OpacityMask` 渐隐/渐显。
- **拖拽与空白区手势分离**：`MainWindow.OnPointerPressed` 区分普通顶栏拖动（直接 `BeginMoveDrag`）与主页空白区点击（`GameHomeView.IsPageGestureSource`，超过缩放后 `4px` 位移才开始拖动），避免吞掉双击沉浸态手势。

---

## 2. 游戏主页结构（`GameHomeView`）

[HyperLauncher/Views/Pages/GameHomeView.axaml](../../HyperLauncher/Views/Pages/GameHomeView.axaml) 分层如下：

1. **背景层**：
   - `BackgroundArt`（静态壁纸，`Overscan="1.027"` 居中裁剪；游戏切换时双层 `400ms ease-in-out` 交叉淡化）。
   - `FfmpegVideoSurface`（动态视频壁纸，绑定 `Source` 与 `MemorySource`；同游戏切换静态/动态时 `800ms` 淡入淡出且 `CloseDelay` 同步为 `800ms`；切换游戏时旧视频 `300ms` 淡出）。
   - 主页壁纸默认**无全局渐变遮罩**。
2. **壁纸切换胶囊（仅 `HasVideo` 时启用）**：
   - 顶部 `180 × 80` 热区 `WallpaperHotZone`（或键盘焦点）触发 `90px` 顶部渐暗层与 `118 × 42` `WallpaperSwitch` 胶囊同步 `300ms` 淡入与 `20px` 位移。
   - 胶囊内部使用 `BackdropBlur BlurRadius="4"` 与平移 `56px` 的选中滑块 `WallpaperIndicator`。
3. **交互前景层**（包裹在 `IsPageActive` 容器内，随沉浸态同步隐藏/恢复）：
   - **底部左侧（`HomeFeed`）**：`BannerCarousel`（8 张预载、5 秒自动轮播、`360ms` 水平滑动、悬停显示箭头与指示条）与 `NoticePanel`（共用外层裁剪与边框，`300ms` 页签指示线，底部渐暗遮罩 `HlBottomScrimGradient` 滚到底自动隐藏）。
   - **底部右侧**：`PreDownloadButton`（按游戏主题通过普通样式类着色）、`PrimaryActionButton`（`ActionPillButton` + `ActionMenuButton`），各自搭配 `HoverPopup` 展示 `320px` `DownloadProgressCard`。
   - **底部贴边（`DashboardPanel`）**：官方 1.6.0 样式角色看板（`80px` 主体 + `20px` 右上弧形凸起，`1160 × 100` 矢量装饰层）。
   - **热点入口（`HotspotPanel`）**：`StaticHotspot`（`single_ent`）与 `VideoHotspot`（`video_single_ent`）双层叠放，按 `800ms`（`cubic-bezier(0.4,0,0.2,1)`）交叉淡化。
   - **右侧媒体栏（`MediaRail`）**：宽 `56px`，`BackdropBlur BlurRadius="6"` + 30% 黑底 + `1px` 半透明白边 + 独立阴影层；共用 `30px` 圆形 `MediaRailHighlight`、问卷红点波纹与 `HoverPopup`/`SidebarFlyout`。

---

## 3. 自定义控件与视图分布

| 目录 | 控件 / 视图 | 职责 |
| :--- | :--- | :--- |
| `Controls/Rendering/` | `FfmpegVideoSurface`、`HighResolutionWaiter`、`BackgroundArt`（含 `ArtworkCache`）、`BackdropBlur` | FFmpeg 硬/软解视频渲染、高精度帧节拍、高分辨率静态壁纸缓存与 Skia 实时背景模糊 |
| `Controls/Games/` | `GameRail`、`GameCard`、`GameStateBadge`、`PrimaryActionButton`、`ActionMenuButton`、`DownloadProgressCard`、`ProgressVisuals` | 左侧游戏栏与拖拽排序、全部游戏卡片、主按钮与进度环、斜纹进度条、设置菜单与下载浮卡 |
| `Controls/Home/` | `BannerCarousel`、`NoticePanel`、`MediaRail`、`MediaRailHighlight`、`HotspotPanel`、`SidebarFlyout`、`DashboardVisuals` | 轮播图、公告板、右侧媒体栏与弹层、双层热点、看板矢量绘制与任务条 |
| `Controls/Overlays/` | `HoverPopup`、`HoverTip`、`TooltipBubble`、`ToastHost`、`ToastCard` | 跨层悬停弹层、统一样式文本提示与底部 Toast |
| `Views/Pages/` | `GameHomeView`、`AllGamesView` | 游戏主页与全部游戏目录页 |
| `Views/Panels/` | `DashboardPanel`、`ThemeIcons` | 角色看板面板与主题图标辅助 |
| `Views/Dialogs/` | `DialogHost`、`DialogFrame`、`Accounts/`（含 `AccountVerificationWindow`）、`Confirmations/`、`Notifications/`、`Settings/` | 对话框容器、通用外框、WebView2 极验验证窗口及各类业务弹窗 |

---

## 4. 主题与资源体系（`HyperLauncher/Themes/`）

`App.axaml` 合并全部主题资源字典，包括：
- **基础设计令牌**：`Palette.axaml`（三款游戏主题色及深色壳层画刷）、`Typography.axaml`、`Animations.axaml`（统一时长与缓动曲线常量）、`Geometry.axaml`。
- **图形与图标资源**：`Icons.axaml`、`MediaIcons.axaml`、`DashboardArt.axaml`、`Assets.axaml`。
- **控件主题（`Themes/Controls/`）**：`CompactCheckBox.axaml`、`Dialog.axaml`（`HlSettingsTabs`、`HlSettingsPage`、`HlSettingsCard`、`HlSettingsSwitch`、`HlSettingsRadio`、`HlSettingsRowAction` 等）、`PrimaryActionButton.axaml`、`Toast.axaml`。
- `App.Initialize()` 注册 `HoverTip.UseForTextTips()`，让全局文本提示统一使用 `TooltipBubble` 外观。
