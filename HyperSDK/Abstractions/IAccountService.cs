using HyperSDK.Api;
using HyperSDK.Models;

namespace HyperSDK.Abstractions;

public interface IAccountService
{

    IObservable<UserInfo?> User { get; }

    UserInfo? CurrentUser { get; }

    Task RestoreAsync(CancellationToken cancellationToken = default);

    Task<PhoneCodeResult> SendPhoneCodeAsync(
        string phone,
        CancellationToken cancellationToken = default);

    Task<UserInfo> SignInWithPasswordAsync(
        string phone,
        string password,
        CancellationToken cancellationToken = default);

    Task<UserInfo> SignInWithPhoneCodeAsync(
        string phone,
        string code,
        CancellationToken cancellationToken = default);

    Task SignOutAsync(CancellationToken cancellationToken = default);
}

public interface ITokenStore
{
    Task<string?> ReadAsync(CancellationToken cancellationToken = default);
    Task WriteAsync(string token, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

public interface IContentService
{

    IObservable<MainContent?> Content { get; }

    IObservable<ContentUpdate> Updates { get; }

    MainContent? CurrentContent { get; }

    ContentUpdate CurrentUpdate { get; }

    Task<MainContent?> LoadAsync(string appCode, CancellationToken cancellationToken = default);

    Task<GetKanbanResponse?> LoadDashboardAsync(
        string appCode,
        GameAccount? account = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GameAccount>> LoadGameAccountsAsync(
        string appCode,
        CancellationToken cancellationToken = default);
}

public readonly record struct ContentUpdate(string AppCode, MainContent? Content);
