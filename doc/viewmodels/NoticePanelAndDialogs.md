# NoticePanel、BannerCarousel 与对话框 ViewModel

## 1. `NoticePanelViewModel`（公告板）

- **源码位置**：[HyperLauncher/ViewModels/Home/NoticePanelViewModel.cs](../../HyperLauncher/ViewModels/Home/NoticePanelViewModel.cs)
- **构造依赖**：`IContentService`、`ILocalizationService`、`ContentLinkService`。
- **核心成员**：
  - `Tabs`（`ObservableCollection<NoticeTab>`，`IsSelected` 位于 `NoticeTab`）、`HasNotices`、`IsEmpty`、`ShowTabStrip`、`LocatedTarget`（`NoticeLocationTarget?`）。
  - 方法：`Load(...)` 与 `TryLocate(...)`（供 MCP `open_announcement` 的 `locate` 动作切换页签、滚动并高亮对应行）。
  - 订阅 `_content.Updates`，后台更新中若当前上下文与页签内容未变则保留原有交互状态不重建列表。

---

## 2. `BannerCarouselViewModel`（活动轮播图）

- **源码位置**：[HyperLauncher/ViewModels/Home/BannerCarouselViewModel.cs](../../HyperLauncher/ViewModels/Home/BannerCarouselViewModel.cs)
- **构造依赖**：`IContentService`、`MediaFileCache`、`ISettingsService`、`ILocalizationService`、`ContentLinkService`。
- **核心成员**：
  - `Slides`（`ObservableCollection<BannerSlide>`）、`Current`（`BannerSlide?`）、`CurrentFrame`（`BannerFrame?`，携带解码后位图）、`SelectedIndex`（`int`）、`HasSlides`、`IsEmpty`、`CanCycle`、`IsTransitionReversed`、`IsPaused`、`AllowMotion`。
  - 命令：`Next`、`Previous`、`Select`、`Open`。
  - 并行预载接口前 `LauncherImageSet.MaxVisibleBanners`（8）张图（按 520px 宽度解码），自动剔除加载失败项；同游戏目标图未就绪时保留当前帧，切换游戏或语言时清除旧帧。

---

## 3. 对话框分发架构（`DialogRequest` + `DialogViewModelFactory`）

已废弃早期 `AppDialog` 枚举，现采用 C# 15 **`closed record DialogRequest`**（[HyperLauncher/Services/Dialogs/DialogService.cs](../../HyperLauncher/Services/Dialogs/DialogService.cs)）配合 DI 注册的 [DialogViewModelFactory.cs](../../HyperLauncher/Composition/DialogViewModelFactory.cs)：

- `DialogViewModelBase` 统一提供 `S`（`LocalizedStrings`）、`CloseCommand`、`LanguageChanged` 自动刷新与 `CommandFailures` 日志订阅；子类重写 `OnActivated(MultipleDisposable disposables)`。
- 确认框不走 `DialogViewModelFactory`，由 `DialogHost.ShowConfirm` 按 `ConfirmRequest` 直接构建 `ConfirmViewModel`，支持结构化 `Detail` 视图模型：`InstallConfirmDetail`、`UpdateConfirmDetail`、`ChoiceConfirmDetail`、`CharacterChoiceDetail`、`McpToolsDetail`、`ProtocolConfirmDetail`、`PurchaseLinkDetail`、`UninstallSurveyDetail`。

---

## 4. 对话框 ViewModel 清单（`HyperLauncher/ViewModels/Dialogs/`）

| 分组 | ViewModel | 入口 / 职责与关键依赖 |
| :--- | :--- | :--- |
| `Accounts/` | `LoginViewModel` | `DialogRequest.Login(region?)`；国服密码/短信/扫码与 WebView2 极验验证；按 `RegionalAccountService.ForRegion(region)` 解析账号服务（6 项依赖） |
| `Accounts/` | `PersonalCenterViewModel` | `DialogRequest.PersonalCenter`；按当前游戏展示默认或已绑定角色，使用 C# 15 `closed` 状态区分加载/空列表/失败重试（9 项依赖，含 `CharacterBindingService`） |
| `Accounts/` | `AccountRestrictionViewModel` | `DialogRequest.AccountRestricted(restriction)`；展示封禁、待删除或注销冷静期提示及撤销链接（4 项依赖） |
| `Settings/` | `LauncherSettingsViewModel` | `DialogRequest.LauncherSettings`；常规/下载/界面/MCP/审计模式设置，内嵌 `AboutViewModel`（11 项依赖，含 `GuiMcpServer`） |
| `Settings/` | `AboutViewModel` | 作为 `LauncherSettingsViewModel.About` 子页展示版本、官方协议链接、诊断信息复制、日志目录与第三方开源许可清单 |
| `Settings/` | `GameSettingsViewModel` | `DialogRequest.GameSettings(appCode?, page)`；安装目录重关联、卸载、终末地渲染模式/异常排查/日志/审计模式 `Games.exe` 启动、渠道切换规划（14 项依赖） |
| `Settings/` | `InjectionSettingsViewModel` | 当 `AuditMode && DevMode` 同时开启时由 `GameSettingsViewModel` 创建为「DLL 注入」页签子 VM，维护注入开关、方式与绝对路径 DLL 列表（5 项依赖） |
| `Confirmations/` | `ConfirmViewModel` | 通用确认弹窗与结构化详情承载（安装位置、更新空间估算、卸载问卷、MCP 工具一览、协议确认等） |
| `Notifications/` | `MessageCenterViewModel` | `DialogRequest.MessageCenter`（4 项依赖，含 `ContentLinkService`） |
| `Notifications/` | `MicrocodeNoticeViewModel` | `DialogRequest.MicrocodeNotice`（硬件信息与 Intel 微代码提醒弹窗） |
| `Notifications/` | `SingleEntViewModel` | `DialogRequest.Activity(entry)`（热点活动详情页） |

> 注：早期 `IntegrityCheckViewModel` 已移除，完整性检查与修复交互由 `GameIntegrityFlow` 与 `IIntegrityService` 统一承接。
