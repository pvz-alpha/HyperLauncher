using System.Text.Json.Serialization;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Download;
using HyperSDK.Orchestration;

namespace HyperSDK.Mcp;

internal sealed record McpGameVersions(
    string AppCode,
    string Publisher,
    string? InstallPath,
    string? ChannelId,
    string? InstalledVersion,
    string? RequestVersion,
    string? ResponseVersion,
    string? ClientVersion,
    string? LatestVersion,
    string? UpdateVersion,
    string? PreDownloadVersion,
    string UpdateStatus,
    DateTimeOffset FetchedAt,
    DateTimeOffset RefreshAt,
    McpInstallDownloads? FullInstall,
    McpUpdateDownloads? Update,
    McpPreDownloadDownloads? PreDownload)
{
    public static McpGameVersions From(string appCode, string publisher, InstalledGame? installed, GameBuild build, Uri? fileBase)
    {
        var response = build.Response;
        var latest = NonEmpty(response.Version) ?? NonEmpty(response.ClientVersion);
        var source = NonEmpty(response.RequestVersion);
        var preDownload = NonEmpty(response.PrePatch?.Version);

        return new(appCode, publisher, installed?.InstallPath, installed?.ChannelId, installed?.Version, source,
            NonEmpty(response.Version), NonEmpty(response.ClientVersion), latest,
            build.UpdateStatus == GameUpdateStatus.UpdateAvailable ? latest : null, preDownload,
            GameMcpStateReader.StateName(build.UpdateStatus), build.FetchedAt, build.StaleAt,
            response.Package is { } pkg ? new(
                Resource(pkg.Url, pkg.Packs is { Count: > 0 } ? 0 : pkg.PackageSize, pkg.Md5), Volumes(pkg.Packs),
                fileBase?.AbsoluteUri,
                fileBase is null ? null : CdnUrlBuilder.Combine(fileBase, LiveGameContentResolver.GameFilesName).AbsoluteUri,
                NonEmpty(pkg.GameFilesMd5), Positive(pkg.TotalSize)) : null,
            response.Patch is { } patch ? new(source, latest,
                // 正式响应存在分卷字段时，package_size 不是单包的 Content-Length。
                Resource(patch.Url, patch.Patches is null ? patch.PackageSize : 0, patch.Md5), Volumes(patch.Patches),
                Positive(patch.TotalSize), Resource(patch.PatchInfoUrl, patch.PatchInfoSize, patch.PatchInfoMd5),
                Resource(patch.VerifyFilesUrl, patch.VerifyFilesSize, patch.VerifyFilesMd5), NonEmpty(patch.CdKey)) : null,
            response.PrePatch is { } pre ? new(source, preDownload, Volumes(pre.Patches),
                HttpUrl(pre.FilePath)?.AbsoluteUri, Positive(pre.PackageSize), Positive(pre.TotalSize)) : null);
    }

    private static string? NonEmpty(string? value) => value?.Trim() is { Length: > 0 } trimmed ? trimmed : null;

    private static long? Positive(long value) => value > 0 ? value : null;

    private static Uri? HttpUrl(string? url) =>
        Uri.TryCreate(NonEmpty(url), UriKind.Absolute, out var uri) && uri is { Scheme: "http" or "https", UserInfo.Length: 0 }
            ? uri : null;

    private static McpDownloadResource? Resource(string? rawUrl, long size, string? md5) =>
        HttpUrl(rawUrl) is { } url ? new(url.OriginalString,
            NonEmpty(Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath))), Positive(size), NonEmpty(md5)) : null;

    private static McpDownloadResource[] Volumes(IReadOnlyList<PackInfo>? parts) => parts is null ? [] :
        [.. parts.Select(static part => Resource(part.Url, part.PackageSize, part.Md5)).OfType<McpDownloadResource>()];
}

internal sealed record McpDownloadResource(string Url, string? FileName, long? SizeBytes, string? Md5);

internal sealed record McpInstallDownloads(McpDownloadResource? Zip, McpDownloadResource[] Volumes,
    string? FileBaseUrl, string? ManifestUrl, string? ManifestMd5, long? TotalSizeBytes);

internal sealed record McpUpdateDownloads(string? SourceVersion, string? TargetVersion, McpDownloadResource? Zip,
    McpDownloadResource[] Volumes, long? TotalSizeBytes, McpDownloadResource? PatchInfo, McpDownloadResource? VerifyFiles,
    string? CdKey);

internal sealed record McpPreDownloadDownloads(string? SourceVersion, string? TargetVersion, McpDownloadResource[] Volumes,
    string? FileBaseUrl, long? PackageSizeBytes, long? TotalSizeBytes);

internal sealed record McpGameFileDownload(
    string AppCode,
    string Publisher,
    string Version,
    string Path,
    string Url,
    long SizeBytes,
    string? Md5);

internal sealed record McpManifestFileMatch(
    string Path,
    string FileName,
    long SizeBytes,
    string? Md5);

internal sealed record McpGameFileSearchResult(
    string AppCode,
    string Publisher,
    string Version,
    string Query,
    int TotalMatches,
    bool Truncated,
    McpManifestFileMatch[] Matches,
    string NextStep);

internal sealed record McpGameFileLookupFailure(
    string Status,
    string Message,
    string AppCode,
    string Publisher,
    string Version,
    string Query,
    int TotalMatches,
    bool? Truncated,
    McpManifestFileMatch[]? Matches,
    McpManifestFileMatch[]? Suggestions,
    string NextStep);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpGameVersions))]
[JsonSerializable(typeof(McpGameFileDownload))]
[JsonSerializable(typeof(McpGameFileSearchResult))]
[JsonSerializable(typeof(McpGameFileLookupFailure))]
[JsonSerializable(typeof(McpManifestFileMatch))]
internal partial class GameVersionMcpJsonContext : JsonSerializerContext;
