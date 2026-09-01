namespace HyperSDK.Install;

public sealed record FileDownloadRequest
{

    public required Uri Source { get; init; }

    public required string DestinationPath { get; init; }

    public long ExpectedSize { get; init; } = -1;

    public string? ExpectedMd5 { get; init; }

    public bool AllowResume { get; init; } = true;

    public string? RelativePath { get; init; }
}

public readonly record struct DownloadedFile(string Path, long Size, string? Md5);

/// <summary>把单个远程或本地文件下载到指定目标并执行完整性校验。</summary>
public interface IFileDownloader
{

    /// <summary>执行单文件下载并以增量字节报告进度。</summary>
    Task<DownloadedFile> DownloadAsync(
        FileDownloadRequest request, IProgress<long>? bytesDelta, CancellationToken ct);
}

public sealed class FileDownloadException : Exception
{
    public FileDownloadException(string message, Exception? inner = null) : base(message, inner) { }

    public string? RelativePath { get; init; }
}
