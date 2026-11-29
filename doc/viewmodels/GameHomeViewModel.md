# GameHomeViewModel

- **源码位置**：[HyperLauncher/ViewModels/Home/GameHomeViewModel.cs](../../HyperLauncher/ViewModels/Home/GameHomeViewModel.cs)
- **对应视图**：[HyperLauncher/Views/Pages/GameHomeView.axaml](../../HyperLauncher/Views/Pages/GameHomeView.axaml)

---

## 1. 构造依赖（14 项）

`GameHomeViewModel` 为 `AppHost` 单例，注入：
`IContentService`、`MediaFileCache`、`IGameSelectionService`、`IGameRegistry`、`ISettingsService`、`ILocalizationService`、`IAccountService`、`IToastService`、`ITelemetry`、`PrimaryActionViewModel`、`ContentLinkService`、`INavigationService`、`BannerCarouselViewModel`、`CharacterBindingService`。

内部同时持有并驱动 `Dashboard`（`DashboardViewModel`）与 `Survey`（`SurveyViewModel`），并在自身 `WhenActivated` 周期内转发激活 `Action.Activator` 与 `Dashboard.Activator`。

---

## 2. 核心属性、命令与事件

- **壁纸与缓存**：
  - 静态图与动态视频：`BackgroundImage`、`BackgroundVideoSource`、`BackgroundVideoMemory`（`VideoMemorySource?`）、`HasVideo`、`IsDynamicWallpaper`、`CanToggleWallpaper`。
  - 静态背景按 `ArtworkCache.OriginalWidth = 0` 原分辨率解码，使用 `RemoteBackgroundBudget = 200ms` 等待远端图，超时先回退包内图再按 `_artworkGeneration` 校验替换。
  - 切换游戏时经 `StageVideoSource` / `BeginVideoHandoff` 留出 `300ms` 淡出窗口；监听 `MediaFileCache.Clearing` 经 `ResetCachedVideoSource` 切到 `BackgroundVideoMemory`；解码异常时由 `TryRecoverFromCachedVideoFailure` 丢弃坏缓存并恢复。
- **双层热点（`HotspotContent`）**：
  - 分别暴露 `StaticHotspot`（对应 `single_ent`）与 `VideoHotspot`（对应 `video_single_ent`），以及 `IsVideoHotspotActive`（`_contentHasVideo && IsDynamicWallpaper`）与 `IsStaticHotspotActive`（`!IsVideoHotspotActive`）。
  - `HotspotContent` 包含 `Title`、`VersionText`、`Art`、`Button`、`ButtonHover`、`JumpUrl`、`NeedsToken`、`CallToAction` 及各可见性布尔属性；视频层为空时不回退到静态层。
- **右侧媒体栏、问卷与看板**：
  - `MediaLinks`（`ObservableCollection<MediaLink>`，已从 `MainViewModel` 迁入）、`Survey`、`SurveyLabel`、`ShowDashboardSeparator`、`IsMediaRailVisible`（`HasMediaLinks || Dashboard.IsAvailable || Survey.IsVisible`）。
  - 看板展开态按 `appcode` 保存在会话集合 `_openDashboards` 中（切换游戏自动恢复对应状态），对外提供 `CloseDashboard()`、`TrySetDashboardOpen(appCode, open)`、`DashboardSlideDuration` 与随看板联动的 `FooterMargin`（`Bottom = IsDashboardPanelVisible ? 52 : 0`）。
  - `DisplayWidth` 默认 `1168`（`CompactWidth = 1024`）。
- **本地化字符串（`HomeStrings`）**：`(DynamicWallpaper, StaticWallpaper, NoContent, OpenHotspot, OpenDashboard, CloseDashboard)`。
- **命令与方法**：`OpenLink`（`ReactiveCommand<MediaLink?, RxVoid>`）、`ToggleWallpaper`、`ToggleDashboard`、`TryOpenHotspotAsync`、`RefreshContentAsync(bool refreshSurvey)`；通过 `PresentationChanging` / `PresentationPrepared` 事件通知视图准备游戏切换入场动画。

---

## 3. 响应式管道（`ReactiveUI.Primitives`）

- 订阅 `selection.Current`、`localization.LanguageChanged` 与 `_settings.LauncherChanged` 中的 `Publisher` 流，经 `.DistinctUntilChangedBy(...)` 去重后，先同步设置隐藏入场起点，再调用 `_content.LoadAsync(appCode, language, token)` 并以 `.SwitchTo()` 取消过期请求。
- 同时监听 `_content.Updates`，核对 `AppCode`、`Language`、`Publisher` 与 `CurrentUpdate` 一致后才刷新页面，防止后台更新中的旧语言/旧游戏结果覆盖当前视图，并同步更新 `Survey.SetContext(...)`。
