namespace HyperSDK.Download;

public class DownloadException : Exception
{
    public DownloadException() { }
    public DownloadException(string message) : base(message) { }
    public DownloadException(string message, Exception inner) : base(message, inner) { }
}

public sealed class InsufficientDiskSpaceException(string volume, long requiredBytes, long availableBytes)
    : DownloadException($"'{volume}' has {availableBytes:N0} bytes free but {requiredBytes:N0} are needed.")
{
    public string Volume { get; } = volume;

    public long RequiredBytes { get; } = requiredBytes;

    public long AvailableBytes { get; } = availableBytes;
}

public sealed class UnsafeManifestPathException(string relativePath, string reason)
    : DownloadException($"Manifest path '{relativePath}' rejected: {reason}")
{
    public string RelativePath { get; } = relativePath;
}

internal sealed class DownloadHttpStatusException(int statusCode, string message)
    : DownloadException(message)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed class DownloadTransportException : DownloadException
{
    public DownloadTransportException(string message) : base(message) { }
    public DownloadTransportException(string message, Exception inner) : base(message, inner) { }
}
