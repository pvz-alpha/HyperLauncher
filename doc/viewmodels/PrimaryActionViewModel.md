# PrimaryActionViewModel

- **源码位置**：[HyperLauncher/ViewModels/Home/PrimaryActionViewModel.cs](../../HyperLauncher/ViewModels/Home/PrimaryActionViewModel.cs)
- **对应控件**：`Controls/Games/PrimaryActionButton.axaml`（含 `ActionPillButton`、`ActionMenuButton`、`ActionProgressRing`）与 `Controls/Games/DownloadProgressCard.axaml`

---

## 1. 构造依赖（11 项）

`IGameActionService`、`IPreDownloadService`、`IGameSelectionService`、`ILocalizationService`、`IDialogService`、`IToastService`、`IDownloadCacheService`、`LauncherShortcutService`、`IChannelSwitchService`、`GameIntegrityFlow`、`GamePrimaryActionFlow`。

---

## 2. 核心属性、命令与事件

- **主按钮投影**：
  - `State`（`MainButtonState`）、`Label`、`HoverLabel`、`Tooltip`、`SubLine`（仅承载业务状态提示，不拼装游戏版本号）、`Ratio`（驱动外圈 `ActionProgressRing`）、`Accent`、`IsMenuVisible`、`Menu`、`MenuLabel`。
  - 早期 `Readout` 与 `IsIndeterminate` 属性已移除，下载详情统一由独立 `HoverPopup` 中的 `DownloadProgressCard` 展示。
- **进度卡与预下载按钮**：
  - `MainDownloadCard`（`DownloadCardModel`）：展示百分比、已处理量、实时速度、剩余时间及斜纹进度条（暂停/排队/异常时隐藏陈旧速率）。
  - `PreDownloadButton`（`PreDownloadButtonPresentation`）：主游戏处于进度态时自动隐藏；携带游戏主题布尔值（`IsEndfield`/`IsArknights`/`IsPopucom`，在 XAML 中映射为普通样式类）、阶段状态布尔值（`ShowArrow`/`IsDownloading`/`ShowPause`/`ShowAlert`/`ShowSolidRing`/`ShowChecking`/`ShowQueue`/`ShowRetryOnHover`/`IsComplete`）及异常持久提示 `PersistentTip`。
  - `ProgressCardChanged` 事件：通知 `GameHomeView` 同步更新悬停进度卡。
- **命令（均为 `ReactiveCommand<RxVoid, RxVoid>`）**：
  - `Primary`、`Pause`、`Resume`、`Cancel`（渠道切换取消）、`ClearDownloadCache`、`OpenGameSettings`、`CheckGameComplete`、`AddDesktopShortcut`、`PreDownload`。

---

## 3. 响应式订阅与菜单构成

- `WhenActivated` 使用 `StateSignal<MainButtonState>` 与 `StateSignal<PreDownloadState>`，订阅 `_action.Presentation`、`_action.Progress`、`_preDownload.Presentation`、`_preDownload.Progress`、`_channels.Progress`、`_selection.Current` 与 `_localization.LanguageChanged`，并将 `ChannelSwitchStage` 映射为对应主按钮状态。
- **主按钮右侧菜单**：
  - 常规模式（`BuildMenu`）：固定展示 4 项 — **游戏设置**（`OpenGameSettings`）、**创建桌面快捷方式**（`AddDesktopShortcut`）、**游戏完整性校验**（`CheckGameComplete`，仅 `StartGame` 且未预下载时启用）、**清理下载缓存**（`ClearDownloadCache`，由 `ActionPolicy.CanClearCache` 门控）。
  - 渠道切换进行中（`BuildChannelMenu`）：切换为 **暂停/继续** 与 **取消**。
