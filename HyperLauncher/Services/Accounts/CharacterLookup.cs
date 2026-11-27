using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;

namespace HyperLauncher.Services.Accounts;

public sealed record BoundCharacter(string GameName, string Nickname, string Uid, string Server)
{
    public bool HasServer => !string.IsNullOrWhiteSpace(Server);

    public string Monogram => string.IsNullOrWhiteSpace(Nickname) ? "?" : Nickname[..1].ToUpperInvariant();
}

internal static class CharacterLookup
{
    public static async Task<(BoundCharacter? Character, bool RequestFailed)> LoadDefaultAsync(
        IContentService content, Game game, CancellationToken cancellationToken, GameAccount? selectedRole = null)
    {
        var dashboardTask = content.LoadDashboardAsync(game.AppCode, selectedRole, cancellationToken);
        var accountsTask = content.LoadGameAccountsAsync(game.AppCode, cancellationToken);
        await Task.WhenAll(dashboardTask, accountsTask).ConfigureAwait(false);

        var dashboard = await dashboardTask.ConfigureAwait(false);
        var accounts = await accountsTask.ConfigureAwait(false);
        return (BuildDefaultCharacter(game, dashboard, accounts ?? [], selectedRole), dashboard is null || accounts is null);
    }

    private static BoundCharacter? BuildDefaultCharacter(
        Game game,
        GetKanbanResponse? dashboard,
        IReadOnlyList<GameAccount> accounts,
        GameAccount? selectedRole)
    {
        string? uid = null;
        string? roleId = null;
        string? nickname = null;

        if (dashboard?.BeyondKanban is { } beyond)
        {
            uid = beyond.Uid;
            roleId = beyond.RoleId;
            nickname = beyond.Nickname;
        }
        else if (dashboard?.ArkKanban is { } arknights)
        {
            uid = arknights.Uid;
            roleId = arknights.RoleId;
            nickname = arknights.Nickname;
        }

        if (selectedRole is not null)
        {
            var matched = accounts.FirstOrDefault(account => account.Uid == selectedRole.Uid &&
                account.RoleId == selectedRole.RoleId);
            return matched?.Uid is { } matchedUid
                ? new BoundCharacter(GameName(game), FirstNonEmpty(matched.Nickname, matchedUid)!, matchedUid,
                    matched.ServerName ?? "")
                : null;
        }

        var account = FindAccount(accounts, uid, roleId);
        if (account is null && string.IsNullOrWhiteSpace(uid) && accounts.Count > 0)
            account = accounts[0];
        uid = FirstNonEmpty(uid, account?.Uid);
        nickname = FirstNonEmpty(nickname, account?.Nickname, uid);
        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(nickname)) return null;

        return new BoundCharacter(
            GameName(game),
            nickname,
            uid,
            account?.ServerName ?? string.Empty);
    }

    private static GameAccount? FindAccount(
        IReadOnlyList<GameAccount> accounts,
        string? uid,
        string? roleId)
    {
        if (string.IsNullOrWhiteSpace(uid) && string.IsNullOrWhiteSpace(roleId)) return null;

        return accounts.FirstOrDefault(account =>
                   !string.IsNullOrWhiteSpace(uid) &&
                   string.Equals(account.Uid, uid, StringComparison.Ordinal) &&
                   (string.IsNullOrWhiteSpace(roleId) ||
                    string.Equals(account.RoleId, roleId, StringComparison.Ordinal)))
               ?? accounts.FirstOrDefault(account =>
                   !string.IsNullOrWhiteSpace(uid) &&
                   string.Equals(account.Uid, uid, StringComparison.Ordinal));
    }

    private static string GameName(Game game) =>
        FirstNonEmpty(game.DisplayName, game.GameName, game.AppCode) ?? string.Empty;

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
