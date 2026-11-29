# MainViewModel

- **源码位置**：[HyperLauncher/ViewModels/Shell/MainViewModel.cs](../../HyperLauncher/ViewModels/Shell/MainViewModel.cs)
- **对应视图**：[HyperLauncher/Views/MainWindow.axaml](../../HyperLauncher/Views/MainWindow.axaml)

---

## 1. 构造依赖（9 项）

`IAccountService`、`IGameSelectionService`、`IContentService`、`ISettingsService`、`ILocalizationService`、`IDialogService`、`INavigationService`、`IMicrocodeService`、`BootstrapContext`。

> 右侧媒体栏（`MediaLinks` 与 `OpenLink`）已迁至 `GameHomeViewModel`，不再由 `MainViewModel` 负责。

---

## 2. 导航、沉浸态与页面状态

- `CurrentPage`（`AppPage`）：支持 `GameHome`、`AllGames` 与 `NotAvailable`（404 占位页，配合 `NoGameContent`）。
- **会话级沉浸态**：
  - `IsImmersion` 与 `ToggleImmersion`（调用 `SetImmersion(!IsImmersion)`）**仅切换当前页面本次访问的临时沉浸状态，不改写 `ISettingsService`**。
  - 切换游戏或切换页面时自动恢复为 `_settings.Launcher.ImmersionMode` 的持久化偏好。
- `UseMotion`：随 `LauncherSettings.ReduceMotion` 实时更新。

---

## 3. 顶栏账号菜单、充值入口与 BIOS 微代码提醒

- **账号区**：
  - `ShowAccountEntry`（仅 `bootstrap.Channel == LauncherChannel.Official` 显示）、`AccountCaption`（登录后异步解析国服默认角色或国际服绑定角色的 UID 显示）、`AccountTooltip`、`IsAccountMenuOpen`、`HasAccountActions`。
  - `ShowAccount`：未登录时打开登录弹窗；已登录时切换账号下拉 `Popup`（并关闭微代码弹层），下拉项分别执行 `OpenAccountCentre`、`ShowGameRoles`（打开 `DialogRequest.PersonalCenter`）与 `SignOut`。
- **充值入口**：`HasTopUp` 与 `OpenTopUp` 校验 `UrlConfig.PaymentUrl` 属于官方站点（`user.hypergryph.com` / `user.gryphline.com`）后经浏览器短时登录码打开。
- **终末地 Intel BIOS 微代码提醒**：
  - 在终末地主页通过 `IMicrocodeService.CheckAsync` 检测受影响 Intel 第 13/14 代设备；存在提醒时置位 `HasMicrocodeNotice` 并填充 `HardwareNoticeRows`（`HardwareNoticeRow(Label, Value)`）。
  - 首次未确认（`!MicrocodeNoticeAcknowledged`）自动展开 `IsMicrocodeNoticeOpen`，之后点击顶栏 `ShowMessageCenter` 铃铛可再次展开/收起，`OpenHardwareAdvisory` 打开官方公告页。

---

## 4. 本地化文案与响应式管道

- `ChromeStrings` 包含 19 项顶栏与硬件提醒文案（登录/个人中心/角色/登出/充值/消息/设置/沉浸开关/最小化/最大化/还原/关闭/微代码警告与建议文案）。
- `WhenActivated` 使用 `ReactiveUI.Primitives`（`Signal.Merge`、`Signal.FromAsync`、`.SwitchTo()`、`.DistinctUntilChangedBy(...)`）驱动角色 UID 标题加载、终末地微代码检测及无效游戏 404 路由。
