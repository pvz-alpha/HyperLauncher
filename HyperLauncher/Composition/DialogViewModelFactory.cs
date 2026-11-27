using HyperLauncher.Integrations.Mcp;
using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Games;
using HyperLauncher.Services.Notifications;
using HyperLauncher.ViewModels.Dialogs.Accounts;
using HyperLauncher.ViewModels.Dialogs.Notifications;
using HyperLauncher.ViewModels.Dialogs.Settings;
using HyperLauncher.ViewModels.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Orchestration;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher.Composition;

internal sealed class DialogViewModelFactory(
    IServiceProvider services, IDialogService dialogs, ILocalizationService localization)
{
    public DialogViewModelBase Create(DialogRequest request, IDialogPlatform platform) => request switch
    {
        DialogRequest.LauncherSettings => new LauncherSettingsViewModel(
            dialogs, localization,
            Resolve<ISettingsService>(), Resolve<IDownloadCacheService>(), Resolve<MediaFileCache>(),
            Resolve<DiskResponseCache>(), Resolve<BootstrapContext>(), platform, Resolve<IRunAtLoginService>(),
            Resolve<IToastService>(), Resolve<GuiMcpServer>()),

        DialogRequest.GameSettings game => new GameSettingsViewModel(
            dialogs, localization,
            Resolve<ISettingsService>(), Resolve<IGameSelectionService>(), Resolve<IGameCatalogService>(),
            Resolve<IGameRegistry>(), Resolve<GameActionService>(), Resolve<PreDownloadService>(), Resolve<IToastService>(),
            Resolve<IChannelSwitchService>(), platform, Resolve<GameUninstallFlow>(),
            game.AppCode, game.Page),

        DialogRequest.PersonalCenter => new PersonalCenterViewModel(
            dialogs, localization,
            Resolve<IAccountService>(), Resolve<IContentService>(), Resolve<IGameSelectionService>(),
            Resolve<IToastService>(), platform, Resolve<ISettingsService>(), Resolve<CharacterBindingService>()),

        DialogRequest.Login login => CreateLogin(login, platform),

        DialogRequest.AccountRestricted restricted => new AccountRestrictionViewModel(
            dialogs, localization, Resolve<IAccountService>(), restricted.Restriction),

        DialogRequest.MessageCenter => new MessageCenterViewModel(
            dialogs, localization, Resolve<IContentService>(), Resolve<ContentLinkService>()),

        DialogRequest.Activity activity => new SingleEntViewModel(
            dialogs, localization, Resolve<IContentService>(), Resolve<IAccountService>(), platform, activity.Entry),

        DialogRequest.MicrocodeNotice => new MicrocodeNoticeViewModel(
            dialogs, localization,
            Resolve<IMicrocodeService>(), Resolve<IHardwareInfo>(), Resolve<ISettingsService>(), platform),
    };

    private LoginViewModel CreateLogin(DialogRequest.Login request, IDialogPlatform platform)
    {
        var accounts = Resolve<RegionalAccountService>();
        var region = request.Region ?? accounts.Region;
        return new LoginViewModel(dialogs, localization, accounts.ForRegion(region), Resolve<IToastService>(), platform, region);
    }

    private T Resolve<T>() where T : notnull => services.GetRequiredService<T>();
}
