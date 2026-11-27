using HyperSDK.Api;
using HyperSDK.Models;

namespace HyperLauncher.Services.Dialogs;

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
