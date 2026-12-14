namespace HyperLauncher.Services.Notifications;

public enum ToastKind
{
    Info,
    Success,
    Warning,
    Error,
}

public sealed record Toast(string Message, ToastKind Kind = ToastKind.Info, TimeSpan? Duration = null)
{
    /// <summary>官方 CToastWnd / CFadeWnd 默认停留时长（2000ms）。</summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMilliseconds(2000);

    public Guid Id { get; } = Guid.NewGuid();

    public TimeSpan Lifetime => Duration is { Ticks: > 0 } value ? value : DefaultDuration;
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
