using System.Reactive.Linq;
using System.Reactive.Subjects;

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

    AppPage CurrentPage { get; }

    void NavigateTo(AppPage page);
}

public sealed class NavigationService : INavigationService
{
    private readonly BehaviorSubject<AppPage> _current = new(AppPage.GameHome);

    public IObservable<AppPage> Current => _current;

    public AppPage CurrentPage => _current.Value;

    public void NavigateTo(AppPage page)
    {
        if (_current.Value != page) _current.OnNext(page);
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
    private readonly BehaviorSubject<DialogRequest?> _requests = new(null);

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
    private readonly Subject<Toast> _toasts = new();

    public IObservable<Toast> Toasts => _toasts;

    public void Show(string message, ToastKind kind = ToastKind.Info, TimeSpan? duration = null) =>
        _toasts.OnNext(new Toast(message, kind, duration));
}
