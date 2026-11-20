using System.Globalization;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.ViewModels.Dialogs;

/// <summary>启动器全局设置、缓存统计和开机启动同步的对话框状态。</summary>
public sealed class LauncherSettingsViewModel : DialogViewModelBase
{
    private const long BytesPerMegabyte = 1024L * 1024L;

    private readonly ISettingsService _settings;
    private readonly IDownloadCacheService _downloadCache;
    private readonly MediaFileCache _mediaCache;
    private readonly DiskResponseCache _responseCache;
    private readonly BootstrapContext _bootstrap;
    private readonly IDialogPlatform _platform;
    private readonly IRunAtLoginService _runAtLoginService;
    private readonly IToastService _toasts;

    private bool _applying;

    private LocaleInfo? _selectedLanguage;
    private int _maxParallelDownloads = 8;
    private bool _speedLimited;
    private double _speedLimitMegabytes = 10;
    private bool _closeToTray;
    private bool _runAtLogin;
    private bool _immersionMode;
    private bool _reduceMotion;
    private bool _dynamicWallpaper = true;
    private long _cacheBytes = -1;
    public LauncherSettingsViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        ISettingsService settings,
        IDownloadCacheService downloadCache,
        MediaFileCache mediaCache,
        DiskResponseCache responseCache,
        BootstrapContext bootstrap,
        IDialogPlatform platform,
        IRunAtLoginService runAtLoginService,
        IToastService toasts)
        : base(dialogs, localization)
    {
        _settings = settings;
        _downloadCache = downloadCache;
        _mediaCache = mediaCache;
        _responseCache = responseCache;
        _bootstrap = bootstrap;
        _platform = platform;
        _runAtLoginService = runAtLoginService;
        _toasts = toasts;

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
            NullDialogPlatform.Instance,
            AppHost.GetForDesign<IRunAtLoginService>(),
            AppHost.GetForDesign<IToastService>())
    {
    }

    public override string Title => S["settings.common_setting"];

    public string LanguageLabel => S["settings.common.launguage_setting"];

    public string PublisherLabel => S["settings.common.publisher"];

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

    public IReadOnlyList<PublisherChoice> Publishers { get; } =
        [new(LauncherRegion.China, "Hypergryph"), new(LauncherRegion.Global, "GRYPHLINE")];

    public PublisherChoice? SelectedPublisher
    {
        get;
        set
        {
            if (value is null || field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);

            if (!_applying) Persist(s => s with { Publisher = value.Region });
        }
    }

    public string InstallRootLabel => S["gamepath.game_installation_path"];

    public string BrowseLabel => S["gamepath.select_installation_path"];

    public string OpenFolderLabel => S["gameresource.open_file_location"];

    public string? InstallRoot
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string EffectiveInstallRoot =>
        string.IsNullOrWhiteSpace(InstallRoot)
            ? InstallLocations.DefaultParentRoot
            : Path.GetFullPath(InstallRoot);

    public ReactiveCommand<RxVoid, RxVoid> BrowseInstallRoot { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenInstallRoot { get; }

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

            if (!_applying) PersistDownloadSettings();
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

            if (!_applying) PersistDownloadSettings();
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

            if (!_applying) PersistDownloadSettings();
        }
    }

    public string SpeedLimitText => Humanise.Rate(SpeedLimitMegabytes * BytesPerMegabyte);

    public string CloseBehaviourLabel => S["settings.common.close_setting"];

    public string MinimiseToTrayLabel => S["settings.common.minimize_system_tray"];

    public string ExitLabel => S["settings.common.exit_app"];

    public string RunAtLoginLabel => S["settings.common.auto_startup"];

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

            var previous = _runAtLogin;
            this.RaiseAndSetIfChanged(ref _runAtLogin, value);

            if (_applying) return;

            IsRunAtLoginBusy = true;
            _ = ApplyRunAtLoginAsync(previous, value);
        }
    }

    public bool IsRunAtLoginBusy
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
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

    public string CacheSizeText => _cacheBytes < 0 ? "—" : Humanise.Bytes(_cacheBytes);

    public bool IsBusy
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ReactiveCommand<RxVoid, RxVoid> ClearCache { get; }

    public string VersionLabel => S["about.launcher_version"];

    public string VersionValue => _bootstrap.LauncherVersion;

    public string AboutLabel => S["common.more"];

    public ReactiveCommand<RxVoid, RxVoid> ShowAbout { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        BrowseInstallRoot.ThrownExceptions,
        OpenInstallRoot.ThrownExceptions,
        ClearCache.ThrownExceptions,
        ShowAbout.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {

        _settings.LauncherChanged
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(ReadFrom)
            .DisposeWith(disposables);

        Signal.FromAsync(MeasureCacheAsync)
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(SetCacheSize, static _ => { })
            .DisposeWith(disposables);
    }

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
                ?? (Languages.Count > 0 ? Languages[0] : null);
            SelectedPublisher = Publishers.FirstOrDefault(choice => choice.Region == settings.Publisher) ?? Publishers[0];

            InstallRoot = settings.InstallRoot;
            MaxParallelDownloads = Math.Clamp(settings.MaxParallelDownloads, 1, 16);
            IsSpeedUnlimited = settings.DownloadSpeedLimit <= 0;

            if (settings.DownloadSpeedLimit > 0)
                SpeedLimitMegabytes = settings.DownloadSpeedLimit / (double)BytesPerMegabyte;

            CloseToTray = settings.CloseToTray;
            RunAtLogin = settings.RunAtLogin;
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

    private void PersistDownloadSettings() =>
        Persist(s => s with
        {
            MaxParallelDownloads = MaxParallelDownloads,
            DownloadSpeedLimit = IsSpeedLimited ? (long)(SpeedLimitMegabytes * BytesPerMegabyte) : 0,
        });

    private async Task ApplyRunAtLoginAsync(bool previous, bool value)
    {
        try
        {
            await _settings.UpdateLauncherAsync(s => s with { RunAtLogin = value }).ConfigureAwait(true);
            await _settings.FlushAsync().ConfigureAwait(true);
            _runAtLoginService.SetEnabled(value);
        }
        catch
        {
            try
            {
                _runAtLoginService.SetEnabled(previous);
            }
            catch
            {
                // 注册服务已经记录错误，继续恢复持久设置和界面状态。
            }

            try
            {
                await _settings.UpdateLauncherAsync(s => s with { RunAtLogin = previous }).ConfigureAwait(true);
                await _settings.FlushAsync().ConfigureAwait(true);
            }
            catch
            {
                // 设置服务保留脏状态，退出时仍会再次尝试写入。
            }

            _applying = true;
            try
            {
                this.RaiseAndSetIfChanged(ref _runAtLogin, previous, nameof(RunAtLogin));
            }
            finally
            {
                _applying = false;
            }

            _toasts.Show(Tr("settings.run_at_login_failed"), ToastKind.Error);
        }
        finally
        {
            IsRunAtLoginBusy = false;
        }
    }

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

public sealed record PublisherChoice(LauncherRegion Region, string DisplayName);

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
