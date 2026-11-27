
using Avalonia.Threading;
using HyperLauncher.ViewModels;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;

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
    private readonly IGameSelectionService _selection;
    private readonly StateSignal<AppPage> _current = new(AppPage.GameHome);
    private readonly Signal<NavigationTransition> _transitioning = new();

    private IDisposable? _pendingNavigation;
    private AppPage? _pendingPage;
    private int _navigationGeneration;

    public NavigationService(ISettingsService settings, IGameSelectionService selection)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _selection = selection;
    }

    public IObservable<AppPage> Current => _current;

    public IObservable<NavigationTransition> Transitioning => _transitioning;

    public AppPage CurrentPage => _current.Value;

    public void NavigateTo(AppPage page)
    {
        var target = ResolvePage(page);
        var from = _current.Value;
        if (_pendingNavigation is not null && _pendingPage == page) return;
        if (from == target && _pendingNavigation is null) return;

        _pendingNavigation?.Dispose();
        _pendingNavigation = null;
        _pendingPage = null;
        var generation = Interlocked.Increment(ref _navigationGeneration);

        if (from == target)
        {
            _transitioning.OnNext(new NavigationTransition(from, target));
            return;
        }

        if (from != AppPage.AllGames || Motion.IsReduced(_settings.Launcher.ReduceMotion))
        {
            _current.OnNext(target);
            return;
        }

        _transitioning.OnNext(new NavigationTransition(from, target));
        _pendingPage = page;
        _pendingNavigation = DispatcherTimer.RunOnce(() =>
        {
            _pendingNavigation = null;
            _pendingPage = null;
            if (generation == Volatile.Read(ref _navigationGeneration))
                _current.OnNext(ResolvePage(page));
        }, AllGamesExitDuration);
    }

    private AppPage ResolvePage(AppPage page) =>
        page == AppPage.GameHome && _selection.CurrentGame is null or { Show404Page: true }
            ? AppPage.NotAvailable : page;

    public void Dispose()
    {
        _pendingNavigation?.Dispose();
        _pendingNavigation = null;
        _pendingPage = null;
        _transitioning.Dispose();
        _current.Dispose();
    }
}

/// <summary>显示应用对话框和确认提示。</summary>
public interface IDialogService
{

    /// <summary>当前对话框请求变化流。</summary>
    IObservable<DialogRequest?> Requests { get; }

    /// <summary>获取当前对话框请求。</summary>
    DialogRequest? CurrentRequest { get; }

    bool HasPendingConfirmation { get; }

    /// <summary>显示指定应用对话框。</summary>
    void Show(DialogRequest request);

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
    bool CanConfirm = true,
    bool ShowCancel = true);

public enum GameSettingsPage
{
    Management,
    Advanced,
    Logs,
    Development,
}

public closed record DialogRequest
{
    public sealed record Login(LauncherRegion? Region = null) : DialogRequest;
    public sealed record PersonalCenter : DialogRequest;
    public sealed record AccountRestricted(AccountRestriction Restriction) : DialogRequest;
    public sealed record LauncherSettings : DialogRequest;
    public sealed record GameSettings(string? AppCode = null, GameSettingsPage Page = GameSettingsPage.Management) : DialogRequest;
    public sealed record Activity(SingleEnt? Entry) : DialogRequest;
    public sealed record MessageCenter : DialogRequest;
    public sealed record MicrocodeNotice : DialogRequest;
}

public sealed class DialogService : IDialogService, IDisposable
{
    private readonly StateSignal<DialogRequest?> _requests = new(null);
    private int _pendingConfirmations;

    public Func<ConfirmRequest, Task<bool>>? ConfirmHandler { get; set; }

    public IObservable<DialogRequest?> Requests => _requests;

    public DialogRequest? CurrentRequest => _requests.Value;

    public bool HasPendingConfirmation => Volatile.Read(ref _pendingConfirmations) != 0;

    public void Show(DialogRequest request) => _requests.OnNext(request);

    public void Close() => _requests.OnNext(null);

    public async Task<bool> ConfirmAsync(ConfirmRequest request)
    {
        if (ConfirmHandler is not { } show) return false;

        Interlocked.Increment(ref _pendingConfirmations);
        try { return await show(request).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _pendingConfirmations); }
    }

    public void Dispose() => _requests.Dispose();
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

public sealed class ToastService : IToastService, IDisposable
{
    private readonly Signal<Toast> _toasts = new();

    public IObservable<Toast> Toasts => _toasts;

    public void Show(string message, ToastKind kind = ToastKind.Info, TimeSpan? duration = null) =>
        _toasts.OnNext(new Toast(message, kind, duration));

    public void Dispose() => _toasts.Dispose();
}
