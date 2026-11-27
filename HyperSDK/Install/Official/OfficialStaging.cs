using HyperSDK.Games;
using HyperSDK.Models;

namespace HyperSDK.Install;

internal static class OfficialStaging
{
    internal static async ValueTask<string?> FindCacheIdAsync(
        string installRoot, string appCode, string sourceVersion, CancellationToken ct)
        => CacheIdFor(await GameConfigReader.TryReadAsync(installRoot, ct).ConfigureAwait(false), appCode, sourceVersion);

    internal static string? CacheIdFor(GameConfigIni? config, string appCode, string sourceVersion)
    {
        var game = KnownGames.ByIdentifier(appCode);
        if (config?.Uuid is not { Length: 32 } uuid || config.Version != sourceVersion ||
            game is null || game.AppCode != KnownGames.ByIdentifier(config.AppCode)?.AppCode)
            return null;

        return uuid;
    }

    public static string? FindDirectory(string installRoot, string uuid, string stage) =>
        ResolveDirectory(installRoot, uuid, stage) is { } location && IsPlain(location, FileAttributes.Directory)
            ? location : null;

    internal static string? ResolveDirectory(string root, string uuid, string stage) =>
        IsCacheId(uuid) && PathSafety.TryResolve(root, $"{InstallPaths.LauncherTemporaryDirectoryName}/{uuid}/{stage}",
            out var path, out _, out _) && (!DurableFile.DirectoryExists(path) || IsPlain(path, FileAttributes.Directory))
            ? path : null;

    internal static bool IsCacheId(string name) =>
        name.Length == 32 && name.All(static c => char.IsAsciiHexDigit(c));

    internal static IEnumerable<string> Workspaces(string installRoot)
    {
        foreach (var uuid in CacheIds(installRoot))
        {
            foreach (var stage in new[] { "download", "decompress", "predownload", "preload", "tmp" })
            {
                if (FindDirectory(installRoot, uuid, stage) is { } location) yield return location;
            }
        }
    }

    internal static IEnumerable<string> CacheIds(string installRoot)
    {
        var directory = InstallPaths.TemporaryDirectory(installRoot);
        if (!IsPlain(directory, FileAttributes.Directory)) yield break;
        string[] instances;
        try { instances = Directory.GetDirectories(LongPath.Io(directory)); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }
        foreach (var instance in instances)
        {
            var uuid = Path.GetFileName(instance);
            if (IsCacheId(uuid) && IsPlain(instance, FileAttributes.Directory)) yield return uuid;
        }
    }

    public static string? FindFile(string? directory, string name, long expectedSize, bool complete)
    {
        if (directory is null || !PathSafety.TryResolve(directory, name, out var path, out _, out _)) return null;

        var present = UsableLength(path, expectedSize, complete);
        if (present == expectedSize && present > 0) return path;
        if (PathSafety.TryResolve(directory, name + ".tmp", out var temporary, out _, out _) &&
            UsableLength(temporary, expectedSize, complete) > present)
            return temporary;
        return present > 0 ? path : null;
    }

    public static bool HasCompleteVolumes(string directory, IReadOnlyList<OfficialArchivePart> parts) =>
        parts.Count > 0 && parts.All(part => FindFile(directory, part.FileName, part.Size, complete: true) is not null);

    internal static async Task<string?> FindVerifiedVolumeAsync(
        string directory, OfficialArchivePart part, IProgress<long>? progress, CancellationToken ct)
    {
        if (part.Md5 is not { Length: 32 }) return null;
        foreach (var name in new[] { part.FileName, part.FileName + ".tmp" })
        {
            if (!PathSafety.TryResolve(directory, name, out var path, out _, out _) ||
                UsableLength(path, part.Size, complete: true) == 0)
                continue;
            var md5 = await DurableFile.TryComputeMd5Async(path, progress, ct).ConfigureAwait(false);
            if (string.Equals(md5, part.Md5, StringComparison.OrdinalIgnoreCase)) return path;
        }
        return null;
    }

    public static Task<DownloadState?> ReadFullInstallProgressAsync(
        string root, string? cacheId, string version, IReadOnlyList<PackageEntry>? packages, CancellationToken ct) =>
        OfficialSdkTransfer.ReadProgressAsync(cacheId is null ? null : FindDirectory(root, cacheId, "download"),
            OfficialSdkTransfer.VersionId(null, version), OfficialSdkTransfer.FullInstallParts(packages), ct);

    public static bool HasFullInstallVolumes(string root, string? cacheId, IReadOnlyList<PackageEntry>? packages)
    {
        if (cacheId is null || packages is not { Count: > 0 }) return false;
        var download = FindDirectory(root, cacheId, "download");
        var output = FindDirectory(root, cacheId, "decompress");
        return packages.Any(package =>
        {
            var name = Path.GetFileName(package.Path);
            return FindFile(download, name, package.Size, complete: true) is not null ||
                   FindFile(output, name, package.Size, complete: true) is not null;
        });
    }

    internal static bool IsLeaf(string name) =>
        PathSafety.TryNormalise(name, out var normalized, out _) && name == normalized && !name.Contains('/');

    public static bool IsPlain(string path, FileAttributes required)
    {
        try
        {
            var attributes = File.GetAttributes(LongPath.Io(path));
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == required;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static long UsableLength(string path, long expectedSize, bool complete)
    {
        if (!IsPlain(path, 0)) return 0;
        var size = DurableFile.LengthOf(path);
        return size > 0 && (complete ? size == expectedSize : size <= expectedSize) ? size : 0;
    }
}
