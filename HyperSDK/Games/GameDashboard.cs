using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;

namespace HyperSDK.Games;

public static class GameDashboard
{
    public static bool IsSupported(string? appCode, GameTheme? theme) =>
        theme is GameTheme.Endfield or GameTheme.Arknights ||
        string.Equals(appCode, "GzD1CpaWgmSq1wew", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(appCode, "6LL0KJuqHBVz33WK", StringComparison.OrdinalIgnoreCase);

    public static GameRoleBinding? FindBinding(LauncherSettings launcher, UserInfo? user, string? appCode) =>
        launcher.Publisher == LauncherRegion.Global && user is { IsSignedIn: true } && appCode is not null
            ? launcher.GameRoleBindings.FirstOrDefault(binding =>
                binding.UserId == user.UserId && binding.AppCode == appCode)
            : null;

    public static GameAccount? ForRequest(GameRoleBinding? binding) =>
        binding is null ? null : new GameAccount { Uid = binding.Uid, RoleId = binding.RoleId };
}
