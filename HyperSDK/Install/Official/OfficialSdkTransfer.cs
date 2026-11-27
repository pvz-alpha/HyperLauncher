using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Models;

namespace HyperSDK.Install;

internal sealed class OfficialSdkTransfer
{
    private const string ConfigFileName = "download_sdk_config";
    private readonly string _directory;
    private readonly OfficialSdkTask _task;
    private readonly string[] _partialPaths;

    private OfficialSdkTransfer(string directory, OfficialSdkTask task, string[] partialPaths)
    {
        _directory = directory;
        _task = task;
        _partialPaths = partialPaths;
    }

    internal static string VersionId(string? sourceVersion, string targetVersion) =>
        $"{sourceVersion ?? "0.0.0"}-{targetVersion}_file";

    internal static bool CanShare(IReadOnlyList<OfficialArchivePart> parts) =>
        parts.Count > 0 && parts.All(static part => part.Size > 0 && part.Url.Scheme is "http" or "https");

    internal static IReadOnlyList<OfficialArchivePart> FullInstallParts(
        IReadOnlyList<PackageEntry>? packages, Uri? fileUrlPrefix = null)
    {
        if (packages is null) return [];
        return
        [
            .. packages.Where(package => package.Url is not null || fileUrlPrefix is not null)
                .Select(package => new OfficialArchivePart
                {
                    FileName = Path.GetFileName(package.Path),
                    Url = package.Url ?? HyperSDK.Download.CdnUrlBuilder.Combine(fileUrlPrefix!, package.Path),
                    Size = package.Size,
                    Md5 = package.Md5,
                }),
        ];
    }

    internal static async Task<OfficialSdkTransfer> OpenAsync(
        string directory, string outputDirectory, string versionId,
        IReadOnlyList<OfficialArchivePart> parts, CancellationToken ct)
    {
        if (!OfficialStaging.IsLeaf(versionId) || !CanShare(parts) ||
            parts.Any(static part => !OfficialStaging.IsLeaf(part.FileName)) ||
            parts.Select(static part => part.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != parts.Count)
            throw new InstallException("The official download plan is invalid.");

        var tasks = await ReadTasksAsync(directory, ct).ConfigureAwait(false);
        var previous = tasks.FirstOrDefault(task => task.VersionId == versionId && IsTransfer(task));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var taskId = previous?.TaskId ?? Math.Max(now, tasks.Select(static task => task.TaskId).DefaultIfEmpty().Max() + 1);
        var usedIds = new HashSet<int>(previous?.FileList.Select(static file => file.FileId) ?? []);
        var files = new OfficialSdkFile[parts.Count];
        var paths = new string[parts.Count];
        var nextId = 0;

        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var priorFile = previous?.FileList.FirstOrDefault(file => Matches(file, part) &&
                TryPartialPath(directory, previous, file, out _));
            var id = priorFile?.FileId ?? NextFileId();
            var leaf = priorFile?.DownloadPath ?? MakeDownloadName(RemoteName(part.Url), taskId, id);
            var file = (priorFile ?? new OfficialSdkFile { FileId = id, DownloadPath = leaf }) with
            {
                Url = part.Url.AbsoluteUri,
                Size = part.Size,
                Path = part.FileName + ".tmp",
                // 官方清单的归档摘要不写入 SDK 任务，它由启动器在下载完毕后校验。
                Status = 0,
            };
            files[i] = file;
            if (!TryPartialPath(directory, versionId, leaf, out paths[i]))
                throw new InstallException("The official download path is invalid.");
        }

        var current = (previous ?? new OfficialSdkTask { TaskId = taskId, VersionId = versionId }) with
        {
            FileCount = files.Length,
            FileList = files,
            TotalSize = files.Sum(static file => file.Size),
            DecompressPath = outputDirectory,
            NeedDecompress = false,
            Update = now,
        };
        var transfer = new OfficialSdkTransfer(directory, current, paths);
        transfer.UpdateFileStatuses();
        await WriteTasksAsync(directory, tasks.Where(task => task.VersionId != versionId).Append(current).ToArray(), ct)
            .ConfigureAwait(false);
        return transfer;

        int NextFileId()
        {
            while (!usedIds.Add(nextId)) nextId++;
            return nextId++;
        }
    }

    internal string PartialPath(int index) => _partialPaths[index];

    internal async Task SavePausedAsync()
    {
        UpdateFileStatuses();
        var tasks = await ReadTasksAsync(_directory, CancellationToken.None).ConfigureAwait(false);
        if (!tasks.Any(IsCurrent)) return;
        _task.Update = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await WriteTasksAsync(_directory, tasks.Select(task => IsCurrent(task) ? _task : task).ToArray(),
            CancellationToken.None).ConfigureAwait(false);
    }

    internal async Task<string[]> PublishAsync(CancellationToken ct)
    {
        var results = new string[_task.FileList.Length];
        for (var i = 0; i < results.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = _task.FileList[i];
            if (!PathSafety.TryResolve(_task.DecompressPath, file.Path, out var path, out _, out _) ||
                (DurableFile.Exists(path) && !OfficialStaging.IsPlain(path, 0)) ||
                OfficialStaging.UsableLength(_partialPaths[i], file.Size, complete: true) != file.Size)
                throw new InstallException("A verified official download is unavailable.");
            await DurableFile.ReplaceAsync(_partialPaths[i], path, ct).ConfigureAwait(false);
            results[i] = path;
        }

        var tasks = await ReadTasksAsync(_directory, ct).ConfigureAwait(false);
        await WriteTasksAsync(_directory, tasks.Where(task => !IsCurrent(task)).ToArray(), ct).ConfigureAwait(false);
        DurableFile.PruneEmptyDirectories(Path.Combine(_directory, _task.VersionId), _directory);
        return results;
    }

    internal static async Task<DownloadState?> ReadProgressAsync(
        string? directory, string versionId, IReadOnlyList<OfficialArchivePart> parts, CancellationToken ct)
    {
        if (directory is null || parts.Count == 0) return null;
        try
        {
            var tasks = await ReadTasksAsync(directory, ct).ConfigureAwait(false);
            var task = tasks.FirstOrDefault(task => task.VersionId == versionId && IsTransfer(task));
            if (task is null) return null;
            long total = 0;
            long present = 0;
            foreach (var part in parts)
            {
                var file = task.FileList.FirstOrDefault(file => Matches(file, part));
                if (file is null || !TryPartialPath(directory, task, file, out var path)) continue;
                total = checked(total + file.Size);
                present = checked(present + OfficialStaging.UsableLength(path, file.Size, complete: false));
            }

            return total > 0
                ? new DownloadState { Step = DownloadPhase.Download, Progress = new DownloadProgress
                    { To = total, Value = present, Speed = 0 } }
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InstallException or OverflowException)
        {
            return null;
        }
    }

    private bool IsCurrent(OfficialSdkTask task) => task.TaskId == _task.TaskId && task.VersionId == _task.VersionId;

    private void UpdateFileStatuses()
    {
        for (var i = 0; i < _task.FileList.Length; i++)
        {
            var file = _task.FileList[i];
            var bytes = OfficialStaging.UsableLength(_partialPaths[i], file.Size, complete: false);
            file.Status = bytes == file.Size ? 2 : bytes > 0 ? 1 : 0;
        }
    }

    private static bool IsTransfer(OfficialSdkTask task) =>
        task.TaskId > 0 && !task.NeedDecompress && !task.UsePatch && !task.UpdatePatch &&
        task.FileList is { Length: > 0 } && task.FileList.Any(static file => file.Status != 100);

    private static bool Matches(OfficialSdkFile file, OfficialArchivePart part) =>
        file.FileId >= 0 && file.Type == 0 && string.IsNullOrEmpty(file.PatchUrl) && file.Size > 0 &&
        (part.Size <= 0 || file.Size == part.Size) &&
        (string.IsNullOrEmpty(file.Md5) || string.Equals(file.Md5, part.Md5, StringComparison.OrdinalIgnoreCase)) &&
        Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
        string.Equals(Uri.UnescapeDataString(RemoteName(uri)), Uri.UnescapeDataString(RemoteName(part.Url)),
            StringComparison.OrdinalIgnoreCase);

    private static string RemoteName(Uri url) => Path.GetFileName(url.AbsolutePath);

    private static string MakeDownloadName(string name, long taskId, int fileId) =>
        string.Create(CultureInfo.InvariantCulture, $"{name}_{taskId / 1000}_{fileId}");

    private static bool TryPartialPath(string directory, OfficialSdkTask task, OfficialSdkFile file, out string path)
    {
        path = "";
        if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var uri)) return false;
        var remoteName = RemoteName(uri);
        return (string.Equals(file.DownloadPath, MakeDownloadName(remoteName, task.TaskId, file.FileId),
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(file.DownloadPath, MakeDownloadName(Uri.UnescapeDataString(remoteName), task.TaskId, file.FileId),
                    StringComparison.OrdinalIgnoreCase)) &&
               TryPartialPath(directory, task.VersionId, file.DownloadPath, out path);
    }

    private static bool TryPartialPath(string directory, string versionId, string leaf, out string path)
    {
        path = "";
        return OfficialStaging.IsLeaf(versionId) && OfficialStaging.IsLeaf(leaf) &&
               PathSafety.TryResolve(directory, $"{versionId}/{leaf}", out path, out _, out _) &&
               (!DurableFile.Exists(path) || OfficialStaging.IsPlain(path, 0));
    }

    private static async Task<OfficialSdkTask[]> ReadTasksAsync(string directory, CancellationToken ct)
    {
        var config = Path.Combine(directory, ConfigFileName);
        if (!DurableFile.Exists(config)) return [];
        if (!OfficialStaging.IsPlain(config, 0))
            throw new InstallException("The official download task table is not a regular file.");
        try
        {
            await using var stream = new FileStream(LongPath.Io(config), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 16 * 1024, useAsync: true);
            if (stream.Length == 0) return [];
            if (stream.Length > 32 * 1024 * 1024)
                throw new InstallException("The official download task table is too large.");

            var tasks = await JsonSerializer.DeserializeAsync(stream, OfficialSdkJsonContext.Default.OfficialSdkTaskArray, ct)
                .ConfigureAwait(false);
            return tasks is not null && tasks.All(static task => task?.FileList is not null &&
                task.FileList.All(static file => file is not null)) ? tasks
                : throw new InstallException("The official download task table is invalid.");
        }
        catch (JsonException ex)
        {
            throw new InstallException("The official download task table is invalid.", ex);
        }
    }

    private static Task WriteTasksAsync(string directory, OfficialSdkTask[] tasks, CancellationToken ct) =>
        DurableFile.WriteAllBytesAtomicAsync(Path.Combine(directory, ConfigFileName),
            JsonSerializer.SerializeToUtf8Bytes(tasks, OfficialSdkJsonContext.Default.OfficialSdkTaskArray), ct);
}

internal sealed record OfficialSdkTask
{
    public required long TaskId { get; init; }
    public required string VersionId { get; init; }
    public OfficialSdkFile[] FileList { get; init; } = [];
    public string DecompressPath { get; init; } = "";
    public long Update { get; set; }
    public int FileCount { get; init; }
    public long TotalSize { get; init; }
    public bool NeedDecompress { get; init; }
    public bool PatchFolder { get; init; }
    public string RootPath { get; init; } = "";
    public bool UpdatePatch { get; init; }
    public bool UsePatch { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}

internal sealed record OfficialSdkFile
{
    public required int FileId { get; init; }
    public required string DownloadPath { get; init; }
    public string Url { get; init; } = "";
    public long Size { get; init; }
    public int Status { get; set; }
    public string Path { get; init; } = "";
    public string Md5 { get; init; } = "";
    public int Type { get; init; }
    public string PatchUrl { get; init; } = "";
    public string BaseFile { get; init; } = "";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(OfficialSdkTask[]))]
internal sealed partial class OfficialSdkJsonContext : JsonSerializerContext;
