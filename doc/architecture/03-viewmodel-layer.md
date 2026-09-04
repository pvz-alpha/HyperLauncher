# ViewModel 层

> 核对日期：2026-09-02。响应式代码使用 lean `ReactiveUI.Primitives`；本页旧示例中的传统 Rx 名称仅用于概念对照，
> 新代码不得引入 `System.Reactive` 或 `.Reactive` 兼容包。

## 概述

项目使用 ReactiveUI（lean ReactiveUI.Primitives 分支）作为 MVVM 框架。ViewModel 继承 ViewModelBase : ReactiveObject，通过 RaiseAndSetIfChanged、ObservableAsPropertyHelper、ReactiveCommand、WhenAnyValue 等实现响应式 UI。

## ViewModelBase

```csharp
public abstract class ViewModelBase : ReactiveObject, IActivatableViewModel
{
    public ViewModelActivator Activator { get; } = new();
}
```
所有 ViewModel 通过 IActivatableViewModel 支持生命周期管理（WhenActivated）。

## 属性通知

### RaiseAndSetIfChanged

最核心的通知方法，兼具相等判断、字段更新和 PropertyChanged 通知：

```csharp
public bool HasVideo
{
    get;
    private set
    {
        this.RaiseAndSetIfChanged(ref field, value);
        this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
        this.RaisePropertyChanged(nameof(BackgroundVideoSource));
    }
}
```
**工作流程：**
1. EqualityComparer<T>.Default.Equals(field, value) 判断新旧值是否相同
2. 相同 → 直接返回 false（不发通知）
3. 不同 → 先发 PropertyChanging，再更新字段，最后发 PropertyChanged
4. 返回 	rue

**使用 field 关键字（C# 14）：** ef field 直接引用编译器的隐式后备字段，get; 是自动 getter，无需手动声明字段。

### RaisePropertyChanged

只发通知，不更新字段。用于计算属性（无后备字段）的联动通知：

```csharp
// 计算属性
public bool ShowDynamicWallpaper => HasVideo && IsDynamicWallpaper;

// 当 HasVideo 或 IsDynamicWallpaper 改变时，手动通知
private set
{
    this.RaiseAndSetIfChanged(ref field, value);
    this.RaisePropertyChanged(nameof(ShowDynamicWallpaper));
}
```
## 派生属性（ObservableAsPropertyHelper）

将 IObservable<T> 的最新值自动变成只读属性，并自动发通知：

```csharp
// 1. 声明 OAPH 字段
private readonly ObservableAsPropertyHelper<AppPage> _currentPage;

// 2. 从流创建
_currentPage = navigation.Current
    .ObserveOn(AvaloniaScheduler.Instance)
    .ToProperty(this, nameof(CurrentPage), navigation.CurrentPage);

// 3. 公开只读属性
public AppPage CurrentPage => _currentPage.Value;
```
**原理：**
- ToProperty 订阅流，缓存每次发射的最新值
- 每次新值到达，自动 RaisePropertyChanged
- _currentPage.Value 只读缓存，不触发订阅
- OAPH 是 IDisposable，需随 ViewModel 一起释放

## ReactiveCommand

基于 IObservable<bool> 的 ICommand 实现：

```csharp
var canRefresh = this.WhenAnyValue(x => x.Query, q => !string.IsNullOrWhiteSpace(q));
Refresh = ReactiveCommand.CreateFromTask(RefreshAsync, canRefresh);

// IsExecuting、ThrownExceptions、CanExecute 都是流
Refresh.IsExecuting.ToProperty(this, x => x.IsBusy);
Refresh.ThrownExceptions.Subscribe(ex => LastError = ex.Message);
```
## WhenAnyValue

将属性变化转换为 IObservable<T> 流：

```csharp
// 单属性
this.WhenAnyValue(x => x.Query)
    .Select(q => !string.IsNullOrWhiteSpace(q))
    .ToProperty(this, x => x.CanRefresh);

// 多属性组合
this.WhenAnyValue(x => x.FirstName, x => x.LastName, (f, l) => $"{f} {l}")
    .ToProperty(this, x => x.FullName);
```
WhenAnyValue 使用表达式树（反射），但项目通过 TrimmerRootAssembly 保留被引用的属性元数据，并用 [UnconditionalSuppressMessage] 抑制 IL2026 警告，确保 Native AOT 兼容。

## 生命周期（WhenActivated）

管理 ViewModel 激活/停用，统一清理订阅防止泄漏：

```csharp
this.WhenActivated(disposables =>
{
    selection.Current
        .Select(game => ...)
        .Switch()
        .Subscribe(...)
        .DisposeWith(disposables);   // 停用时自动 dispose
});
```
**调用链：**
- View 附加到视觉树 → _model.Activator.Activate()
- View 脱离视觉树 → _model.Activator.Deactivate()
- 停用时所有通过 DisposeWith 注册的订阅自动释放

## 内容加载与游戏切换

GameHomeViewModel 不直接按游戏创建多个实例，而是通过 IGameSelectionService.Current 观察当前选中游戏，流式加载内容：

```csharp
selection.Current
    .Select(game => string.IsNullOrWhiteSpace(game?.AppCode)
        ? Signal.Emit<MainContent?>(null)
        : Signal.FromAsync(token => _content.LoadAsync(game.AppCode, token)))
    .Switch()
    .Subscribe(...)
```
Switch() 确保新游戏选择时自动取消旧请求，只关注最新内容。

## 主操作与预下载快照

`PrimaryActionViewModel` 不把服务状态逐个暴露给 XAML，而是将主操作和预下载分别折叠为稳定快照：

- 主操作公开 `State`、`Label`、`Readout`、`Ratio`、`IsIndeterminate`、`Menu` 和 `MainDownloadCard`。
- 预下载公开 `PreDownloadButtonPresentation`，其中同时包含状态、提示、可访问名称、下载浮窗模型和 `GameTheme`。
- `GameHomeView` 只绑定该快照并根据主题布置按钮伪类；悬停逻辑由视图维护，下载、暂停、恢复和取消仍由编排服务处理。

把主题和可见状态放进同一个预下载快照可避免游戏切换或高频进度更新期间，按钮颜色、图标和浮窗属于不同游戏的短暂错配。

## 响应式调度

- **UI 更新**：AvaloniaScheduler.Instance（ObserveOn）
- **后台工作**：Signal.FromAsync 在线程池执行
- **流组合**：CombineLatest、DistinctUntilChanged、Throttle 等标准 Rx 操作符
