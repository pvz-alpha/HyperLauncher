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

public interface IFileDownloader
{

    Task<DownloadedFile> DownloadAsync(
        FileDownloadRequest request, IProgress<long>? bytesDelta, CancellationToken ct);
}

public sealed class FileDownloadException : Exception
{
    public FileDownloadException(string message, Exception? inner = null) : base(message, inner) { }

    public string? RelativePath { get; init; }
}
