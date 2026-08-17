using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed class LauncherSettingsViewModel : DialogViewModelBase, IDisposable
{
    private const long BytesPerMegabyte = 1024L * 1024L;

    private readonly ISettingsService _settings;
    private readonly IDownloadCacheService _downloadCache;
    private readonly MediaFileCache _mediaCache;
    private readonly DiskResponseCache _responseCache;
    private readonly BootstrapContext _bootstrap;
    private readonly IDialogPlatform _platform;
    private readonly Subject<Unit> _numericChanged = new();

    private bool _applying;

    private LocaleInfo? _selectedLanguage;
    private string? _installRoot;
    private int _maxParallelDownloads = 8;
    private bool _speedLimited;
    private double _speedLimitMegabytes = 10;
    private bool _closeToTray;
    private bool _runAtLogin;
    private bool _autoUpdateLauncher = true;
    private bool _immersionMode;
    private bool _reduceMotion;
    private bool _dynamicWallpaper = true;
    private long _cacheBytes = -1;
    private bool _busy;

    public LauncherSettingsViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        ISettingsService settings,
        IDownloadCacheService downloadCache,
        MediaFileCache mediaCache,
        DiskResponseCache responseCache,
        BootstrapContext bootstrap,
        IDialogPlatform platform)
        : base(dialogs, localization)
    {
        _settings = settings;
        _downloadCache = downloadCache;
        _mediaCache = mediaCache;
        _responseCache = responseCache;
        _bootstrap = bootstrap;
        _platform = platform;

        Languages = localization.Available;
        ReadFrom(settings.Launcher);

        BrowseInstallRoot = ReactiveCommand.CreateFromTask(BrowseInstallRootAsync);
        OpenInstallRoot = ReactiveCommand.Create(() => _platform.OpenFolder(EffectiveInstallRoot));
        ClearCache = ReactiveCommand.CreateFromTask(ClearCacheAsync);
        ShowAbout = ReactiveCommand.Create(() => Dialogs.Show(AppDialog.About));
    }

    public LauncherSettingsViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<ISettingsService>(),
            AppHost.GetForDesign<IDownloadCacheService>(),
            AppHost.GetForDesign<MediaFileCache>(),
            AppHost.GetForDesign<DiskResponseCache>(),
            AppHost.GetForDesign<BootstrapContext>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => S["settings.common_setting"];

    public string LanguageHeader => S["settings.common.launguage_setting"];

    public string LanguageHint => S["settings.common.language_hint"];

    public string InstallHeader => S["gamepath.game_installation_path"];

    public string DownloadHeader => S["settings.common.download_setting"];

    public string StartupHeader => S["settings.common.startup_setting"];

    public string AppearanceHeader => S["settings.common.appearance_setting"];

    public string StorageHeader => S["settings.common.storage_setting"];

    public string InfoHeader => S["settings.launcher_info"];

    public IReadOnlyList<LocaleInfo> Languages { get; }

    public LocaleInfo? SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (ReferenceEquals(_selectedLanguage, value)) return;
            this.RaiseAndSetIfChanged(ref _selectedLanguage, value);

            if (_applying || value is null) return;

            _ = Localization.SetLanguageAsync(value.Tag);
            Persist(s => s with { Language = value.Tag });
        }
    }

    public string InstallRootLabel => S["gamepath.game_installation_path"];

    public string BrowseLabel => S["gamepath.select_installation_path"];

    public string OpenFolderLabel => S["gameresource.open_file_location"];

    public string? InstallRoot
    {
        get => _installRoot;
        private set => this.RaiseAndSetIfChanged(ref _installRoot, value);
    }

    public string EffectiveInstallRoot =>
        string.IsNullOrWhiteSpace(InstallRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "HyperLauncher",
                "Games")
            : InstallRoot;

    public ReactiveCommand<Unit, Unit> BrowseInstallRoot { get; }

    public ReactiveCommand<Unit, Unit> OpenInstallRoot { get; }

    public string ConcurrencyLabel => S["settings.common.download_concurrency"];

    public string SpeedLimitLabel => S["settings.common.limit_download_speed"];

    public string UnlimitedLabel => S["settings.common.not_limit_speed"];

    public int MaxParallelDownloads
    {
        get => _maxParallelDownloads;
        set
        {
            if (_maxParallelDownloads == value) return;
            this.RaiseAndSetIfChanged(ref _maxParallelDownloads, value);
            this.RaisePropertyChanged(nameof(ConcurrencyValue));
            this.RaisePropertyChanged(nameof(ConcurrencyText));

            if (!_applying) _numericChanged.OnNext(Unit.Default);
        }
    }

    public double ConcurrencyValue
    {
        get => _maxParallelDownloads;
        set => MaxParallelDownloads = (int)Math.Round(value);
    }

    public string ConcurrencyText => MaxParallelDownloads.ToString(CultureInfo.CurrentCulture);

    public bool IsSpeedUnlimited
    {
        get => !_speedLimited;
        set
        {
            if (_speedLimited == !value) return;
            _speedLimited = !value;

            this.RaisePropertyChanged(nameof(IsSpeedUnlimited));
            this.RaisePropertyChanged(nameof(IsSpeedLimited));
            this.RaisePropertyChanged(nameof(SpeedLimitText));

            if (!_applying) _numericChanged.OnNext(Unit.Default);
        }
    }

    public bool IsSpeedLimited => _speedLimited;

    public double SpeedLimitMegabytes
    {
        get => _speedLimitMegabytes;
        set
        {
            var rounded = Math.Round(Math.Clamp(value, 1, 200), 1);
            if (Math.Abs(_speedLimitMegabytes - rounded) < 0.05) return;

            this.RaiseAndSetIfChanged(ref _speedLimitMegabytes, rounded);
            this.RaisePropertyChanged(nameof(SpeedLimitText));

            if (!_applying) _numericChanged.OnNext(Unit.Default);
        }
    }

    public string SpeedLimitText =>
        IsSpeedLimited ? Humanise.Rate(SpeedLimitMegabytes * BytesPerMegabyte) : UnlimitedLabel;

    public string CloseBehaviourLabel => S["settings.common.close_setting"];

    public string MinimiseToTrayLabel => S["settings.common.minimize_system_tray"];

    public string ExitLabel => S["settings.common.exit_app"];

    public string RunAtLoginLabel => S["settings.common.auto_startup"];

    public string RunAtLoginHint => S["settings.common.starter_run_automatically_after_machine_turned"];

    public string AutoUpdateLabel => S["settings.common.auto_update_launcher"];

    public bool CloseToTray
    {
        get => _closeToTray;
        set
        {
            if (_closeToTray == value) return;
            this.RaiseAndSetIfChanged(ref _closeToTray, value);
            this.RaisePropertyChanged(nameof(CloseToExit));

            if (!_applying) Persist(s => s with { CloseToTray = value });
        }
    }

    public bool CloseToExit
    {
        get => !_closeToTray;
        set
        {
            if (value) CloseToTray = false;
        }
    }

    public bool RunAtLogin
    {
        get => _runAtLogin;
        set
        {
            if (_runAtLogin == value) return;
            this.RaiseAndSetIfChanged(ref _runAtLogin, value);

            if (!_applying) Persist(s => s with { RunAtLogin = value });
        }
    }

    public bool AutoUpdateLauncher
    {
        get => _autoUpdateLauncher;
        set
        {
            if (_autoUpdateLauncher == value) return;
            this.RaiseAndSetIfChanged(ref _autoUpdateLauncher, value);

            if (!_applying) Persist(s => s with { AutoUpdateLauncher = value });
        }
    }

    public string ImmersionLabel => S["settings.common.immersion_mode"];

    public string ImmersionHint => S["settings.common.immersion_mode_hint"];

    public string ReduceMotionLabel => S["settings.common.reduce_motion"];

    public string ReduceMotionHint => S["settings.common.reduce_motion_hint"];

    public string DynamicWallpaperLabel => S["settings.common.dynamic_wallpaper"];

    public bool ImmersionMode
    {
        get => _immersionMode;
        set
        {
            if (_immersionMode == value) return;
            this.RaiseAndSetIfChanged(ref _immersionMode, value);

            if (!_applying) Persist(s => s with { ImmersionMode = value });
        }
    }

    public bool ReduceMotion
    {
        get => _reduceMotion;
        set
        {
            if (_reduceMotion == value) return;
            this.RaiseAndSetIfChanged(ref _reduceMotion, value);

            if (!_applying) Persist(s => s with { ReduceMotion = value });
        }
    }

    public bool DynamicWallpaper
    {
        get => _dynamicWallpaper;
        set
        {
            if (_dynamicWallpaper == value) return;
            this.RaiseAndSetIfChanged(ref _dynamicWallpaper, value);

            if (!_applying) Persist(s => s with { DynamicWallpaper = value });
        }
    }

    public string ClearCacheLabel => S["settings.general.clear_cache"];

    public string CacheSizeLabel => S["settings.common.cache_size"];

    public string CacheLocationLabel => S["settings.common.cache_location"];

    public string CacheSizeText => _cacheBytes < 0 ? "—" : Humanise.Bytes(_cacheBytes);

    public bool IsBusy
    {
        get => _busy;
        private set => this.RaiseAndSetIfChanged(ref _busy, value);
    }

    public ReactiveCommand<Unit, Unit> ClearCache { get; }

    public string VersionLabel => S["about.launcher_version"];

    public string VersionValue => _bootstrap.LauncherVersion;

    public string AboutLabel => S["settings.launcher_info"];

    public ReactiveCommand<Unit, Unit> ShowAbout { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        BrowseInstallRoot.ThrownExceptions,
        OpenInstallRoot.ThrownExceptions,
        ClearCache.ThrownExceptions,
        ShowAbout.ThrownExceptions,
    ];

    protected override void OnActivated(CompositeDisposable disposables)
    {

        _settings.LauncherChanged
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(ReadFrom)
            .DisposeWith(disposables);

        _numericChanged
            .Throttle(TimeSpan.FromMilliseconds(250), RxSchedulers.TaskpoolScheduler)
            .SelectMany(_ => Observable.FromAsync(ct => _settings.UpdateLauncherAsync(
                s => s with
                {
                    MaxParallelDownloads = MaxParallelDownloads,
                    DownloadSpeedLimit = IsSpeedLimited ? (long)(SpeedLimitMegabytes * BytesPerMegabyte) : 0,
                },
                ct)))
            .Subscribe(static _ => { }, static _ => { })
            .DisposeWith(disposables);

        Observable.FromAsync(MeasureCacheAsync)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(SetCacheSize, static _ => { })
            .DisposeWith(disposables);
    }

    public void Dispose() => _numericChanged.Dispose();

    private void SetCacheSize(long bytes)
    {
        _cacheBytes = bytes;
        this.RaisePropertyChanged(nameof(CacheSizeText));
    }

    private void ReadFrom(LauncherSettings settings)
    {
        _applying = true;
        try
        {
            SelectedLanguage =
                Languages.FirstOrDefault(l => string.Equals(l.Tag, settings.Language, StringComparison.OrdinalIgnoreCase))
                ?? Languages.FirstOrDefault();

            InstallRoot = settings.InstallRoot;
            MaxParallelDownloads = Math.Clamp(settings.MaxParallelDownloads, 1, 16);
            IsSpeedUnlimited = settings.DownloadSpeedLimit <= 0;

            if (settings.DownloadSpeedLimit > 0)
                SpeedLimitMegabytes = settings.DownloadSpeedLimit / (double)BytesPerMegabyte;

            CloseToTray = settings.CloseToTray;
            RunAtLogin = settings.RunAtLogin;
            AutoUpdateLauncher = settings.AutoUpdateLauncher;
            ImmersionMode = settings.ImmersionMode;
            ReduceMotion = settings.ReduceMotion;
            DynamicWallpaper = settings.DynamicWallpaper;
        }
        finally
        {
            _applying = false;
        }

        this.RaisePropertyChanged(nameof(EffectiveInstallRoot));
    }

    private void Persist(Func<LauncherSettings, LauncherSettings> mutate) =>
        _ = _settings.UpdateLauncherAsync(mutate);

    private async Task BrowseInstallRootAsync()
    {
        var picked = await _platform.PickFolderAsync(BrowseLabel, EffectiveInstallRoot).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(picked)) return;

        InstallRoot = picked;
        this.RaisePropertyChanged(nameof(EffectiveInstallRoot));
        Persist(s => s with { InstallRoot = picked });
    }

    private async Task ClearCacheAsync()
    {
        if (IsBusy) return;

        IsBusy = true;
        try
        {
            var size = await MeasureCacheAsync().ConfigureAwait(true);
            SetCacheSize(size);
            if (size <= 0) return;

            var confirmed = await Dialogs.ConfirmAsync(
                ClearCacheLabel,
                DestructiveMessage.Compose(
                    Tr("settings.common.clear_cache_warning"),
                    (CacheSizeLabel, Humanise.Bytes(size))),
                ClearCacheLabel,
                Tr("common.cancel"),
                destructive: true).ConfigureAwait(true);

            if (!confirmed) return;

            await _downloadCache.ClearAsync().ConfigureAwait(true);
            await _mediaCache.ClearAsync().ConfigureAwait(true);
            await _responseCache.ClearAsync().ConfigureAwait(true);
            SetCacheSize(await MeasureCacheAsync().ConfigureAwait(true));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<long> MeasureCacheAsync(CancellationToken cancellationToken = default)
    {
        var download = await _downloadCache.MeasureAsync(cancellationToken).ConfigureAwait(false);
        var media = await _mediaCache.MeasureAsync(cancellationToken).ConfigureAwait(false);
        var response = await _responseCache.MeasureAsync(cancellationToken).ConfigureAwait(false);
        return checked(download + media + response);
    }
}

internal static class DestructiveMessage
{
    public static string Compose(string lead, params (string Label, string? Value)[] facts)
    {
        var lines = new List<string>(facts.Length + 1) { lead };

        foreach (var (label, value) in facts)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            lines.Add($"{label.TrimEnd(':', '：')}: {value}");
        }

        return string.Join(Environment.NewLine + Environment.NewLine, lines);
    }
}
