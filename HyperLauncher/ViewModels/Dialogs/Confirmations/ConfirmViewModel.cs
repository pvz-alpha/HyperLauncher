using HyperLauncher.Services.Dialogs;
using HyperLauncher.Views.Dialogs.Confirmations;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;

namespace HyperLauncher.ViewModels.Dialogs.Confirmations;

/// <summary>嵌套确认框的单次答复状态，确保重复关闭不会多次完成同一个任务。</summary>
public sealed class ConfirmViewModel : DialogViewModelBase
{
    private readonly string _title;
    private readonly string? _confirmLabel;
    private readonly string? _cancelLabel;
    private readonly Action<bool> _answer;
    private readonly object? _detail;
    private bool _answered;

    public ConfirmViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        string title,
        string message,
        string? confirmLabel,
        string? cancelLabel,
        Action<bool> answer,
        bool destructive = false,
        object? detail = null,
        bool canConfirm = true,
        bool showCancel = true)
        : base(dialogs, localization)
    {
        _title = title;
        Message = message;
        _confirmLabel = confirmLabel;
        _cancelLabel = cancelLabel;
        _answer = answer;
        IsDestructive = destructive;
        ShowCancel = showCancel;
        _detail = detail;

        Accept = ReactiveCommand.Create(() => Answer(true),
            detail is InstallConfirmDetail install ? install.CanConfirm : Signal.Emit(canConfirm));
        Reject = ReactiveCommand.Create(() => Answer(false));
    }

    /// <summary>可选的结构化正文，由 ConfirmView 的数据模板呈现；为空时只显示 <see cref="Message"/>。</summary>
    public object? Detail => _detail is McpToolsDetail tools ? tools.Localize(Localization) : _detail;

    public bool HasDetail => _detail is not null;

    public bool IsInstallConfirmation => _detail is InstallConfirmDetail;

    public bool IsUpdateConfirmation => _detail is UpdateConfirmDetail;

    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);

    public ConfirmViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            "modal.system_prompt",
            "",
            null,
            null,
            static _ => { })
    {
    }

    public override string Title => _detail is McpToolsDetail ? Tr(McpToolsDetail.TitleKey) : _title;

    public string Message { get; }

    public bool IsDestructive { get; }

    public bool ShowCancel { get; }

    public int ConfirmColumn => ShowCancel ? 1 : 0;

    public int ConfirmColumnSpan => ShowCancel ? 1 : 2;

    public string ConfirmLabel => _detail is McpToolsDetail
        ? Tr("common.close")
        : string.IsNullOrEmpty(_confirmLabel) ? S["modal.confirm"] : _confirmLabel;

    public string CancelLabel => string.IsNullOrEmpty(_cancelLabel) ? S["modal.cancel"] : _cancelLabel;

    public override bool ShowClose => false;

    public ReactiveCommand<RxVoid, RxVoid> Accept { get; }

    public ReactiveCommand<RxVoid, RxVoid> Reject { get; }

    public override void RequestClose() => Answer(false);

    private void Answer(bool result)
    {
        if (_answered) return;
        _answered = true;
        _answer(result);
    }
}
