using HyperSDK.Models;

namespace HyperSDK.Games;

public sealed record KnownGame
{
    /// <summary>跨渠道稳定的官方 appcode。</summary>
    public required string AppCode { get; init; }
    public string? GlobalAppCode { get; init; }

    public required string ProductName { get; init; }

    public required string DefaultInstallFolderName { get; init; }
    public required string OfficialFolderName { get; init; }

    /// <summary>早期开发版使用的显示 slug，仅供探测旧安装状态。</summary>
    public string? LegacyId { get; init; }

    public bool SupportsRenderMode { get; init; }

    public bool SupportsDeepProfiler { get; init; }

    public bool SupportsGamesExeLaunch { get; init; }
}

public static class KnownGames
{
    public static IReadOnlyList<KnownGame> All { get; } =
    [
        new KnownGame
        {
            AppCode = "GzD1CpaWgmSq1wew",
            LegacyId = "arknights",
            ProductName = "Arknights",
            DefaultInstallFolderName = "Arknights",
            OfficialFolderName = "Arknights Game",
        },
        new KnownGame
        {
            AppCode = "6LL0KJuqHBVz33WK",
            GlobalAppCode = "YDUTE5gscDZ229CW",
            LegacyId = "endfield",
            ProductName = "Endfield",
            DefaultInstallFolderName = "Arknights Endfield",
            OfficialFolderName = "Endfield Game",
            SupportsRenderMode = true,
            SupportsDeepProfiler = true,
            SupportsGamesExeLaunch = true,
        },
        new KnownGame
        {
            AppCode = "Vp2jukCCSUGztqli",
            LegacyId = "popucom",
            ProductName = "POPUCOM",
            DefaultInstallFolderName = "POPUCOM",
            OfficialFolderName = "POPUCOM Game",
        },
    ];

    public static KnownGame? ByIdentifier(string? identifier) =>
        identifier is null
            ? null
            : ByAppCode(identifier) ?? All.FirstOrDefault(g =>
                                      string.Equals(g.LegacyId, identifier, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(g.ProductName, identifier, StringComparison.OrdinalIgnoreCase));

    public static KnownGame? ByProductName(string? productName) =>
        productName is null
            ? null
            : All.FirstOrDefault(g => string.Equals(g.ProductName, productName, StringComparison.OrdinalIgnoreCase));

    public static KnownGame? ByAppCode(string? appCode) =>
        appCode is null
            ? null
            : All.FirstOrDefault(g => string.Equals(g.AppCode, appCode, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(g.GlobalAppCode, appCode, StringComparison.OrdinalIgnoreCase));

    public static string? PublisherAppCode(string appCode, LauncherRegion publisher) => publisher == LauncherRegion.Global
        ? ByAppCode(appCode)?.GlobalAppCode
        : ByAppCode(appCode)?.AppCode ?? appCode;

    public static bool SupportsRenderMode(string? identifier) =>
        ByIdentifier(identifier)?.SupportsRenderMode == true;
}
