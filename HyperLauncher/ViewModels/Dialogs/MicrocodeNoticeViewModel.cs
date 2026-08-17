using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed class MicrocodeNoticeViewModel : DialogViewModelBase
{
    private readonly IMicrocodeService _microcode;
    private readonly IHardwareInfo _hardware;
    private readonly ISettingsService _settings;
    private readonly IDialogPlatform _platform;

    private MicrocodeInfo? _info;
    private HardwareSnapshot? _snapshot;
    private bool _loading = true;

    public MicrocodeNoticeViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IMicrocodeService microcode,
        IHardwareInfo hardware,
        ISettingsService settings,
        IDialogPlatform platform)
        : base(dialogs, localization)
    {
        _microcode = microcode;
        _hardware = hardware;
        _settings = settings;
        _platform = platform;

        OpenAdvisory = ReactiveCommand.Create(() => _platform.OpenUrl(_microcode.AdvisoryUri));
        Acknowledge = ReactiveCommand.CreateFromTask(AcknowledgeAsync);
    }

    public MicrocodeNoticeViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IMicrocodeService>(),
            AppHost.GetForDesign<IHardwareInfo>(),
            AppHost.GetForDesign<ISettingsService>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => S["microcode.device_upgrade_alert"];

    public bool IsLoading
    {
        get => _loading;
        private set => this.RaiseAndSetIfChanged(ref _loading, value);
    }

    public bool IsAffected => _info is not null;

    public bool IsUnaffected => !IsLoading && _info is null;

    public string WarningText => S["microcode.intel_cpu_microcode_low_warn"];

    public string SuggestionText => S["microcode.suggest_update_bios_microcode"];

    public string UnaffectedText => S["microcode.not_affected"];

    public string CpuLabel => S["microcode.cpu_name_label"];

    public string BaseboardLabel => S["microcode.motherboard_name_label"];

    public string MicrocodeLabel => S["microcode.current_microcode_version"];

    public string BiosDateLabel => S["microcode.bios_release_date"];

    public string CpuName => Coalesce(_info?.CpuName, _snapshot?.CpuName);

    public string BaseboardName => Coalesce(_info?.BaseboardName, _snapshot?.BaseboardName);

    public string MicrocodeVersion => Coalesce(_info?.MicrocodeVersion, _snapshot?.MicrocodeVersion);

    public string BiosReleaseDate => Coalesce(_info?.BiosReleaseDate, _snapshot?.BiosReleaseDate);

    public string AdvisoryLeadIn => S["microcode.check_intel_doc_solution1"].TrimEnd();

    public string AdvisoryLinkText => S["microcode.check_intel_doc_solution2"];

    public string AdvisoryTrailer => S["microcode.check_intel_doc_solution3"].TrimStart(' ', '.', '。', '，', ',');

    public string AcknowledgeLabel => S["gpu.do_not_remind_again"];

    public string LaterLabel => S["game.later"];

    public ReactiveCommand<Unit, Unit> OpenAdvisory { get; }

    public ReactiveCommand<Unit, Unit> Acknowledge { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        OpenAdvisory.ThrownExceptions,
        Acknowledge.ThrownExceptions,
    ];

    protected override void OnActivated(ActivationDisposable disposables)
    {
        Observable
            .FromAsync(ct => _microcode.CheckAsync(ct))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(
                info =>
                {
                    _info = info;
                    IsLoading = false;
                    this.RaisePropertyChanged(string.Empty);
                },
                _ =>
                {
                    IsLoading = false;
                    this.RaisePropertyChanged(string.Empty);
                })
            .DisposeWith(disposables);

        Observable
            .FromAsync(ct => _hardware.GetAsync(ct))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(
                snapshot =>
                {
                    _snapshot = snapshot;
                    this.RaisePropertyChanged(string.Empty);
                },
                static _ => { })
            .DisposeWith(disposables);
    }

    private static string Coalesce(string? first, string? second)
    {
        if (!string.IsNullOrWhiteSpace(first)) return first;
        return string.IsNullOrWhiteSpace(second) ? "—" : second;
    }

    private async Task AcknowledgeAsync()
    {
        await _settings
            .UpdateLauncherAsync(s => s with { MicrocodeNoticeAcknowledged = true })
            .ConfigureAwait(true);

        RequestClose();
    }
}
