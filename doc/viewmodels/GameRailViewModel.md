# GameRailViewModel 与 AllGamesViewModel

- **源码位置**：
  - [HyperLauncher/ViewModels/Games/GameRailViewModel.cs](../../HyperLauncher/ViewModels/Games/GameRailViewModel.cs)（含共享基类 `GameListViewModel` 与 `GameTileViewModel`）
  - [HyperLauncher/ViewModels/Games/AllGamesViewModel.cs](../../HyperLauncher/ViewModels/Games/AllGamesViewModel.cs)
- **对应视图**：`Controls/Games/GameRail.axaml`、`Views/Pages/AllGamesView.axaml`

---

## 1. 共享基类 `GameListViewModel` 与 `GameRailViewModel`

- **构造依赖（9 项）**：`IGameCatalogService`、`IGameRegistry`、`IGameSelectionService`、`ISettingsService`、`ILocalizationService`、`INavigationService`、`GameActionService`（具体类型）、`IPreDownloadService`、`GamePrimaryActionFlow`。
- **核心成员**：
  - `Games`（`ObservableCollection<GameTileViewModel>`）、`Strings`（`GameCatalogStrings`）。
  - 命令：`OpenGame`（`ReactiveCommand<GameTileViewModel, RxVoid>`）、`PersistOrder`（`ReactiveCommand<RxVoid, RxVoid>`），以及排序操作 `Move(int, int)` / `IndexOf(GameTileViewModel)`。
- **`GameRailViewModel`** 补充：
  - `ToggleAllGames`（`ReactiveCommand<RxVoid, RxVoid>`）：在 `GameHome` 与 `AllGames` 之间切换（打开全部游戏页时仅高亮全部游戏入口，返回主页恢复当前游戏高亮）。
  - `UseMotion`：跟踪 `LauncherSettings.ReduceMotion` 变化控制左栏微动效。

---

## 2. `GameTileViewModel`

封装单款游戏在左栏与全部游戏卡片中的展示与交互状态：
- **标识与视觉**：`AppCode`、`DisplayName`、`Monogram`、`Theme`（`GameTheme?`）、`Accent`（`IBrush`）、`Icon`（`IImage?`）、`Cover`（`IImage?`，优先远端 `RemoteCover`，失败回退包内对应语言封面）、`HasIcon`、`HasCover`、`IsPreviewed`。
- **状态与徽章**：
  - `Badge`（`GameBadgeKind` 枚举：`NotInstalled`、`Booked`、`Queued`、`Downloading`、`Paused`、`Error`、`Update`、`Installed`）、`BadgeIcon`（`Geometry?`）、`HasBadgeLabel`、`ActionLabel`、`SizeText`、`ProgressText`。
  - 左栏状态叠加：`HasTransferState`、`ShowRailStatusIcon`、`IsRailQueued`、`ShowRailProgress`、`ShowRailDownloadArrow`、`ShowBookingMark`（依据 `BookedDownloadableMark`）、`RailTooltip`。

---

## 3. `AllGamesViewModel`

- **构造依赖（11 项）**：在 `GameListViewModel` 9 项基础上额外注入 `IContentService` 与 `MediaFileCache`，实现 `IDisposable`。
- **网格与背景预览**：
  - `Rows`（`ObservableCollection<GameGridRowViewModel>`）、`CardWidth`（范围 `208–256px`，由 `SetViewportWidth(double)` 动态计算）、`ColumnCount`、`GoBack`、`Background`（`IImage?`）、`IsBackdropVisible`、`IsMotionReduced`。
  - 通过 `StateSignal<GameTileViewModel?> _preview` 与 `Preview(GameTileViewModel)` 统一驱动目录背景与卡片主题色预览边框；进入时预览当前游戏，悬停切换预览并在移开后保留最后一张，实际选择仍由点击触发。
- **批量素材与悬停预取**：
  - 进入全部游戏页时调用 `RefreshInstalledGamesAsync`，并通过 `LoadGameImagesAsync`（先 `CacheOnly` 后 `Refresh`）批量读取 `get_game_image_rsp.bg` 与 `cover` 按 `appcode` 绑定。
  - `PreloadAsync(GameTileViewModel)` 在卡片悬停 `200ms` 后匿名预取该游戏主页 6 项内容并预热背景、首张轮播与静态热点（不切换主页，也不发起看板或问卷请求）。
