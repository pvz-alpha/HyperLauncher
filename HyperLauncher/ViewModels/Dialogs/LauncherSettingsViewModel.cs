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
    private const int BytesPerKilobyte = 1024;
    private const int MinimumSpeedLimitKilobytes = 100;
    private const int MaximumSpeedLimitKilobytes = 20480;
    private const long DefaultSpeedLimitBytes = 4096L * BytesPerKilobyte;

    private readonly ISettingsService _settings;
    private readonly IDownloadCacheService _downloadCache;
    private readonly MediaFileCache _mediaCache;
    private readonly DiskResponseCache _responseCache;
    private readonly IDialogPlatform _platform;
    private readonly IRunAtLoginService _runAtLoginService;
    private readonly IToastService _toasts;

    private bool _applying;

    private LocaleInfo? _selectedLanguage;
    private int _maxParallelDownloads = 8;
    private bool _speedLimited;
    private long _speedLimitBytes = DefaultSpeedLimitBytes;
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
        _platform = platform;
        _runAtLoginService = runAtLoginService;
        _toasts = toasts;
        About = new AboutViewModel(dialogs, localization, bootstrap, platform);

        Languages = localization.Available;
        ReadFrom(settings.Launcher);

        BrowseInstallRoot = ReactiveCommand.CreateFromTask(BrowseInstallRootAsync);
        OpenInstallRoot = ReactiveCommand.Create(() => _platform.OpenFolder(EffectiveInstallRoot));
        ClearCache = ReactiveCommand.CreateFromTask(ClearCacheAsync);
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

    public override string Title => S["header.settings"];

    public AboutViewModel About { get; }

    public string LanguageLabel => S["settings.common.launguage_setting"];

    public string PublisherLabel => S["settings.common.publisher"];

    public string AuditModeLabel => S["settings.common.audit_mode"];

    public string DownloadHeader => S["settings.common.download_setting"];

    public string StartupHeader => S["settings.common.startup_setting"];

    public string AppearanceHeader => S["settings.common.appearance_setting"];

    public string StorageHeader => S["settings.common.storage_setting"];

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

    public bool AuditMode
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);

            if (!_applying) Persist(s => s with { AuditMode = value });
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

    public string SpeedLimitRange =>
        $"{S["settings.download.speed_limit_unit"]} ({MinimumSpeedLimitKilobytes}~{MaximumSpeedLimitKilobytes})";

    public int MaxParallelDownloads
    {
        get => _maxParallelDownloads;
        set
        {
            if (_maxParallelDownloads == value) return;
            this.RaiseAndSetIfChanged(ref _maxParallelDownloads, value);
            this.RaisePropertyChanged(nameof(ConcurrencyValue));
            this.RaisePropertyChanged(nameof(ConcurrencyText));

            if (!_applying) Persist(s => s with { MaxParallelDownloads = value });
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
            if (value) IsSpeedLimited = false;
        }
    }

    public bool IsSpeedLimited
    {
        get => _speedLimited;
        set
        {
            if (_speedLimited == value) return;

            this.RaiseAndSetIfChanged(ref _speedLimited, value);
            this.RaisePropertyChanged(nameof(IsSpeedUnlimited));
            if (_applying) return;

            var speed = _speedLimitBytes;
            Persist(s => s with
            {
                DownloadSpeedLimit = value ? speed : 0,
                LastDownloadSpeedLimit = value ? 0 : speed,
            });
        }
    }

    public string SpeedLimitText => (_speedLimitBytes / BytesPerKilobyte).ToString(CultureInfo.InvariantCulture);

    internal void CommitSpeedLimit(string? text)
    {
        if (!IsSpeedLimited || string.Equals(text, SpeedLimitText, StringComparison.Ordinal)) return;

        _ = long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kilobytes);
        var speed = Math.Clamp(kilobytes, MinimumSpeedLimitKilobytes, MaximumSpeedLimitKilobytes) * BytesPerKilobyte;
        if (_speedLimitBytes == speed) return;

        SetSpeedLimitBytes(speed);
        Persist(s => s with { DownloadSpeedLimit = speed });
    }

    private void SetSpeedLimitBytes(long speed)
    {
        if (_speedLimitBytes == speed) return;
        _speedLimitBytes = speed;
        this.RaisePropertyChanged(nameof(SpeedLimitText));
    }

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

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        BrowseInstallRoot.ThrownExceptions,
        OpenInstallRoot.ThrownExceptions,
        ClearCache.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        About.Activator.Activate().DisposeWith(disposables);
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
            AuditMode = settings.AuditMode;

            InstallRoot = settings.InstallRoot;
            MaxParallelDownloads = Math.Clamp(settings.MaxParallelDownloads, 1, 16);
            var speed = settings.DownloadSpeedLimit > 0 ? settings.DownloadSpeedLimit : settings.LastDownloadSpeedLimit;
            SetSpeedLimitBytes(speed > 0 ? speed : DefaultSpeedLimitBytes);
            IsSpeedLimited = settings.DownloadSpeedLimit > 0;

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
