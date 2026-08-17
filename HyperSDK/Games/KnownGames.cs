namespace HyperSDK.Games;

public sealed record KnownGame
{
    public required string Uuid { get; init; }

    public required string AppCode { get; init; }

    public required string ProductName { get; init; }

    public required string OfficialFolderName { get; init; }

    public bool SupportsRenderMode { get; init; }
}

public static class KnownGames
{
    public static IReadOnlyList<KnownGame> All { get; } =
    [
        new KnownGame
        {
            Uuid = "arknights",
            AppCode = "GzD1CpaWgmSq1wew",
            ProductName = "Arknights",
            OfficialFolderName = "Arknights Game",
        },
        new KnownGame
        {
            Uuid = "endfield",
            AppCode = "6LL0KJuqHBVz33WK",
            ProductName = "Endfield",
            OfficialFolderName = "Endfield Game",
            SupportsRenderMode = true,
        },
        new KnownGame
        {
            Uuid = "popucom",
            AppCode = "Vp2jukCCSUGztqli",
            ProductName = "POPUCOM",
            OfficialFolderName = "POPUCOM Game",
        },
    ];

    public static KnownGame? ByUuid(string? uuid) =>
        uuid is null
            ? null
            : All.FirstOrDefault(g => string.Equals(g.Uuid, uuid, StringComparison.OrdinalIgnoreCase));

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
