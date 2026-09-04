# MainViewModel

> 核对日期：2026-09-02。根 ViewModel 在应用生命周期中保持激活，负责窗口级设置、导航和媒体入口。

## 概述

MainViewModel 是应用的根 ViewModel，管理主窗口的全局状态：导航、用户信息、沉浸模式、窗口控制、媒体链接。

## 构造函数依赖

| 参数 | 类型 | 用途 |
|------|------|------|
|
avigation | INavigationService | 页面导航（GameHome / AllGames） |
| dialogs | IDialogService | 打开对话框 |
| settings | ISettingsService | 持久化设置（沉浸模式） |
| localization | ILocalizationService | 多语言字符串 |
| selection | IGameSelectionService | 当前选中游戏 |
| Account | IAccountService | 登录状态 |
| content | IContentService | 主页内容（侧栏媒体链接） |

## 属性

### 读/写属性（RaiseAndSetIfChanged）

| 属性 | 类型 | 说明 |
|------|------|------|
| IsImmersion | bool | 沉浸模式开关。变更时持久化到 ISettingsService |
| IsWindowMaximized | bool | 窗口是否最大化（使用 field 关键字半自动属性） |

### 派生属性（OAPH + ToProperty）

| 属性 | 类型 | 来源流 | 说明 |
|------|------|--------|------|
| CurrentPage | AppPage |
avigation.Current | 当前页面（GameHome / AllGames） |
| CurrentGame | Game? | selection.Current | 当前选中游戏，null 表示无游戏 |
| User | UserInfo? | Account.User | 当前登录用户 |
| Strings | ChromeStrings | localization.LanguageChanged | 窗口装饰字符串（登录、设置、沉浸等） |

所有派生属性通过 ObserveOn(AvaloniaScheduler.Instance) 切回 UI 线程。

### 集合属性

| 属性 | 类型 | 说明 |
|------|------|------|
| MediaLinks | ObservableCollection<MediaLink> | 右侧媒体栏的链接列表。由 ReplaceMediaLinks 在内容更新时填充 |

## 命令

| 命令 | 类型 | 说明 |
|------|------|------|
| ShowAccount | ReactiveCommand<RxVoid, RxVoid> | 未登录 → 登录对话框；已登录 → 个人中心 |
| ShowMessageCenter | ReactiveCommand<RxVoid, RxVoid> | 打开消息中心 |
| ShowSettings | ReactiveCommand<RxVoid, RxVoid> | 打开启动器设置 |
| ToggleAllGames | ReactiveCommand<RxVoid, RxVoid> | 切换主页 / 全部游戏页 |
| ToggleImmersion | ReactiveCommand<RxVoid, RxVoid> | 切换沉浸模式（异步持久化到设置） |
| OpenLink | ReactiveCommand<string?, RxVoid> | 打开外部链接（SafeLink.Open） |

## WhenActivated 订阅

```csharp
this.WhenActivated(disposables =>
{
    // 1. 监听设置变化中沉浸模式的同步
    _settings.LauncherChanged
        .Select(s => s.ImmersionMode)
        .DistinctUntilChanged()
        .ObserveOn(AvaloniaScheduler.Instance)
        .Subscribe(v => IsImmersion = v);

    // 2. 内容更新时刷新侧栏媒体链接
    _content.Content
        .DistinctUntilChanged()
        .ObserveOn(AvaloniaScheduler.Instance)
        .Subscribe(ReplaceMediaLinks);

    // 3. 命令异常日志
    Signal.Merge(所有命令的 ThrownExceptions)
        .Subscribe(ex => Trace.WriteLine(...));
});
```
## 关键方法

### ReplaceMediaLinks

当 IContentService.Content 更新时，从内容的 Sidebars 字段提取媒体链接，替换 MediaLinks 集合：

```csharp
private void ReplaceMediaLinks(MainContent? content)
{
    MediaLinks.Clear();
    if (content is null) return;
    foreach (var item in content.Sidebars)
    {
        if (string.IsNullOrWhiteSpace(item.Media)) continue;
        MediaLinks.Add(MediaLink.From(item));
    }
}
```
## 相关类型

### ChromeStrings

窗口装饰的本地化字符串记录：

```csharp
public sealed record ChromeStrings(
    string SignIn, string MessageCenter, string Settings,
    string EnterImmersion, string ExitImmersion,
    string Minimize, string Maximize, string Restore, string Close);
```
### MediaLink

媒体栏链接项，每个 SidebarItem 扩展为一个 MediaLink：

- Media：媒体标识（"BILIBILI"、"CS" 等）
- JumpUrl：点击跳转 URL
- Monogram：缩略图单字母（≤2 字符直显，否则截取前 2 字符）
- IconKey：媒体图标资源键（"IconMediaBilibili"、"IconMediaCs" 等）

内容更新事件必须携带 `AppCode`。MainViewModel 应先确认事件身份与当前选择一致，再替换媒体列表，避免缓存命中后的后台
刷新把旧游戏的侧栏媒体串入当前页面。
