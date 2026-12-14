using HyperLauncher.Integrations.Mcp;
using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Games;
using HyperLauncher.Services.Notifications;
using HyperLauncher.Services.Shell;
using HyperLauncher.ViewModels.Games;
using HyperLauncher.ViewModels.Home;
using HyperLauncher.ViewModels.Shell;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Localization;
using HyperSDK.Mcp;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Platform;
using HyperSDK.Selection;
using HyperSDK.Session;
using HyperSDK.Storage;
using Microsoft.Extensions.DependencyInjection;


namespace HyperLauncher.Composition;

/// <summary>
/// 进程唯一的组合根。运行时只在应用初始化阶段构建一次；视图仅解析 ViewModel，具体服务注册集中在此处以保持 AOT 可审计。
/// </summary>
public static class AppHost
{
    private static IServiceProvider? _services;

    public static IServiceProvider Services =>
        _services ?? throw new InvalidOperationException(
            "AppHost.Build() has not run yet. It is called from App.OnFrameworkInitializationCompleted.");

    public static bool IsBuilt => _services is not null;

    public static IServiceProvider Build(BootstrapContext bootstrap, ISingleInstanceGuard? guard = null)
    {
        var services = new ServiceCollection();
        AddServices(services, bootstrap, guard);
        AddViewModels(services);
        _services = services.BuildServiceProvider();
        return _services;
    }

    private static void AddServices(
        IServiceCollection services,
        BootstrapContext bootstrap,
        ISingleInstanceGuard? guard)
    {
        // 工厂注册只用于需要运行时配置、共享实例或初始化副作用的服务；普通服务保持泛型注册供 AOT 生成构造代码。
        services.AddSingleton(bootstrap);

        if (guard is not null) services.AddSingleton(guard);


        services.AddSingleton<ITelemetry, FileTelemetry>();
        services.AddSingleton<IHardwareInfo, HardwareInfo>();
        services.AddSingleton<LauncherHardwareRulesClient>();
        services.AddSingleton<IMicrocodeService, MicrocodeService>();
        services.AddSingleton<IShortcutService, ShortcutService>();
        services.AddSingleton<IRunAtLoginService, WindowsRunAtLoginService>();
        services.AddSingleton<NativeGameIconService>(sp => new NativeGameIconService(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<BootstrapContext>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<ITelemetry>()));
        services.AddSingleton<INativeGameIconService>(sp => sp.GetRequiredService<NativeGameIconService>());

        services.AddSingleton<ISettingsService>(sp => new SettingsService(
            sp.GetRequiredService<BootstrapContext>(), importOfficialOnFirstRun: true));

        services.AddSingleton<ILocalizationService>(sp =>
            new LocalizationService(sp.GetRequiredService<ISettingsService>().Launcher.Language));

        services.AddSingleton(_ => LauncherHttpClientFactory.Create(LauncherApiOptions.Default));

        services.AddSingleton(sp =>
        {
            var mediaHttp = LauncherHttpClientFactory.Create(LauncherApiOptions.Default);
            mediaHttp.Timeout = Timeout.InfiniteTimeSpan;
            return new MediaFileCache(
                mediaHttp,
                sp.GetRequiredService<BootstrapContext>(),
                disposeHttpClient: true);
        });

        services.AddSingleton<DiskResponseCache>();
        services.AddSingleton<IResponseCache>(sp => sp.GetRequiredService<DiskResponseCache>());
        services.AddSingleton(sp => new LauncherApiClient(
            sp.GetRequiredService<HttpClient>(),
            LauncherApiOptions.ForRegion(bootstrap.Region) with { DeviceId = bootstrap.DeviceId, SubChannel = bootstrap.SubChannel },
            sp.GetRequiredService<IResponseCache>()));

        services.AddKeyedSingleton(LauncherRegion.Global, (sp, _) => new LauncherApiClient(
            sp.GetRequiredService<HttpClient>(),
            LauncherApiOptions.ForRegion(LauncherRegion.Global) with { DeviceId = bootstrap.DeviceId },
            sp.GetRequiredService<IResponseCache>()));

        services.AddSingleton<IVideoDegradationPolicyService>(sp => new VideoDegradationPolicyService(
            sp.GetRequiredService<BootstrapContext>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<LauncherApiClient>(),
            sp.GetRequiredKeyedService<LauncherApiClient>(LauncherRegion.Global),
            sp.GetRequiredService<ITelemetry>()));
        services.AddSingleton<IProcessPerformanceMonitor>(sp => new ProcessPerformanceMonitor(
            sp.GetRequiredService<ITelemetry>()));

        services.AddSingleton<ITokenStore, TokenStore>();
        services.AddKeyedSingleton(nameof(AccountService), (_, _) =>
            LauncherHttpClientFactory.Create(LauncherApiOptions.Default, allowAutoRedirect: false));
        services.AddSingleton<AccountService>();
        services.AddKeyedSingleton(LauncherRegion.Global, (sp, _) =>
        {
            var global = bootstrap with
            {
                Region = LauncherRegion.Global,
                AppCode = GameChannel.Gryphline.LauncherAppCode,
                SubChannel = GameChannel.Gryphline.SubChannel,
            };
            return new AccountService(
                sp.GetRequiredKeyedService<LauncherApiClient>(LauncherRegion.Global),
                sp.GetRequiredKeyedService<HttpClient>(nameof(AccountService)),
                new TokenStore(global), global);
        });
        services.AddSingleton<RegionalAccountService>();
        services.AddSingleton<IAccountService>(sp => sp.GetRequiredService<RegionalAccountService>());
        services.AddSingleton<ContentLinkService>();
        services.AddSingleton<CharacterBindingService>();
        services.AddSingleton<GameUninstallSurveyService>();
        services.AddSingleton<GameUninstallFlow>();
        services.AddSingleton<LauncherProtocolGate>();
        services.AddSingleton<IContentService>(sp => new ContentService(
            sp.GetRequiredService<LauncherApiClient>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredKeyedService<LauncherApiClient>(LauncherRegion.Global)));
        services.AddSingleton<IGameRegistry, GameRegistry>();
        services.AddSingleton<IGameInjectionService, WindowsGameInjectionService>();
        services.AddSingleton<IGameProcessLauncher>(sp => new GameProcessLauncher(
            sp.GetRequiredService<BootstrapContext>(), sp.GetRequiredService<ISettingsService>(),
            localization: sp.GetRequiredService<ILocalizationService>(), telemetry: sp.GetRequiredService<ITelemetry>(),
            injection: sp.GetRequiredService<IGameInjectionService>(), writeLauncherMetadata: true));

        services.AddSingleton<DownloadHost>(sp =>
        {
            var host = new DownloadHost(new OrchestrationOptions
            {
                ScheduleGameDownloads = true,
                KeepSystemAwakeDuringGameTasks = true,
                Installer = new InstallerOptions { PatchConcurrency = Math.Min(4, Environment.ProcessorCount) },
            });
            host.BindSettings(sp.GetRequiredService<ISettingsService>());
            return host;
        });

        services.AddSingleton(sp => new LiveGameContentResolver(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<IGameCatalogService>(),
            sp.GetRequiredService<IGameRegistry>(),
            LauncherApiOptions.Default,
            sp.GetRequiredService<BootstrapContext>(),
            sp.GetRequiredService<ITelemetry>(),
            sp.GetRequiredService<ISettingsService>()));
        services.AddSingleton<IGameContentResolver>(sp => sp.GetRequiredService<LiveGameContentResolver>());

        services.AddSingleton<IGameCatalogSource>(sp => new OfficialGameCatalogSource(
            sp.GetRequiredService<LauncherApiClient>(), bootstrap, sp.GetRequiredService<IGameRegistry>(),
            sp.GetRequiredKeyedService<LauncherApiClient>(LauncherRegion.Global), sp.GetRequiredService<ISettingsService>()));
        services.AddSingleton<GameCatalogService>();
        services.AddSingleton<IGameCatalogService>(sp => sp.GetRequiredService<GameCatalogService>());
        services.AddSingleton<IGameStateSink>(sp => sp.GetRequiredService<GameCatalogService>());

        services.AddSingleton<IGameSelectionService, GameSelectionService>();

        services.AddSingleton<IIntegrityService, IntegrityService>();

        services.AddSingleton<IChannelSwitchService, ChannelSwitchService>();

        services.AddSingleton<IPatchApplier, NativeHdiffPatchApplier>();
        services.AddSingleton<GameActionService>();
        services.AddSingleton<IGameActionService>(sp => sp.GetRequiredService<GameActionService>());
        services.AddSingleton<GameIntegrityFlow>();
        services.AddSingleton<GamePrimaryActionFlow>();
        services.AddSingleton<GamePurchaseGate>();
        services.AddSingleton<EndfieldDriverAdvisory>();

        services.AddSingleton<PreDownloadService>();
        services.AddSingleton<IPreDownloadService>(sp => sp.GetRequiredService<PreDownloadService>());

        services.AddSingleton<IDownloadCacheService>(sp => new DownloadCacheService(
            sp.GetRequiredService<IGameRegistry>(),
            sp.GetRequiredService<IGameCatalogService>(),
            sp.GetRequiredService<ISettingsService>(),
            [sp.GetRequiredService<GameActionService>(), sp.GetRequiredService<PreDownloadService>()]));

        services.AddSingleton<IToastService, ToastService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<RunningGameGuard>();
        services.AddSingleton<LauncherShortcutService>();
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<GameMcpStateReader>();
        services.AddSingleton<GameMcpToolset>();
        services.AddSingleton<GuiMcpOperations>();
        services.AddSingleton<GuiMcpPresentationTools>();
        services.AddSingleton(sp => new AccountMcpTools(bootstrap, sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<RegionalAccountService>().ForRegion, sp.GetRequiredService<IGameCatalogService>(),
            sp.GetRequiredService<IContentService>()));
        services.AddSingleton<GuiMcpAccountTools>();
        services.AddSingleton<GuiMcpCharacterTools>();
        services.AddSingleton<SettingsMcpTools>();
        services.AddSingleton<GuiMcpSettingsTools>();
        services.AddSingleton<GuiMcpServer>();
    }

    private static void AddViewModels(IServiceCollection services)
    {
        // ViewModel 与业务服务分组注册，避免 ViewModel 成为业务层的服务定位入口。
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<GameHomeViewModel>();
        services.AddSingleton<AllGamesViewModel>();
        services.AddSingleton<GameRailViewModel>();
        services.AddSingleton<BannerCarouselViewModel>();
        services.AddSingleton<NoticePanelViewModel>();
        services.AddSingleton<PrimaryActionViewModel>();
        services.AddSingleton<DialogViewModelFactory>();
    }

    public static T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public static void Shutdown()
    {
        if (_services is IDisposable disposable) disposable.Dispose();
        _services = null;
    }

    public static T GetForDesign<T>() where T : notnull
    {
        if (!IsBuilt) Build(LauncherBootstrap.Create());
        return Services.GetRequiredService<T>();
    }

    internal static IServiceProvider DesignBuild()
    {
        if (!IsBuilt) Build(LauncherBootstrap.Create());
        return Services;
    }
}
