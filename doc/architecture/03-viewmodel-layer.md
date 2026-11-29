# ViewModel 与响应式层

## 1. Lean 响应式体系（`ReactiveUI.Primitives`）

全仓库使用 `ReactiveUI.Avalonia 12.1.7` 与 `ReactiveUI.Primitives 10.0.0`，**完全不依赖 `System.Reactive`**。`HyperLauncher/GlobalUsings.cs` 统一引入以下核心命名空间：

- `ReactiveUI`、`ReactiveUI.Avalonia`
- `ReactiveUI.Primitives`、`ReactiveUI.Primitives.Concurrency`、`ReactiveUI.Primitives.Disposables`、`ReactiveUI.Primitives.Extensions`、`ReactiveUI.Primitives.Signals`

常用原语对照：

| 场景 | 本项目用法 |
| :--- | :--- |
| 无返回值占位 | `RxVoid`（如 `ReactiveCommand<RxVoid, RxVoid>`） |
| 一次性/多订阅释放 | `MultipleDisposable`、`ActionDisposable`、`.DisposeWith(disposables)` |
| 事件流 / 状态流 | `Signal<T>`、`StateSignal<T>`、`ReplaySignal<T>` |
| 异步切换取消旧请求 | `Signal.FromAsync(ct => ...)` + **`.SwitchTo()`**（注意 lean 版是 `SwitchTo`，不是 `Switch`） |
| 组合与去重 | `Signal.Merge`、`Signal.CombineLatest`、`DistinctUntilChanged`、`DistinctUntilChangedBy`、`Throttle` |
| 线程调度 | `.ObserveOn(AvaloniaScheduler.Instance)`、`TaskPoolSequencer.Instance` |

---

## 2. ViewModel 基类与激活生命周期

- **`ViewModelBase`**（[HyperLauncher/ViewModels/ViewModelBase.cs](../../HyperLauncher/ViewModels/ViewModelBase.cs)）：继承 `ReactiveObject` 并实现 `IActivatableViewModel`，持有 `ViewModelActivator Activator { get; }`。
- **`DialogViewModelBase`**（[HyperLauncher/ViewModels/Dialogs/DialogViewModelBase.cs](../../HyperLauncher/ViewModels/Dialogs/DialogViewModelBase.cs)）：在 `WhenActivated` 中自动订阅 `ILocalizationService.LanguageChanged`（触发 `OnLanguageChanged()` 刷新 `LocalizedStrings S` 与属性通知）及合并 `CommandFailures` 记录诊断日志，子类只需重写 `OnActivated(MultipleDisposable disposables)`。

视图激活约定：
- 页面/控件使用 `ReactiveUserControl<TViewModel>` 或 `ReactiveWindow<TViewModel>`，在构造函数调用 `this.WhenActivated(disposables => ...)`。
- 拥有子 ViewModel 时（如 `GameHomeViewModel` 持有 `Action`、`Dashboard`；`GameSettingsViewModel` 持有 `Injection`），由父级在自身激活周期中显式转发 `child.Activator.Activate().DisposeWith(disposables)`。

属性写法优先使用 C# 15 `field` 关键字与 `this.RaiseAndSetIfChanged(ref field, value)`：

```csharp
public bool DeepProfiler
{
    get;
    set
    {
        if (!SupportsTroubleshooting || field == value) return;
        this.RaiseAndSetIfChanged(ref field, value);
        if (!_applying) PersistGame(g => g with { DeepProfiler = value });
    }
}
```

---

## 3. ViewModel 目录划分

```text
HyperLauncher/ViewModels/
├── ViewModelBase.cs
├── Shell/
│   ├── MainViewModel.cs              # 壳层导航、顶栏账号菜单、微代码提醒、沉浸态
│   └── ShellConverters.cs            # 页面可见性等轻量静态转换器
├── Home/
│   ├── GameHomeViewModel.cs          # 游戏主页内容、双层壁纸/热点、右侧媒体栏与看板协调
│   ├── PrimaryActionViewModel.cs     # 主按钮、预下载圆钮、悬停进度卡与设置菜单
│   ├── DashboardViewModel.cs         # 角色看板状态机、1Hz 倒计时、角色绑定与主题投影
│   ├── BannerCarouselViewModel.cs    # 轮播图预加载、水平切换与 5 秒自动轮播
│   ├── NoticePanelViewModel.cs       # 公告/新闻/活动页签与 MCP 条目定位
│   ├── SurveyViewModel.cs            # 右侧栏问卷入口与红点状态
│   └── MediaLink.cs                  # 媒体栏条目与工具弹层模型
├── Games/
│   ├── GameRailViewModel.cs          # GameListViewModel 基类 + 左侧游戏栏 + GameTileViewModel
│   └── AllGamesViewModel.cs          # 全部游戏网格、背景预览、悬停预取与横向排序
└── Dialogs/
    ├── DialogViewModelBase.cs        # 对话框统一基类、LocalizedStrings、Humanise
    ├── IDialogPlatform.cs            # 文件/目录选择、剪贴板、外链、WebView2 验证平台抽象
    ├── Accounts/                     # LoginViewModel、PersonalCenterViewModel、AccountRestrictionViewModel
    ├── Confirmations/                # ConfirmViewModel 及 Install/Update/Choice/Character/McpTools/Protocol/Purchase/UninstallSurvey 详情模型
    ├── Notifications/                # MessageCenterViewModel、MicrocodeNoticeViewModel、SingleEntViewModel
    └── Settings/                     # LauncherSettingsViewModel、AboutViewModel、GameSettingsViewModel、InjectionSettingsViewModel
```

---

## 4. 核心数据流示例

### 异步内容切换（`GameHomeViewModel`）
`GameHomeViewModel` 联合监听选中游戏、界面语言和当前发行方，先同步准备入场隐藏状态，再并发加载远端主页内容并通过 `.SwitchTo()` 取消旧请求：

```csharp
selection.Current
    .CombineLatest(
        localization.LanguageChanged.StartWith(localization.Language),
        publishers,
        static (game, language, publisher) => (Game: game, Language: language, Publisher: publisher))
    .DistinctUntilChangedBy(static x => (x.Game?.AppCode, x.Language, x.Publisher))
    .ObserveOn(AvaloniaScheduler.Instance)
    .Select(request =>
    {
        if (request.Game is not { } game)
            return Signal.Emit<(Game?, MainContent?)>((null, null));

        PrepareGameSelection(game);
        return Signal.FromAsync(token =>
            _content.LoadAsync(game.AppCode, request.Language, token)
                .ContinueWith<(Game?, MainContent?)>(t => (game, t.Result), token,
                    TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default));
    })
    .SwitchTo()
    .ObserveOn(AvaloniaScheduler.Instance)
    .Subscribe(ApplyPresentation)
    .DisposeWith(disposables);
```

### 主按钮与下载卡片投影（`PrimaryActionViewModel`）
`PrimaryActionViewModel` 订阅 `GameActionService`、`IPreDownloadService`、`IChannelSwitchService`、`IGameSelectionService` 与语言变更流，向视图投影：
- 主按钮状态：`State`（`MainButtonState`）、`Label`、`HoverLabel`、`Tooltip`、`SubLine`、`Ratio`、`Accent`、`IsMenuVisible`、`Menu`、`MenuLabel`。
- 独立悬停进度卡与预下载圆钮：`MainDownloadCard`（`DownloadCardModel`）、`PreDownloadButton`（`PreDownloadButtonPresentation`），通过 `ProgressCardChanged` 驱动 `HoverPopup` 显隐与刷新；不再使用旧版 `Readout` 或 `IsIndeterminate` 文本属性。
- 具体交互确认（安装位置选择、更新确认、完整性校验、购买提示、显卡驱动建议）委托给 `GamePrimaryActionFlow` 与 `GameIntegrityFlow`。
