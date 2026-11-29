# DashboardViewModel

- **源码位置**：[HyperLauncher/ViewModels/Home/DashboardViewModel.cs](../../HyperLauncher/ViewModels/Home/DashboardViewModel.cs)
- **对应视图**：[HyperLauncher/Views/Panels/DashboardPanel.axaml](../../HyperLauncher/Views/Panels/DashboardPanel.axaml)（`ReactiveUserControl<DashboardViewModel>`）

---

## 1. 职责与可用性门禁

`DashboardViewModel` 驱动《明日方舟》与《明日方舟：终末地》主页底部的角色看板（官方 1.6.0 布局），由 `GameHomeViewModel` 创建并在其激活生命周期中联动激活。

- **严格登录门禁**：`IsAvailable = userId is not null && supported && !string.IsNullOrEmpty(appCode)`。未登录、注销或会话失效时 `IsAvailable` 为 `false`，同步隐藏右侧媒体栏入口与看板面板（面板内不提供登录按钮）。
- **国际服角色绑定**：接受可选 `ISettingsService?` 与 `CharacterBindingService?`，支持 `CanBindRole`、`RequiresBinding`、`ChooseRole`（`BindRoleLabel`/`SwitchRoleLabel`/`BindRoleHint`），查询时按 `GameDashboard.ForRequest(_boundRole)` 传参；国服直接使用默认角色。

---

## 2. 状态、属性与命令

- **状态枚举（`DashboardPanelState`）**：`SignedOut`、`Loading`、`NoCharacter`、`Loaded`、`Stale`、`Failed`。
- **核心属性**：
  - 展示状态：`IsAvailable`、`IsLoading`、`IsNoCharacter`、`IsFailed`、`IsStale`、`ShowsReadouts`、`IsBusy`、`StaleText`、`Now`、`Strings`（`DashboardStrings`）。
  - 主题与游戏区分：`CurrentTheme`、`UsesArknightsTheme`、`GameIconKey`、`IsArknights`、`IsEndfield`。
  - 角色与读数：`NicknameText`、`LevelText`、`Sanity`（`SanityReadout`）、`SanityStat`（`DashboardStatViewModel`）以及各游戏指标/任务进度项。
- **命令**：
  - `Refresh`（`ReactiveCommand<RxVoid, DashboardLoadResult>`）：手动或自动触发看板刷新。
  - `CopyUid`（`ReactiveCommand<RxVoid, string?>`）：复制当前角色 UID。
  - `ChooseRole`（`ReactiveCommand<RxVoid, RxVoid>`）：国际服绑定或切换角色。

---

## 3. 响应式更新与 1Hz 刷新控制

- 使用 `ReactiveUI.Primitives`：`Signal<RxVoid> _loadTrigger`、`StateSignal<bool> _canLoad`、`MultipleDisposable _cleanup` 与 `Signal.Interval(TimeSpan.FromSeconds(1), TaskPoolSequencer.Instance)`。
- 内部 `IsPageVisible`（由 `GameHomeView` 同步）控制轮询节流；`RefreshOnActivation()` 在页面恢复激活时带 30 秒冷却刷新。
- 晚到的旧查询不会覆盖当前账号/游戏角色；查询失败时保留同一角色已有读数与数据更新时间（切入 `Stale`），首次查询失败进入 `Failed` 并允许重试。

---

## 4. 官方 1.6.0 视觉结构要点

- 面板总高 `100px`：`80px` 主体 + 右上方 `20px` 弧形凸起（仅 `ShowsReadouts` 时展示，承载 `DashboardHelp` 数据延迟说明）；加载、无角色、待绑定与失败态使用 `80px` 平底板。
- 背景装饰层采用统一 `1160 × 100` `Viewbox` 坐标系：`DashboardVector` 绘制终末地图纹与罗德岛矢量标志，明日方舟右侧复用官方 `arknights-pattern.png` 与 `IconArtDashAkSeparator` 斜线，终末地使用 `DashboardTaskBar`（`2px` 白色填充）。
