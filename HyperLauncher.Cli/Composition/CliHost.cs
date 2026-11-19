using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Localization;
using HyperSDK.Orchestration;
using HyperSDK.Session;
using HyperSDK.Storage;
using HyperSDK.Platform;
using HyperSDK.Selection;
using HyperLauncher.Cli.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher.Cli.Composition;

internal static class CliHost
{
    public static ServiceProvider Build(BootstrapContext bootstrap)
    {
        var services = new ServiceCollection();
        services.AddSingleton(bootstrap);
        services.AddSingleton<ITelemetry>(sp => new FileTelemetry(sp.GetRequiredService<BootstrapContext>()));
        services.AddSingleton<ISettingsService>(sp => new SettingsService(sp.GetRequiredService<BootstrapContext>(), importOfficialOnFirstRun: true));
        services.AddSingleton<ILocalizationService>(sp => new LocalizationService(sp.GetRequiredService<ISettingsService>().Launcher.Language));
        services.AddSingleton(_ => LauncherHttpClientFactory.Create(LauncherApiOptions.Default));
        services.AddSingleton<DiskResponseCache>();
        services.AddSingleton<IResponseCache>(sp => sp.GetRequiredService<DiskResponseCache>());
        services.AddSingleton(sp => new LauncherApiClient(sp.GetRequiredService<HttpClient>(), LauncherApiOptions.Default, sp.GetRequiredService<IResponseCache>()));
        services.AddSingleton<ITokenStore, TokenStore>();
        services.AddKeyedSingleton(nameof(AccountService), (_, _) =>
            LauncherHttpClientFactory.Create(LauncherApiOptions.Default, allowAutoRedirect: false));
        services.AddSingleton<IAccountService, AccountService>();
        services.AddSingleton<IContentService, ContentService>();
        services.AddSingleton<IGameRegistry, GameRegistry>();
        services.AddSingleton<IGameInjectionService, WindowsGameInjectionService>();
        services.AddSingleton<IGameProcessLauncher, GameProcessLauncher>();
        services.AddSingleton<DownloadHost>(sp => { var host = new DownloadHost(); host.BindSettings(sp.GetRequiredService<ISettingsService>()); return host; });
        services.AddSingleton<IGameCatalogSource, OfficialGameCatalogSource>();
        services.AddSingleton<GameCatalogService>();
        services.AddSingleton<IGameCatalogService>(sp => sp.GetRequiredService<GameCatalogService>());
        services.AddSingleton<IGameStateSink>(sp => sp.GetRequiredService<GameCatalogService>());
        services.AddSingleton<IGameSelectionService>(sp => new GameSelectionService(
            sp.GetRequiredService<IGameCatalogService>(), sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<ITelemetry>()));
        services.AddSingleton<IGameContentResolver>(sp => new LiveGameContentResolver(
            sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<IGameCatalogService>(), sp.GetRequiredService<IGameRegistry>(),
            LauncherApiOptions.Default, bootstrap, sp.GetRequiredService<ITelemetry>()));
        services.AddSingleton<IIntegrityService, IntegrityService>();
        services.AddSingleton<IChannelSwitchService, ChannelSwitchService>();
        services.AddSingleton<GameActionService>();
        services.AddSingleton<IGameActionService>(sp => sp.GetRequiredService<GameActionService>());
        services.AddSingleton<PreDownloadService>();
        services.AddSingleton<IPreDownloadService>(sp => sp.GetRequiredService<PreDownloadService>());
        services.AddSingleton<CliOperationService>(sp => new CliOperationService(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IGameRegistry>(), sp.GetRequiredService<IGameCatalogService>(),
            sp.GetRequiredService<IGameSelectionService>(), sp.GetRequiredService<IGameProcessLauncher>(), sp.GetRequiredService<IIntegrityService>(),
            sp.GetRequiredService<IChannelSwitchService>(), sp.GetRequiredService<GameActionService>(), sp.GetRequiredService<PreDownloadService>()));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false });
    }
}
