using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Session;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher.Services.Accounts;

public sealed class RegionalAccountService(
    ISettingsService settings,
    AccountService china,
    [FromKeyedServices(LauncherRegion.Global)] AccountService global) : IAccountService
{
    public LauncherRegion Region => settings.Launcher.Publisher;

    public IAccountService Active => ForRegion(Region);
    public IAccountService ForRegion(LauncherRegion region) => region == LauncherRegion.Global ? global : china;

    private IObservable<IAccountService> Accounts => settings.LauncherChanged
        .Select(static value => value.Publisher)
        .DistinctUntilChanged()
        .Select(region => region == LauncherRegion.Global ? (IAccountService)global : china);

    public IObservable<UserInfo?> User => Accounts.Select(static account => account.User).SwitchTo();

    public IObservable<RxVoid> SessionExpired => Accounts.Select(static account => account.SessionExpired).SwitchTo();

    public IObservable<AccountRestriction> SessionRestricted => Accounts.Select(static account => account.SessionRestricted).SwitchTo();

    public UserInfo? CurrentUser => Active.CurrentUser;

    public Task RestoreAsync(CancellationToken cancellationToken = default) =>
        Task.WhenAll(china.RestoreAsync(cancellationToken), global.RestoreAsync(cancellationToken));

    public Task ValidateSessionAsync(CancellationToken cancellationToken = default) => Active.ValidateSessionAsync(cancellationToken);

    public Task<PhoneCodeResult> SendPhoneCodeAsync(string phone, AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default) => Active.SendPhoneCodeAsync(phone, verify, cancellationToken);

    public Task<UserInfo> SignInWithPasswordAsync(string phone, string password, AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default) => Active.SignInWithPasswordAsync(phone, password, verify, cancellationToken);

    public Task<UserInfo> SignInWithPhoneCodeAsync(string phone, string code, AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default) => Active.SignInWithPhoneCodeAsync(phone, code, verify, cancellationToken);

    public Task<ScanLoginTicket> CreateScanLoginAsync(CancellationToken cancellationToken = default) =>
        Active.CreateScanLoginAsync(cancellationToken);

    public Task<ScanLoginResult> PollScanLoginAsync(ScanLoginTicket ticket, CancellationToken cancellationToken = default) =>
        Active.PollScanLoginAsync(ticket, cancellationToken);

    public Task<Uri> CreateBrowserSignInLinkAsync(Uri destination, string language, CancellationToken cancellationToken = default) =>
        Active.CreateBrowserSignInLinkAsync(destination, language, cancellationToken);

    public Task<Uri?> CreateRecoveryLinkAsync(AccountRestriction restriction, string language, CancellationToken cancellationToken = default) =>
        Active.CreateRecoveryLinkAsync(restriction, language, cancellationToken);

    public Task SignOutAsync(CancellationToken cancellationToken = default) => Active.SignOutAsync(cancellationToken);
}
