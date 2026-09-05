namespace HyperSDK.Games;

public sealed record KnownGame
{
    /// <summary>游戏的稳定内部键，当前与官方 appcode 相同。</summary>
    public required string Uuid { get; init; }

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
            Uuid = "GzD1CpaWgmSq1wew",
            AppCode = "GzD1CpaWgmSq1wew",
            LegacyId = "arknights",
            ProductName = "Arknights",
            OfficialFolderName = "Arknights Game",
        },
        new KnownGame
        {
            Uuid = "6LL0KJuqHBVz33WK",
            AppCode = "6LL0KJuqHBVz33WK",
            LegacyId = "endfield",
            ProductName = "Endfield",
            OfficialFolderName = "Endfield Game",
            SupportsRenderMode = true,
        },
        new KnownGame
        {
            Uuid = "Vp2jukCCSUGztqli",
            AppCode = "Vp2jukCCSUGztqli",
            LegacyId = "popucom",
            ProductName = "POPUCOM",
            OfficialFolderName = "POPUCOM Game",
        },
    ];

    public static KnownGame? ByUuid(string? uuid) =>
        uuid is null
            ? null
            : All.FirstOrDefault(g => string.Equals(g.AppCode, uuid, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(g.Uuid, uuid, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(g.LegacyId, uuid, StringComparison.OrdinalIgnoreCase));

    public static KnownGame? ByProductName(string? productName) =>
        productName is null
            ? null
            : All.FirstOrDefault(g => string.Equals(g.ProductName, productName, StringComparison.OrdinalIgnoreCase));

    public static KnownGame? ByAppCode(string? appCode) =>
        appCode is null
            ? null
            : All.FirstOrDefault(g => string.Equals(g.AppCode, appCode, StringComparison.OrdinalIgnoreCase));

    public static KnownGame? ByIdentifier(string? value) =>
        ByUuid(value) ?? ByAppCode(value) ?? ByProductName(value);

    public static bool SupportsRenderMode(string? identifier) =>
        ByIdentifier(identifier)?.SupportsRenderMode == true;
}
