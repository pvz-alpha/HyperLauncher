using HyperSDK.Models;

namespace HyperSDK.Download;

public sealed record DownloadItem
{

    public required string RelativePath { get; init; }

    public required Uri Url { get; init; }

    public long Size { get; init; }

    // 某些接口只提供展示用的大小；未知长度仍可通过响应流和 MD5 校验。
    public bool IsSizeKnown { get; init; } = true;

    public string? Md5 { get; init; }

    public static DownloadItem FromManifest(ManifestEntry entry, Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(baseUri);
        return new DownloadItem
        {
            RelativePath = entry.Path,
            Url = CdnUrlBuilder.Combine(baseUri, entry.Path),
            Size = entry.Size,
            Md5 = entry.Md5,
        };
    }

    public static IReadOnlyList<DownloadItem> FromManifest(IEnumerable<ManifestEntry> entries, Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = new List<DownloadItem>();
        foreach (var entry in entries) list.Add(FromManifest(entry, baseUri));
        return list;
    }
}

public sealed class DownloadSession
{

    public required string SessionId { get; init; }

    public required string InstallRoot { get; init; }

    public required IReadOnlyList<DownloadItem> Items { get; init; }

    public string? StateDirectory { get; init; }

    internal string ResolveStateDirectory() =>
        StateDirectory is { Length: > 0 } dir
            ? Path.GetFullPath(dir)
            : Path.Combine(Path.GetFullPath(InstallRoot), ".hyperlauncher");

    internal string SessionFilePath() =>
        Path.Combine(ResolveStateDirectory(), SessionId + ".session.json");
}

public enum DownloadOutcome
{

    Completed,

    Paused,

    Canceled,

    Failed,
}

public enum DownloadFailureReason
{

    Transport,

    HttpStatus,

    SizeMismatch,

    HashMismatch,

    Io,
}

public sealed record DownloadFileFailure
{
    public required string RelativePath { get; init; }
    public required DownloadFailureReason Reason { get; init; }
    public int Attempts { get; init; }
    public int? HttpStatus { get; init; }
    public string? Message { get; init; }

    public override string ToString() =>
        $"{RelativePath}: {Reason}{(HttpStatus is { } s ? $" ({s})" : "")} after {Attempts} attempt(s) — {Message}";
}

public sealed record DownloadResult
{
    public required DownloadOutcome Outcome { get; init; }

    public int TotalFiles { get; init; }

    public int FilesAlreadyPresent { get; init; }

    public int FilesDownloaded { get; init; }

    public int FilesPlaced { get; init; }

    public long TotalBytes { get; init; }

    public long BytesTransferred { get; init; }

    public long BytesAlreadyPresent { get; init; }

    public TimeSpan Elapsed { get; init; }

    public IReadOnlyList<DownloadFileFailure> Failures { get; init; } = [];

    public bool Success => Outcome == DownloadOutcome.Completed && Failures.Count == 0;
}

public enum RepairReason
{
    Missing,
    SizeMismatch,
    HashMismatch,

    Unreadable,
}

public sealed record FileRepair
{
    public required string RelativePath { get; init; }
    public required RepairReason Reason { get; init; }
    public long ExpectedSize { get; init; }
    public long ActualSize { get; init; }
    public string? ExpectedMd5 { get; init; }
    public string? ActualMd5 { get; init; }
    public string? Message { get; init; }

    public override string ToString() => Reason switch
    {
        RepairReason.Missing => $"{RelativePath}: missing",
        RepairReason.SizeMismatch => $"{RelativePath}: size {ActualSize} != {ExpectedSize}",
        RepairReason.HashMismatch => $"{RelativePath}: md5 {ActualMd5} != {ExpectedMd5}",
        _ => $"{RelativePath}: unreadable — {Message}",
    };
}

public sealed record VerificationReport
{
    public int FilesChecked { get; init; }
    public long BytesHashed { get; init; }
    public TimeSpan Elapsed { get; init; }

    public IReadOnlyList<FileRepair> Repairs { get; init; } = [];

    public bool IsComplete => Repairs.Count == 0;

    public IReadOnlyList<string> RepairPaths
    {
        get
        {
            var paths = new string[Repairs.Count];
            for (var i = 0; i < Repairs.Count; i++) paths[i] = Repairs[i].RelativePath;
            return paths;
        }
    }
}
