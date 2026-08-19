using System.Collections.ObjectModel;
using System.Globalization;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed record FileIssue(string Path, string Reason);

public sealed class IntegrityCheckViewModel : DialogViewModelBase, IDisposable
{
    private readonly IIntegrityService _integrity;
    private readonly IGameActionService _actions;
    private readonly IGameRegistry _registry;
    private readonly IToastService _toasts;
    private readonly string _uuid;
    private readonly bool _repairWhenDamaged;

    private CancellationTokenSource? _run;
    private IntegrityReport? _report;
    private long _filesDone;
    private long _filesTotal;
    private bool _running;
    public IntegrityCheckViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IIntegrityService integrity,
        IGameActionService actions,
        IGameSelectionService selection,
        IGameRegistry registry,
        IToastService toasts,
        IntegrityCheckRequest? request = null)
        : base(dialogs, localization)
    {
        _integrity = integrity;
        _actions = actions;
        _registry = registry;
        _toasts = toasts;
        _uuid = request?.Uuid ?? selection.CurrentGame?.Uuid ?? "";
        _repairWhenDamaged = request?.RepairWhenDamaged ?? false;

        GameName = selection.CurrentGame?.DisplayName ?? selection.CurrentGame?.GameName ?? "";

        Start = ReactiveCommand.CreateFromTask(VerifyAsync);
        Cancel = ReactiveCommand.Create(Stop);
        RepairNow = ReactiveCommand.CreateFromTask(RepairAsync);
    }

    public IntegrityCheckViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IIntegrityService>(),
            AppHost.GetForDesign<IGameActionService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            AppHost.GetForDesign<IGameRegistry>(),
            AppHost.GetForDesign<IToastService>())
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
        }
    }

    public bool IsIdle => !_running;

    public bool IsRepairing
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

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

    public string PhaseLabel => S["download.checking_game_complete"];

    public string ProgressLabel => S["gamesetting.files_checked"];

    public bool HasReport => _report is not null;

    public bool IsHealthy => _report?.IsHealthy == true;

    public bool IsDamaged => _report is not null && !_report.IsHealthy;

    public string HealthyText => S["game.current_game_file_latest_version"];

    public string DamagedText => S["game.game_resource_integrity_check_failed"];

    public string FilesCheckedText => Fill(
        "gamesetting.files_checked_count",
        (_report?.FilesChecked ?? 0).ToString("N0", CultureInfo.CurrentCulture));

    public string RepairSizeLabel => S["gamesetting.repair_size"];

    public string RepairSizeText => Humanise.Bytes(_report?.RepairSize ?? 0);

    public ObservableCollection<FileIssue> Issues { get; } = [];

    public string StartLabel => S["mainBtn.checkGameComplete"];

    public string CancelLabel => S["gameresource.cancel"];

    public string RepairLabel => S["game.start_repair"];

    public string CloseLabel => S["common.ok"];

    public ReactiveCommand<RxVoid, RxVoid> Start { get; }

    public ReactiveCommand<RxVoid, RxVoid> Cancel { get; }

    public ReactiveCommand<RxVoid, RxVoid> RepairNow { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        Start.ThrownExceptions,
        Cancel.ThrownExceptions,
        RepairNow.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        new ActionDisposable(Stop).DisposeWith(disposables);

        _actions.Progress
            .Subscribe(state =>
            {
                if (state is { } value) OnProgress(value);
            })
            .DisposeWith(disposables);

        Start.Execute().Subscribe(static _ => { }, static _ => { }).DisposeWith(disposables);
    }

    public void Dispose() => Stop();

    private async Task VerifyAsync()
    {
        if (IsRunning || string.IsNullOrEmpty(_uuid)) return;

        Stop();
        _run = new CancellationTokenSource();
        var token = _run.Token;

        _report = null;
        Issues.Clear();
        Ratio = 0;
        _filesDone = 0;
        _filesTotal = 0;
        RaiseResult();
        IsRunning = true;

        try
        {
            var report = await _actions.CheckGameCompleteAsync(_uuid, token).ConfigureAwait(true);
            if (report is null) return;

            _report = report;

            foreach (var path in _report.Missing) Issues.Add(new FileIssue(path, Tr("gamesetting.file_missing")));
            foreach (var path in _report.Corrupt) Issues.Add(new FileIssue(path, Tr("gamesetting.file_corrupt")));

            Ratio = 1;
        }
        catch (OperationCanceledException)
        {

        }
        finally
        {
            IsRunning = false;
            RaiseResult();
        }

        if (_repairWhenDamaged && IsDamaged) await RepairAsync().ConfigureAwait(true);
    }

    private void OnProgress(DownloadState state)
    {
        if (state.Progress is not { } progress) return;

        _filesDone = progress.Value;
        _filesTotal = progress.To;
        Ratio = progress.Ratio;

        this.RaisePropertyChanged(nameof(ProgressText));
        this.RaisePropertyChanged(nameof(PercentText));
    }

    private async Task RepairAsync()
    {
        if (_report is null || _report.IsHealthy || IsRepairing) return;

        var confirmed = await Dialogs.ConfirmAsync(
            RepairLabel,
            DestructiveMessage.Compose(
                Tr("game.scan_currently_installed_game_performed_confirm_missing"),
                (RepairSizeLabel, Humanise.Bytes(_report.RepairSize)),
                (S["gamesetting.files_to_replace"], Issues.Count.ToString("N0", CultureInfo.CurrentCulture)),
                (S["gameresource.current_game_path"], _registry.Find(_uuid)?.InstallPath)),
            RepairLabel,
            CancelLabel).ConfigureAwait(true);

        if (!confirmed) return;

        Stop();
        _run = new CancellationTokenSource();

        IsRepairing = true;
        IsRunning = true;
        Ratio = 0;

        try
        {
            await _integrity
                .RepairAsync(_uuid, _report, new Progress<DownloadState>(OnProgress), _run.Token)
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
            IsRepairing = false;
            IsRunning = false;
            RaiseResult();
        }
    }

    private void Stop()
    {
        _run?.Cancel();
        _run?.Dispose();
        _run = null;
    }

    private void RaiseResult()
    {
        this.RaisePropertyChanged(nameof(HasReport));
        this.RaisePropertyChanged(nameof(IsHealthy));
        this.RaisePropertyChanged(nameof(IsDamaged));
        this.RaisePropertyChanged(nameof(FilesCheckedText));
        this.RaisePropertyChanged(nameof(RepairSizeText));
        this.RaisePropertyChanged(nameof(ProgressText));
        this.RaisePropertyChanged(nameof(PercentText));
    }
}
