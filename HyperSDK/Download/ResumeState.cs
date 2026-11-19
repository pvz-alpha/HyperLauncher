using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperSDK.Download;

[JsonConverter(typeof(JsonStringEnumConverter<SessionStatus>))]
public enum SessionStatus
{
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("paused")] Paused,
    [JsonStringEnumMemberName("canceled")] Canceled,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed,
}

public sealed record PartialFileState
{

    [JsonPropertyName("v")] public int Version { get; init; } = ResumeStore.FormatVersion;

    [JsonPropertyName("url")] public string Url { get; init; } = "";

    [JsonPropertyName("size")] public long Size { get; init; }

    [JsonPropertyName("size_known")] public bool IsSizeKnown { get; init; } = true;

    [JsonPropertyName("md5")] public string? Md5 { get; init; }

    [JsonPropertyName("validator")] public string? Validator { get; init; }

    [JsonPropertyName("session")] public string? SessionId { get; init; }

    [JsonPropertyName("started_utc")] public DateTimeOffset StartedUtc { get; init; }

    [JsonPropertyName("clean")] public bool CleanStop { get; init; }

    public bool Matches(DownloadItem item)
    {
        var sameHash = string.Equals(Md5, item.Md5, StringComparison.OrdinalIgnoreCase);
        // 更新签名可能改变地址；长度和摘要同时已知且一致时仍是同一份分卷。
        var sameResource = string.Equals(Url, item.Url.AbsoluteUri, StringComparison.Ordinal) ||
            IsSizeKnown && Md5 is { Length: 32 } && sameHash;
        return Version == ResumeStore.FormatVersion &&
            IsSizeKnown == item.IsSizeKnown && (!item.IsSizeKnown || Size == item.Size) &&
            sameResource && (item.Md5 is null || Md5 is null || sameHash);
    }
}

public sealed record SessionItemState
{
    [JsonPropertyName("path")] public string Path { get; init; } = "";
    [JsonPropertyName("url")] public string Url { get; init; } = "";
    [JsonPropertyName("size")] public long Size { get; init; }
    [JsonPropertyName("size_known")] public bool IsSizeKnown { get; init; } = true;
    [JsonPropertyName("md5")] public string? Md5 { get; init; }
}

public sealed record DownloadSessionState
{
    [JsonPropertyName("v")] public int Version { get; init; } = ResumeStore.FormatVersion;
    [JsonPropertyName("session_id")] public string SessionId { get; init; } = "";
    [JsonPropertyName("install_root")] public string InstallRoot { get; init; } = "";
    [JsonPropertyName("status")] public SessionStatus Status { get; init; }
    [JsonPropertyName("file_count")] public int FileCount { get; init; }
    [JsonPropertyName("total_bytes")] public long TotalBytes { get; init; }
    [JsonPropertyName("created_utc")] public DateTimeOffset CreatedUtc { get; init; }
    [JsonPropertyName("updated_utc")] public DateTimeOffset UpdatedUtc { get; init; }

    [JsonPropertyName("items")] public IReadOnlyList<SessionItemState>? Items { get; init; }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = false)]
[JsonSerializable(typeof(PartialFileState))]
[JsonSerializable(typeof(DownloadSessionState))]
[JsonSerializable(typeof(SessionItemState))]
public sealed partial class DownloadJsonContext : JsonSerializerContext;

public static class ResumeStore
{

    public const int FormatVersion = 1;

    internal static async Task WriteAtomicAsync(string path, byte[] payload, CancellationToken ct)
    {
        PathSafety.EnsureParentDirectory(path);
        var temp = path + ".tmp";

        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
            PreallocationSize = payload.Length,
        };

        await using (var stream = new FileStream(temp, options))
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        File.Move(temp, path, overwrite: true);
    }

    internal static Task WritePartialStateAsync(string destinationFullPath, PartialFileState state, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(state, DownloadJsonContext.Default.PartialFileState);
        return WriteAtomicAsync(PathSafety.StatePathFor(destinationFullPath), json, ct);
    }

    internal static PartialFileState? TryReadPartialState(string destinationFullPath)
    {
        var path = PathSafety.StatePathFor(destinationFullPath);
        try
        {
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return null;
            var state = JsonSerializer.Deserialize(bytes, DownloadJsonContext.Default.PartialFileState);
            return state?.Version == FormatVersion ? state : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static void DeletePartialArtefacts(string destinationFullPath, bool deletePayload)
    {
        TryDelete(PathSafety.StatePathFor(destinationFullPath));
        TryDelete(PathSafety.StatePathFor(destinationFullPath) + ".tmp");
        if (deletePayload) TryDelete(PathSafety.PartPathFor(destinationFullPath));
    }

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal static async Task WriteSessionAsync(string path, DownloadSessionState state, CancellationToken ct)
    {
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(state, DownloadJsonContext.Default.DownloadSessionState);
            await WriteAtomicAsync(path, json, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static DownloadSessionState? TryReadSession(string sessionFilePath)
    {
        try
        {
            if (!File.Exists(sessionFilePath)) return null;
            var bytes = File.ReadAllBytes(sessionFilePath);
            if (bytes.Length == 0) return null;
            var state = JsonSerializer.Deserialize(bytes, DownloadJsonContext.Default.DownloadSessionState);
            return state?.Version == FormatVersion ? state : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static IReadOnlyList<DownloadItem> ItemsFrom(DownloadSessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Items is null) return [];

        var items = new List<DownloadItem>(state.Items.Count);
        foreach (var item in state.Items)
        {
            if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var uri)) continue;
            items.Add(new DownloadItem
            {
                RelativePath = item.Path,
                Url = uri,
                Size = item.Size,
                IsSizeKnown = item.IsSizeKnown,
                Md5 = item.Md5,
            });
        }

        return items;
    }

    public static int ClearStagingArtefacts(string installRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        var root = Path.GetFullPath(installRoot);
        if (!Directory.Exists(root)) return 0;

        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!path.EndsWith(PathSafety.PartExtension, StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(PathSafety.StateExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            TryDelete(path);
            removed++;
        }

        return removed;
    }

    internal static string Describe(PartialFileState state) =>
        new StringBuilder()
            .Append('v').Append(state.Version)
            .Append(" size=").Append(state.Size)
            .Append(" clean=").Append(state.CleanStop)
            .Append(" validator=").Append(state.Validator ?? "(none)")
            .ToString();
}
