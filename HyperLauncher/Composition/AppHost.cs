using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Fakes;
using HyperSDK.Games;
using HyperSDK.Localization;
using HyperSDK.Orchestration;
using HyperSDK.Platform;
using HyperSDK.Selection;
using HyperSDK.Session;
using HyperSDK.Storage;
using Microsoft.Extensions.DependencyInjection;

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

        services.AddSingleton(bootstrap);

        if (guard is not null) services.AddSingleton(guard);

        services.AddSingleton<ITelemetry>(sp =>
            new FileTelemetry(sp.GetRequiredService<BootstrapContext>()));
        services.AddSingleton<IHardwareInfo>(sp =>
            new HardwareInfo(sp.GetRequiredService<ITelemetry>()));
        services.AddSingleton<IMicrocodeService>(sp => new MicrocodeService(
            sp.GetRequiredService<BootstrapContext>(), sp.GetRequiredService<ITelemetry>()));
        services.AddSingleton<IShortcutService>(sp =>
            new ShortcutService(sp.GetRequiredService<ITelemetry>()));
        services.AddSingleton<IRunAtLoginService>(sp =>
            new WindowsRunAtLoginService(sp.GetRequiredService<ITelemetry>()));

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

        services.AddSingleton(sp =>
            new DiskResponseCache(sp.GetRequiredService<BootstrapContext>()));
        services.AddSingleton<IResponseCache>(sp => sp.GetRequiredService<DiskResponseCache>());
        services.AddSingleton(sp => new LauncherApiClient(
            sp.GetRequiredService<HttpClient>(),
            LauncherApiOptions.Default,
            sp.GetRequiredService<IResponseCache>()));

        services.AddSingleton<ITokenStore>(sp =>
            new TokenStore(sp.GetRequiredService<BootstrapContext>()));
        services.AddSingleton<IAccountService>(sp => new AccountService(
            sp.GetRequiredService<LauncherApiClient>(),
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<ITokenStore>(),
            sp.GetRequiredService<BootstrapContext>()));
        services.AddSingleton<IContentService>(sp =>
            new ContentService(sp.GetRequiredService<LauncherApiClient>()));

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

        services.AddSingleton<GameCatalogService>(sp => new GameCatalogService(
            sp.GetRequiredService<IGameRegistry>(),
            null,
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<BootstrapContext>()));
        services.AddSingleton<IGameCatalogService>(sp => sp.GetRequiredService<GameCatalogService>());
        services.AddSingleton<IGameStateSink>(sp => sp.GetRequiredService<GameCatalogService>());

        services.AddSingleton<IGameSelectionService>(sp => new GameSelectionService(
            sp.GetRequiredService<IGameCatalogService>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<ITelemetry>()));

        services.AddSingleton<IIntegrityService>(sp => new IntegrityService(
            sp.GetRequiredService<IGameRegistry>(),
            sp.GetRequiredService<DownloadHost>(),
            sp.GetRequiredService<IGameContentResolver>(),
            sp.GetRequiredService<IGameSelectionService>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<ITelemetry>(),
            sp.GetRequiredService<BootstrapContext>()));

        services.AddSingleton<GameActionService>(sp => new GameActionService(
            sp.GetRequiredService<IGameSelectionService>(),
            sp.GetRequiredService<IGameRegistry>(),
            sp.GetRequiredService<DownloadHost>(),
            sp.GetRequiredService<IGameContentResolver>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<ILocalizationService>(),
            sp.GetRequiredService<IAccountService>(),
            sp.GetRequiredService<IGameProcessLauncher>(),
            sp.GetRequiredService<IGameStateSink>(),
            sp.GetRequiredService<IIntegrityService>(),
            sp.GetRequiredService<ITelemetry>(),
            sp.GetRequiredService<BootstrapContext>()));
        services.AddSingleton<IGameActionService>(sp => sp.GetRequiredService<GameActionService>());

        services.AddSingleton<PreDownloadService>(sp => new PreDownloadService(
            sp.GetRequiredService<IGameSelectionService>(),
            sp.GetRequiredService<IGameRegistry>(),
            sp.GetRequiredService<DownloadHost>(),
            sp.GetRequiredService<IGameContentResolver>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<ILocalizationService>(),
            sp.GetRequiredService<IGameStateSink>(),
            sp.GetRequiredService<ITelemetry>(),
            sp.GetRequiredService<BootstrapContext>()));
        services.AddSingleton<IPreDownloadService>(sp => sp.GetRequiredService<PreDownloadService>());

        services.AddSingleton<IDownloadCacheService>(sp => new DownloadCacheService(
            sp.GetRequiredService<IGameRegistry>(),
            sp.GetRequiredService<IGameCatalogService>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<BootstrapContext>(),
            [sp.GetRequiredService<GameActionService>(), sp.GetRequiredService<PreDownloadService>()]));

        services.AddSingleton<Services.IToastService>(_ => new Services.ToastService());
        services.AddSingleton<Services.IDialogService>(_ => new Services.DialogService());
        services.AddSingleton<Services.INavigationService>(_ => new Services.NavigationService());

        _services = services.BuildServiceProvider();
        return _services;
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
