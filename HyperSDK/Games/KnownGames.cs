namespace HyperSDK.Games;

public sealed record KnownGame
{
    /// <summary>跨渠道稳定的官方 appcode。</summary>
    public required string AppCode { get; init; }

    public required string ProductName { get; init; }

    public required string OfficialFolderName { get; init; }

    /// <summary>早期开发版使用的显示 slug，仅供探测旧安装状态。</summary>
    public string? LegacyId { get; init; }

    public bool SupportsRenderMode { get; init; }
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
            OfficialFolderName = "Arknights Game",
        },
        new KnownGame
        {
            AppCode = "6LL0KJuqHBVz33WK",
            LegacyId = "endfield",
            ProductName = "Endfield",
            OfficialFolderName = "Endfield Game",
            SupportsRenderMode = true,
        },
        new KnownGame
        {
            AppCode = "Vp2jukCCSUGztqli",
            LegacyId = "popucom",
            ProductName = "POPUCOM",
            OfficialFolderName = "POPUCOM Game",
        },
    ];

    public static KnownGame? ByIdentifier(string? identifier) =>
        identifier is null
            ? null
            : All.FirstOrDefault(g => string.Equals(g.AppCode, identifier, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(g.LegacyId, identifier, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(g.ProductName, identifier, StringComparison.OrdinalIgnoreCase));

    public static KnownGame? ByProductName(string? productName) =>
        productName is null
            ? null
            : All.FirstOrDefault(g => string.Equals(g.ProductName, productName, StringComparison.OrdinalIgnoreCase));

    public static KnownGame? ByAppCode(string? appCode) =>
        appCode is null
            ? null
            : All.FirstOrDefault(g => string.Equals(g.AppCode, appCode, StringComparison.OrdinalIgnoreCase));

    public static bool SupportsRenderMode(string? identifier) =>
        ByIdentifier(identifier)?.SupportsRenderMode == true;
}
