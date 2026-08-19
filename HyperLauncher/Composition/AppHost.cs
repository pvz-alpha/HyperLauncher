using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Localization;
using HyperSDK.Orchestration;
using HyperSDK.Platform;
using HyperSDK.Selection;
using HyperSDK.Session;
using HyperSDK.Storage;
using Microsoft.Extensions.DependencyInjection;

using HyperLauncher.ViewModels;

namespace HyperLauncher.Composition;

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
        services.AddSingleton(bootstrap);

        if (guard is not null) services.AddSingleton(guard);


        services.AddSingleton<ITelemetry, FileTelemetry>();
        services.AddSingleton<IHardwareInfo, HardwareInfo>();
        services.AddSingleton<IMicrocodeService, MicrocodeService>();
        services.AddSingleton<IShortcutService, ShortcutService>();
        services.AddSingleton<IRunAtLoginService, WindowsRunAtLoginService>();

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
            LauncherApiOptions.Default,
            sp.GetRequiredService<IResponseCache>()));

        services.AddSingleton<ITokenStore, TokenStore>();
        services.AddSingleton<IAccountService, AccountService>();
        services.AddSingleton<IContentService, ContentService>();

        services.AddSingleton<IGameRegistry>(sp => new GameRegistry(
            sp.GetRequiredService<BootstrapContext>(),
            () => sp.GetRequiredService<IGameCatalogService>(),
            sp.GetRequiredService<ISettingsService>(),
            telemetry: sp.GetRequiredService<ITelemetry>()));

        services.AddSingleton<IGameProcessLauncher>(sp => new GameProcessLauncher(
            sp.GetRequiredService<BootstrapContext>(),
            sp.GetRequiredService<ISettingsService>(),
            localization: sp.GetRequiredService<ILocalizationService>(),
            telemetry: sp.GetRequiredService<ITelemetry>()));

        services.AddSingleton<DownloadHost>(sp =>
        {
            var host = new DownloadHost();
            host.BindSettings(sp.GetRequiredService<ISettingsService>());
            return host;
        });

        services.AddSingleton<IGameContentResolver>(sp => new LiveGameContentResolver(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<IGameCatalogService>(),
            sp.GetRequiredService<IGameRegistry>(),
            LauncherApiOptions.Default,
            sp.GetRequiredService<BootstrapContext>(),
            sp.GetRequiredService<ITelemetry>()));

        services.AddSingleton<GameCatalogService>();
        services.AddSingleton<IGameCatalogService>(sp => sp.GetRequiredService<GameCatalogService>());
        services.AddSingleton<IGameStateSink>(sp => sp.GetRequiredService<GameCatalogService>());

        services.AddSingleton<IGameSelectionService, GameSelectionService>();

        services.AddSingleton<IIntegrityService, IntegrityService>();

        services.AddSingleton<IChannelSwitchService, ChannelSwitchService>();

        services.AddSingleton<GameActionService>();
        services.AddSingleton<IGameActionService>(sp => sp.GetRequiredService<GameActionService>());

        services.AddSingleton<PreDownloadService>();
        services.AddSingleton<IPreDownloadService>(sp => sp.GetRequiredService<PreDownloadService>());

        services.AddSingleton<IDownloadCacheService>(sp => new DownloadCacheService(
            sp.GetRequiredService<IGameRegistry>(),
            sp.GetRequiredService<IGameCatalogService>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<BootstrapContext>(),
            [sp.GetRequiredService<GameActionService>(), sp.GetRequiredService<PreDownloadService>()]));

        services.AddSingleton<Services.IToastService, Services.ToastService>();
        services.AddSingleton<Services.IDialogService, Services.DialogService>();
        services.AddSingleton<Services.INavigationService, Services.NavigationService>();
    }

    private static void AddViewModels(IServiceCollection services)
    {
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<GameHomeViewModel>();
        services.AddSingleton<AllGamesViewModel>();
        services.AddSingleton<GameRailViewModel>();
        services.AddSingleton<NoticePanelViewModel>();
        services.AddSingleton<PrimaryActionViewModel>();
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
}
