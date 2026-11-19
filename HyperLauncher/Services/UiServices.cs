
using Avalonia.Threading;
using HyperLauncher.ViewModels;
using HyperSDK.Abstractions;

namespace HyperLauncher.Services;

public enum AppPage
{

    GameHome,

    AllGames,

    NotAvailable,
}

/// <summary>维护主窗口页面导航和退场过渡。</summary>
public interface INavigationService
{
    /// <summary>当前页面变化流。</summary>
    IObservable<AppPage> Current { get; }

    /// <summary>页面切换开始事件流。</summary>
    IObservable<NavigationTransition> Transitioning { get; }

    /// <summary>获取当前页面。</summary>
    AppPage CurrentPage { get; }

    /// <summary>导航到指定页面。</summary>
    void NavigateTo(AppPage page);
}

public readonly record struct NavigationTransition(AppPage From, AppPage To);

public sealed class NavigationService : INavigationService, IDisposable
{
    private static readonly TimeSpan AllGamesExitDuration = TimeSpan.FromMilliseconds(100);

    private readonly ISettingsService _settings;
    private readonly StateSignal<AppPage> _current = new(AppPage.GameHome);
    private readonly Signal<NavigationTransition> _transitioning = new();

    private IDisposable? _pendingNavigation;
    private AppPage? _pendingPage;
    private int _navigationGeneration;

    public NavigationService(ISettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    public IObservable<AppPage> Current => _current;

    public IObservable<NavigationTransition> Transitioning => _transitioning;

    public AppPage CurrentPage => _current.Value;

    public void NavigateTo(AppPage page)
    {
        var from = _current.Value;
        if (_pendingNavigation is not null && _pendingPage == page) return;
        if (from == page) return;

        _pendingNavigation?.Dispose();
        _pendingNavigation = null;
        _pendingPage = null;
        var generation = Interlocked.Increment(ref _navigationGeneration);

        if (from != AppPage.AllGames || Motion.IsReduced(_settings.Launcher.ReduceMotion))
        {
            _current.OnNext(page);
            return;
        }

        _transitioning.OnNext(new NavigationTransition(from, page));
        _pendingPage = page;
        _pendingNavigation = DispatcherTimer.RunOnce(() =>
        {
            _pendingNavigation = null;
            _pendingPage = null;
            if (generation == Volatile.Read(ref _navigationGeneration))
                _current.OnNext(page);
        }, AllGamesExitDuration);
    }

    public void Dispose()
    {
        _pendingNavigation?.Dispose();
        _pendingNavigation = null;
        _pendingPage = null;
        _transitioning.Dispose();
        _current.Dispose();
    }
}

public enum AppDialog
{
    Login,
    PersonalCenter,
    UserCenter,
    AccountRestricted,
    LauncherSettings,
    GameSettings,
    InjectionSettings,
    SingleEnt,
    MessageCenter,
    MicrocodeNotice,
    IntegrityCheck,
    About,
}

/// <summary>显示应用对话框和确认提示。</summary>
public interface IDialogService
{

    /// <summary>当前对话框请求变化流。</summary>
    IObservable<DialogRequest?> Requests { get; }

    /// <summary>获取当前对话框请求。</summary>
    DialogRequest? CurrentRequest { get; }

    /// <summary>显示指定应用对话框。</summary>
    void Show(AppDialog dialog, object? parameter = null);

    /// <summary>关闭当前应用对话框。</summary>
    void Close();

    /// <summary>显示确认提示并返回用户选择。</summary>
    Task<bool> ConfirmAsync(ConfirmRequest request);

    /// <summary>显示纯文本确认提示并返回用户选择。</summary>
    Task<bool> ConfirmAsync(
        string title,
        string message,
        string? confirmLabel = null,
        string? cancelLabel = null,
        bool destructive = false) =>
        ConfirmAsync(new ConfirmRequest(title, message, confirmLabel, cancelLabel, destructive));
}

/// <summary>
/// 确认框请求。<see cref="Detail"/> 为可选的结构化内容（如更新确认框的空间条和说明列表），由确认框按类型选择模板；
/// <see cref="CanConfirm"/> 为假时确认按钮禁用，例如磁盘空间不足时继续只会在预检阶段失败。
/// </summary>
public sealed record ConfirmRequest(
    string Title,
    string Message,
    string? ConfirmLabel = null,
    string? CancelLabel = null,
    bool Destructive = false,
    object? Detail = null,
    bool CanConfirm = true);

public sealed record DialogRequest(AppDialog Dialog, object? Parameter = null);

public sealed class DialogService : IDialogService
{
    private readonly StateSignal<DialogRequest?> _requests = new(null);

    public Func<ConfirmRequest, Task<bool>>? ConfirmHandler { get; set; }

    public IObservable<DialogRequest?> Requests => _requests;

    public DialogRequest? CurrentRequest => _requests.Value;

    public void Show(AppDialog dialog, object? parameter = null) =>
        _requests.OnNext(new DialogRequest(dialog, parameter));

    public void Close() => _requests.OnNext(null);

    public Task<bool> ConfirmAsync(ConfirmRequest request) =>
        ConfirmHandler?.Invoke(request) ?? Task.FromResult(request.CanConfirm);
}

public enum ToastKind
{
    Info,
    Success,
    Warning,
    Error,
}

public sealed record Toast(string Message, ToastKind Kind = ToastKind.Info, TimeSpan? Duration = null)
{
    public Guid Id { get; } = Guid.NewGuid();

    public TimeSpan Lifetime => Duration ?? TimeSpan.FromSeconds(Kind == ToastKind.Error ? 6 : 3);
}

/// <summary>发布短时提示消息。</summary>
public interface IToastService
{
    /// <summary>提示消息事件流。</summary>
    IObservable<Toast> Toasts { get; }

    /// <summary>显示指定类型和持续时间的提示。</summary>
    void Show(string message, ToastKind kind = ToastKind.Info, TimeSpan? duration = null);
}

public sealed class ToastService : IToastService
{
    private readonly Signal<Toast> _toasts = new();

    public IObservable<Toast> Toasts => _toasts;

    public void Show(string message, ToastKind kind = ToastKind.Info, TimeSpan? duration = null) =>
        _toasts.OnNext(new Toast(message, kind, duration));
}
