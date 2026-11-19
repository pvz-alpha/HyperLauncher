using System.Collections.ObjectModel;
using System.Globalization;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed record FileIssue(string Path, string Reason);

/// <summary>完整性检查结果和修复进度的对话框状态；检查进行时复用主按钮进度。</summary>
public sealed class IntegrityCheckViewModel : DialogViewModelBase, IDisposable
{
    private readonly IIntegrityService _integrity;
    private readonly IGameRegistry _registry;
    private readonly IToastService _toasts;
    private readonly RunningGameGuard _runningGame;
    private readonly string _appCode;
    private readonly bool _repairWhenDamaged;

    private CancellationTokenSource? _run;
    private readonly IntegrityReport? _report;
    private long _filesDone;
    private long _filesTotal;
    private bool _running;
    private bool _repairPromptStarted;

    public IntegrityCheckViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IIntegrityService integrity,
        IGameSelectionService selection,
        IGameRegistry registry,
        IToastService toasts,
        RunningGameGuard runningGame,
        IntegrityCheckRequest? request = null)
        : base(dialogs, localization)
    {
        _integrity = integrity;
        _registry = registry;
        _toasts = toasts;
        _runningGame = runningGame;
        _appCode = request?.AppCode ?? selection.CurrentGame?.AppCode ?? "";
        _repairWhenDamaged = request?.RepairWhenDamaged ?? false;
        _report = request?.Report;

        var selected = selection.CurrentGame?.AppCode == _appCode ? selection.CurrentGame : null;
        GameName = selected?.DisplayName ?? selected?.GameName ?? _appCode;

        Cancel = ReactiveCommand.Create(Stop);
        RepairNow = ReactiveCommand.CreateFromTask(RepairAsync);

        PopulateIssues();
    }

    public IntegrityCheckViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IIntegrityService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            AppHost.GetForDesign<IGameRegistry>(),
            AppHost.GetForDesign<IToastService>(),
            AppHost.GetForDesign<RunningGameGuard>())
    {
    }

    public override string Title => S["mainBtn.checkGameComplete"];

    public override string? Subtitle => string.IsNullOrEmpty(GameName) ? null : GameName;

    public override bool AllowLightDismiss => !IsRunning;

    public string GameName { get; }

    public bool IsRunning
    {
        get => _running;
        private set
        {
            this.RaiseAndSetIfChanged(ref _running, value);
            this.RaisePropertyChanged(nameof(IsIdle));
            this.RaisePropertyChanged(nameof(AllowLightDismiss));
            this.RaisePropertyChanged(nameof(ShowRepair));
            this.RaisePropertyChanged(nameof(ShowHealthyClose));
            this.RaisePropertyChanged(nameof(ShowDamagedClose));
        }
    }

    public bool IsIdle => !_running;

    public double Ratio
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string PercentText =>
        ((int)Math.Round(Ratio * 100)).ToString(CultureInfo.CurrentCulture) + "%";

    public string ProgressText => _filesTotal <= 0
        ? "—"
        : string.Create(
            CultureInfo.CurrentCulture,
            $"{_filesDone:N0} / {_filesTotal:N0}");

    public string PhaseLabel => RepairLabel;

    public string ProgressLabel => S["gamesetting.repair_size"];

    public bool IsHealthy => _report?.IsHealthy == true;

    public bool IsDamaged => _report is not null && !_report.IsHealthy;

    public bool ShowRepair => IsDamaged && IsIdle;

    public bool ShowHealthyClose => IsHealthy && IsIdle;

    public bool ShowDamagedClose => IsDamaged && IsIdle;

    public string HealthyText => S["game.current_game_file_latest_version"];

    public string DamagedText => S["game.game_resource_integrity_check_failed"];

    public string FilesCheckedText => Fill(
        "gamesetting.files_checked_count",
        (_report?.FilesChecked ?? 0).ToString("N0", CultureInfo.CurrentCulture));

    public string RepairSizeLabel => S["gamesetting.repair_size"];

    public string RepairSizeText => Humanise.Bytes(_report?.RepairSize ?? 0);

    public ObservableCollection<FileIssue> Issues { get; } = [];

    public string CancelLabel => S["gameresource.cancel"];

    public string RepairLabel => S["game.start_repair"];

    public string CloseLabel => S["common.ok"];

    public ReactiveCommand<RxVoid, RxVoid> Cancel { get; }

    public ReactiveCommand<RxVoid, RxVoid> RepairNow { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        Cancel.ThrownExceptions,
        RepairNow.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        new ActionDisposable(Stop).DisposeWith(disposables);

        if (!_repairWhenDamaged || !IsDamaged || _repairPromptStarted) return;

        _repairPromptStarted = true;
        RepairNow.Execute().Subscribe(static _ => { }, static _ => { }).DisposeWith(disposables);
    }

    public void Dispose() => Stop();

    private void PopulateIssues()
    {
        Issues.Clear();
        if (_report is null) return;

        foreach (var path in _report.Missing) Issues.Add(new FileIssue(path, Tr("gamesetting.file_missing")));
        foreach (var path in _report.Corrupt) Issues.Add(new FileIssue(path, Tr("gamesetting.file_corrupt")));
    }

    private void OnProgress(DownloadState state)
    {
        if (state.Progress is null) return;

        var display = ProgressDisplay.Resolve(state);
        _filesDone = display.Value;
        _filesTotal = display.Total;
        Ratio = display.Ratio;

        this.RaisePropertyChanged(nameof(ProgressText));
        this.RaisePropertyChanged(nameof(PercentText));
    }

    private async Task RepairAsync()
    {
        if (_report is null || _report.IsHealthy || IsRunning) return;

        var confirmed = await Dialogs.ConfirmAsync(
            RepairLabel,
            DestructiveMessage.Compose(
                Tr("game.scan_currently_installed_game_performed_confirm_missing"),
                (RepairSizeLabel, Humanise.Bytes(_report.RepairSize)),
                (S["gamesetting.files_to_replace"], Issues.Count.ToString("N0", CultureInfo.CurrentCulture)),
                (S["gameresource.current_game_path"], _registry.Find(_appCode)?.InstallPath)),
            RepairLabel,
            CancelLabel).ConfigureAwait(true);

        if (!confirmed || !await _runningGame.ConfirmClosedAsync(_appCode)) return;

        Stop();
        _run = new CancellationTokenSource();

        IsRunning = true;
        Ratio = 0;

        try
        {
            await _integrity
                .RepairAsync(_appCode, _report, new Progress<DownloadState>(OnProgress), _run.Token)
                .ConfigureAwait(true);

            _toasts.Show(Tr("game.game_installed_successfully"), ToastKind.Success);
            await _registry.RefreshAsync().ConfigureAwait(true);
            RequestClose();
        }
        catch (OperationCanceledException)
        {

        }
        finally
        {
            IsRunning = false;
        }
    }

    private void Stop()
    {
        _run?.Cancel();
        _run?.Dispose();
        _run = null;
    }

}
