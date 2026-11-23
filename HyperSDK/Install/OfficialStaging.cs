using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HyperSDK.Games;

namespace HyperSDK.Install;

internal static class OfficialStaging
{
    private const string TaskFile = "download_sdk_config";

    internal readonly record struct Partial(string Path, long ExpectedSize, string? Md5);

    public static async ValueTask<string?> FindAsync(
        string installRoot, string appCode, string sourceVersion, string stage, CancellationToken ct)
    {
        var uuid = await FindCacheIdAsync(installRoot, appCode, sourceVersion, ct).ConfigureAwait(false);
        return uuid is null ? null : FindDirectory(installRoot, uuid, stage);
    }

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

    internal static IEnumerable<string> Workspaces(string installRoot, bool includePreDownload)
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
            if (!IsCacheId(uuid)) continue;
            if (FindDirectory(installRoot, uuid, $"download/{InstallPaths.StateDirectoryName}") is { } download)
                yield return download;

            if (!includePreDownload) continue;
            if (FindDirectory(installRoot, uuid, $"decompress/{InstallPaths.StateDirectoryName}") is { } decompress)
                yield return decompress;
            if (FindDirectory(installRoot, uuid, $"predownload/{InstallPaths.StateDirectoryName}") is { } predownload)
                yield return predownload;
            if (FindDirectory(installRoot, uuid, "preload") is { } preload)
                yield return preload;
        }
    }

    internal static string? PreDownloadWorkDirectory(string root, string uuid, OfficialPreDownloadPackage package)
    {
        // 签名轮换仍使用同一工作区。换版本、磁盘选包或分卷摘要会得到独立的断点目录。
        var identity = new StringBuilder().AppendLine(package.SourceVersion).AppendLine(package.TargetVersion);
        foreach (var part in package.Parts)
            identity.AppendLine(part.FileName).AppendLine(part.Md5).AppendLine(part.Size.ToString(CultureInfo.InvariantCulture));
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString())));
        return ResolveDirectory(root, uuid, $"predownload/{InstallPaths.StateDirectoryName}/{key}");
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

    public static string? SelectUpdateArchiveDirectory(
        string? download, string? preload, IReadOnlyList<OfficialArchivePart> parts)
    {
        // 官方先找已下载的 .tmp，再找已通过检查并改名的完整归档。
        if (HasTemporaryVolumes(download)) return download;
        if (HasTemporaryVolumes(preload)) return preload;
        if (download is not null && HasCompleteVolumes(download, parts)) return download;
        return preload is not null && HasCompleteVolumes(preload, parts) ? preload : null;

        bool HasTemporaryVolumes(string? directory) => directory is not null && parts.Any(part =>
            PathSafety.TryResolve(directory, part.FileName + ".tmp", out var file, out _, out _) &&
            UsableLength(file, part.Size, complete: true) > 0);
    }

    public static async Task PublishVerifiedVolumesAsync(
        string root, string appCode, string uuid, OfficialPreDownloadPackage package, string payload, CancellationToken ct)
    {
        if (await FindCacheIdAsync(root, appCode, package.SourceVersion, ct).ConfigureAwait(false) != uuid ||
            ResolveDirectory(root, uuid, "preload") is not { } directory)
            throw new InstallException("The official pre-download cache no longer matches the installation.");

        DurableFile.EnsureDirectory(directory);
        foreach (var part in package.Parts)
        {
            ct.ThrowIfCancellationRequested();
            if (FindFile(payload, part.FileName, part.Size, complete: true) is not { } source ||
                !PathSafety.TryResolve(directory, part.FileName + ".tmp", out var destination, out _, out _))
                throw new InstallException($"The verified pre-download volume '{part.FileName}' is unavailable.");

            // 下载引擎已校验整卷。这里只发布此前缺失或未通过校验的分卷。
            destination = FindFile(directory, part.FileName, part.Size, complete: true) ?? destination;
            await DurableFile.ReplaceAsync(source, destination, ct).ConfigureAwait(false);
        }
    }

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

    public static async Task<bool> HasFullInstallPartialsAsync(
        string root, string? cacheId, IReadOnlyList<PackageEntry>? packages, CancellationToken ct)
    {
        if (cacheId is null || packages is not { Count: > 0 } ||
            FindDirectory(root, cacheId, "download") is not { } directory)
            return false;

        var tasks = await ReadSdkPartialsAsync(directory, ct).ConfigureAwait(false);
        return packages.Any(package => package.Url is not null &&
            FindPartial(directory, tasks, Path.GetFileName(package.Path), package.Size, package.Md5) is not null);
    }

    public static string? FindPartial(
        string? directory, ILookup<string, Partial>? tasks, string archiveName, long size, string? md5)
    {
        if (md5 is not { Length: 32 }) return null;
        var best = FindFile(directory, archiveName, size, complete: false);
        var length = best is null ? 0 : DurableFile.LengthOf(best);
        if (tasks is null || length == size) return best;

        foreach (var candidate in tasks[archiveName])
        {
            if (candidate.ExpectedSize != size ||
                candidate.Md5 is { Length: > 0 } recorded && !string.Equals(recorded, md5, StringComparison.OrdinalIgnoreCase))
                continue;

            var candidateLength = DurableFile.LengthOf(candidate.Path);
            if (candidateLength <= length || candidateLength > size) continue;
            best = candidate.Path;
            length = candidateLength;
        }

        return best;
    }

    internal static bool HasArchiveData(
        string directory, ILookup<string, Partial>? tasks, OfficialArchivePart archive) =>
        archive.Size >= 0
            ? FindPartial(directory, tasks, archive.FileName, archive.Size, archive.Md5) is not null
            : archive.Md5 is { Length: 32 } md5 &&
              (FindFile(directory, archive.FileName, long.MaxValue, complete: false) is not null ||
               tasks?[archive.FileName].Any(file => string.IsNullOrEmpty(file.Md5) ||
                   string.Equals(file.Md5, md5, StringComparison.OrdinalIgnoreCase)) == true);

    // SDK 的任务文件只用于定位本地断点。请求 URL 和完整性元数据仍取自当前版本响应。
    public static async Task<ILookup<string, Partial>?> ReadSdkPartialsAsync(string? directory, CancellationToken ct)
    {
        if (directory is null) return null;
        var path = Path.Combine(directory, TaskFile);
        if (!IsPlain(path, 0)) return null;
        try
        {
            await using var stream = new FileStream(LongPath.Io(path), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 16 * 1024, useAsync: true);
            if (stream.Length is 0 or > 32 * 1024 * 1024) return null;
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? ReadSdkPartials(directory, document.RootElement).ToLookup(static part => part.Name, static part => part.File,
                    StringComparer.OrdinalIgnoreCase)
                : null;
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static IEnumerable<(string Name, Partial File)> ReadSdkPartials(string directory, JsonElement config)
    {
        foreach (var task in config.EnumerateArray())
        {
            var id = ReadNumber(task, "task_id");
            if (ReadString(task, "version_id") is not { } version || !IsLeaf(version) ||
                !version.EndsWith("_file", StringComparison.Ordinal) || id <= 0 ||
                !task.TryGetProperty("file_list", out var files) || files.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var file in files.EnumerateArray())
            {
                var size = ReadNumber(file, "size");
                var fileId = ReadNumber(file, "file_id");
                if (ReadString(file, "patch_url") is { Length: > 0 } ||
                    ReadString(file, "url") is not { } url ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("https" or "http") ||
                    ReadString(file, "download_path") is not { } leaf ||
                    size <= 0 || fileId < 0)
                    continue;

                var remoteName = Path.GetFileName(uri.AbsolutePath);
                var archiveName = Uri.UnescapeDataString(remoteName);
                var suffix = string.Create(CultureInfo.InvariantCulture, $"_{id / 1000}_{fileId}");
                if (!IsLeaf(archiveName) || !IsLeaf(leaf) ||
                    (!string.Equals(leaf, remoteName + suffix, StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(leaf, archiveName + suffix, StringComparison.OrdinalIgnoreCase)) ||
                    !PathSafety.TryResolve(directory, $"{version}/{leaf}", out var partial, out _, out _) ||
                    UsableLength(partial, size, complete: false) == 0)
                    continue;

                yield return (archiveName, new Partial(partial, size, ReadString(file, "md5")));
            }
        }
    }

    internal static bool IsLeaf(string name) =>
        PathSafety.TryNormalise(name, out var normalized, out _) && name == normalized && !name.Contains('/');

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long ReadNumber(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : -1;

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

    private static long UsableLength(string path, long expectedSize, bool complete)
    {
        if (!IsPlain(path, 0)) return 0;
        var size = DurableFile.LengthOf(path);
        return size > 0 && (complete ? size == expectedSize : size <= expectedSize) ? size : 0;
    }
}
