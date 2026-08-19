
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

public interface INavigationService
{
    IObservable<AppPage> Current { get; }

    IObservable<NavigationTransition> Transitioning { get; }

    AppPage CurrentPage { get; }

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
    LauncherSettings,
    GameSettings,
    SingleEnt,
    MessageCenter,
    MicrocodeNotice,
    IntegrityCheck,
    About,
}

public interface IDialogService
{

    IObservable<DialogRequest?> Requests { get; }

    DialogRequest? CurrentRequest { get; }

    void Show(AppDialog dialog, object? parameter = null);

    void Close();

    Task<bool> ConfirmAsync(
        string title,
        string message,
        string? confirmLabel = null,
        string? cancelLabel = null,
        bool destructive = false);
}

public sealed record DialogRequest(AppDialog Dialog, object? Parameter = null);

public sealed class DialogService : IDialogService
{
    private readonly StateSignal<DialogRequest?> _requests = new(null);

    public Func<string, string, string?, string?, bool, Task<bool>>? ConfirmHandler { get; set; }

    public IObservable<DialogRequest?> Requests => _requests;

    public DialogRequest? CurrentRequest => _requests.Value;

    public void Show(AppDialog dialog, object? parameter = null) =>
        _requests.OnNext(new DialogRequest(dialog, parameter));

    public void Close() => _requests.OnNext(null);

    public Task<bool> ConfirmAsync(
        string title,
        string message,
        string? confirmLabel = null,
        string? cancelLabel = null,
        bool destructive = false) =>
        ConfirmHandler?.Invoke(title, message, confirmLabel, cancelLabel, destructive) ?? Task.FromResult(true);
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

public interface IToastService
{
    IObservable<Toast> Toasts { get; }

    void Show(string message, ToastKind kind = ToastKind.Info, TimeSpan? duration = null);
}

public sealed class ToastService : IToastService
{
    private readonly Signal<Toast> _toasts = new();

    public IObservable<Toast> Toasts => _toasts;

    public void Show(string message, ToastKind kind = ToastKind.Info, TimeSpan? duration = null) =>
        _toasts.OnNext(new Toast(message, kind, duration));
}
