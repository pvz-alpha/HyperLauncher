using System.Globalization;
using HyperLauncher.Integrations.Mcp;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Notifications;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.ViewModels.Dialogs.Settings;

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
    private readonly GuiMcpServer _mcp;
    private McpListenerStatus _mcpStatus;
    private int _savedMcpPort;
    private string? _savedMcpToken;

    private bool _applying;

    private int _maxParallelDownloads = 8;
    private bool _speedLimited;
    private long _speedLimitBytes = DefaultSpeedLimitBytes;
    private bool _closeToTray;
    private bool _runAtLogin;
    private long _cacheBytes = -1;
    internal LauncherSettingsViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        ISettingsService settings,
        IDownloadCacheService downloadCache,
        MediaFileCache mediaCache,
        DiskResponseCache responseCache,
        BootstrapContext bootstrap,
        IDialogPlatform platform,
        IRunAtLoginService runAtLoginService,
        IToastService toasts,
        GuiMcpServer mcp)
        : base(dialogs, localization)
    {
        _settings = settings;
        _downloadCache = downloadCache;
        _mediaCache = mediaCache;
        _responseCache = responseCache;
        _platform = platform;
        _runAtLoginService = runAtLoginService;
        _toasts = toasts;
        _mcp = mcp;
        About = new AboutViewModel(dialogs, localization, bootstrap, platform);

        Languages = localization.Available;
        ReadFrom(settings.Launcher);

        BrowseInstallRoot = ReactiveCommand.CreateFromTask(BrowseInstallRootAsync);
        OpenInstallRoot = ReactiveCommand.Create(() => _platform.OpenFolder(EffectiveInstallRoot));
        ClearCache = ReactiveCommand.CreateFromTask(ClearCacheAsync);
        CopyMcpConfiguration = ReactiveCommand.CreateFromTask(CopyMcpConfigurationAsync);
        ApplyMcpConfiguration = ReactiveCommand.CreateFromTask(ApplyMcpConfigurationAsync);
        ViewMcpTools = ReactiveCommand.CreateFromTask(ViewMcpToolsAsync);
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
            AppHost.GetForDesign<IToastService>(),
            AppHost.GetForDesign<GuiMcpServer>())
    {
    }

    public override string Title => S["header.settings"];

    public AboutViewModel About { get; }

    public string LanguageLabel => S["settings.common.launguage_setting"];

    public string PublisherLabel => S["settings.common.publisher"];

    public string AuditModeLabel => S["settings.common.audit_mode"];

    public string DownloadHeader => S["settings.common.download_setting"];

    public string StartupHeader => S["settings.common.startup_setting"];

    public string PageDisplayTabHeader => S["settings.page_display"];

    public string BackgroundHeader => S["settings.page_display.background_setting"];

    public string AppearanceHeader => S["settings.common.appearance_setting"];

    public string StorageHeader => S["settings.common.storage_setting"];

    public IReadOnlyList<LocaleInfo> Languages { get; }

    public LocaleInfo? SelectedLanguage
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            this.RaiseAndSetIfChanged(ref field, value);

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

    public string DynamicBackgroundLabel => S["settings.page_display.dynamic_background"];

    public string DynamicBackgroundHint => S["settings.page_display.dynamic_background_hint"];

    public string ImmersionLabel => S["settings.common.immersion_mode"];

    public string ImmersionHint => S["settings.common.immersion_mode_hint"];

    public string ReduceMotionLabel => S["settings.common.reduce_motion"];

    public string ReduceMotionHint => S["settings.common.reduce_motion_hint"];

    public bool DynamicBackgroundEnabled
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);

            if (!_applying)
            {
                Persist(s => s with
                {
                    DynamicBackgroundStartupState = value
                        ? DynamicBackgroundStartupState.Opened
                        : DynamicBackgroundStartupState.Closed,
                });
            }
        }
    } = true;

    public bool ImmersionMode
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);

            if (!_applying) Persist(s => s with { ImmersionMode = value });
        }
    }

    public bool ReduceMotion
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);

            if (!_applying) Persist(s => s with { ReduceMotion = value });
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

    public string McpLabel => S["settings.mcp.title"];
    public string McpCopyLabel => S["settings.mcp.copy"];
    public string McpToolsLabel => S["settings.mcp.view_tools"];
    public string McpPortLabel => S["settings.mcp.port"];
    public string McpTokenLabel => S["settings.mcp.token"];
    public string McpTokenPlaceholder => S["settings.mcp.token_placeholder"];
    public string McpApplyLabel => S["settings.mcp.apply"];
    public string McpStatus => _mcpStatus.State switch
    {
        McpListenerState.Starting => S["settings.mcp.starting"],
        McpListenerState.Listening => Localization.Format("settings.mcp.listening", _mcpStatus.Port),
        McpListenerState.Failed => S["settings.mcp.failed"],
        _ => S["settings.mcp.description"],
    };

    public bool McpEnabled
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanCopyMcpConfiguration));
            if (!_applying) Persist(settings => settings with { McpEnabled = value });
        }
    }

    public string? McpPortText
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseMcpConfigurationChanged();
        }
    }

    public string? McpTokenText
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseMcpConfigurationChanged();
        }
    }

    public bool HasMcpConfigurationChanges =>
        McpPortText != _savedMcpPort.ToString(CultureInfo.InvariantCulture) ||
        (McpTokenText ?? "") != (_savedMcpToken ?? "");

    public bool CanCopyMcpConfiguration =>
        McpEnabled && _mcpStatus.State == McpListenerState.Listening && !HasMcpConfigurationChanges;

    public ReactiveCommand<RxVoid, RxVoid> CopyMcpConfiguration { get; }
    public ReactiveCommand<RxVoid, RxVoid> ApplyMcpConfiguration { get; }
    public ReactiveCommand<RxVoid, RxVoid> ViewMcpTools { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        BrowseInstallRoot.ThrownExceptions,
        OpenInstallRoot.ThrownExceptions,
        ClearCache.ThrownExceptions,
        CopyMcpConfiguration.ThrownExceptions,
        ApplyMcpConfiguration.ThrownExceptions,
        ViewMcpTools.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        About.Activator.Activate().DisposeWith(disposables);
        _settings.LauncherChanged
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(ReadFrom)
            .DisposeWith(disposables);
        _mcp.State
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(state =>
            {
                _mcpStatus = state;
                this.RaisePropertyChanged(nameof(McpStatus));
                this.RaisePropertyChanged(nameof(CanCopyMcpConfiguration));
            })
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
            McpEnabled = settings.McpEnabled;
            ReadMcpConfiguration(settings);

            InstallRoot = settings.InstallRoot;
            MaxParallelDownloads = Math.Clamp(settings.MaxParallelDownloads, 1, 16);
            var speed = settings.DownloadSpeedLimit > 0 ? settings.DownloadSpeedLimit : settings.LastDownloadSpeedLimit;
            SetSpeedLimitBytes(speed > 0 ? speed : DefaultSpeedLimitBytes);
            IsSpeedLimited = settings.DownloadSpeedLimit > 0;

            CloseToTray = settings.CloseToTray;
            RunAtLogin = settings.RunAtLogin;
            DynamicBackgroundEnabled = settings.DynamicBackgroundEnabled;
            ImmersionMode = settings.ImmersionMode;
            ReduceMotion = settings.ReduceMotion;
        }
        finally
        {
            _applying = false;
        }

        this.RaisePropertyChanged(nameof(EffectiveInstallRoot));
    }

    private void Persist(Func<LauncherSettings, LauncherSettings> mutate) =>
        _ = _settings.UpdateLauncherAsync(mutate);

    private void ReadMcpConfiguration(LauncherSettings settings)
    {
        var port = GuiMcpServer.NormalizePort(settings.McpPort);
        if (_savedMcpPort != port)
        {
            _savedMcpPort = port;
            McpPortText = port.ToString(CultureInfo.InvariantCulture);
        }
        if (_savedMcpToken != settings.McpToken)
        {
            _savedMcpToken = settings.McpToken;
            McpTokenText = settings.McpToken;
        }
    }

    private void RaiseMcpConfigurationChanged()
    {
        this.RaisePropertyChanged(nameof(HasMcpConfigurationChanges));
        this.RaisePropertyChanged(nameof(CanCopyMcpConfiguration));
    }

    private async Task ApplyMcpConfigurationAsync()
    {
        if (!int.TryParse(McpPortText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            !GuiMcpServer.IsValidPort(port))
        {
            _toasts.Show(Tr("settings.mcp.invalid_port"), ToastKind.Warning);
            return;
        }

        var token = string.IsNullOrEmpty(McpTokenText) ? GuiMcpServer.CreateToken() : McpTokenText;
        if (!GuiMcpServer.IsValidToken(token))
        {
            _toasts.Show(Tr("settings.mcp.invalid_token"), ToastKind.Warning);
            return;
        }

        McpPortText = port.ToString(CultureInfo.InvariantCulture);
        McpTokenText = token;
        await _settings.UpdateLauncherAsync(value => value with { McpPort = port, McpToken = token });
        await _settings.FlushAsync();
    }

    private async Task CopyMcpConfigurationAsync()
    {
        if (_mcp.GetClientConfiguration() is not { } configuration) return;
        await _platform.CopyToClipboardAsync(configuration);
        _toasts.Show(Tr("settings.mcp.copied"), ToastKind.Success);
    }

    private async Task ViewMcpToolsAsync()
    {
        // 工具名称来自监听器的注册列表，协议说明作为界面资源缺失时的后备文本。
        IReadOnlyList<McpToolItem> tools =
        [
            .. _mcp.CreateTools()
                .Select(static tool => new McpToolItem(tool.ProtocolTool.Name, tool.ProtocolTool.Description))
                .OrderBy(static item => item.Name, StringComparer.Ordinal),
        ];

        await Dialogs.ConfirmAsync(new ConfirmRequest(
            Title: Tr(McpToolsDetail.TitleKey),
            Message: "",
            Detail: new McpToolsDetail(tools),
            ShowCancel: false)).ConfigureAwait(true);
    }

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
