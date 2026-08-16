namespace HyperSDK.Download;

public class DownloadException : Exception
{
    public DownloadException() { }
    public DownloadException(string message) : base(message) { }
    public DownloadException(string message, Exception inner) : base(message, inner) { }
}

public sealed class InsufficientDiskSpaceException : DownloadException
{
    public InsufficientDiskSpaceException(string volume, long requiredBytes, long availableBytes)
        : base($"'{volume}' has {availableBytes:N0} bytes free but {requiredBytes:N0} are needed.")
    {
        Volume = volume;
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
    }

    public string Volume { get; }

    public long RequiredBytes { get; }

    public long AvailableBytes { get; }
}

public sealed class UnsafeManifestPathException : DownloadException
{
    public UnsafeManifestPathException(string relativePath, string reason)
        : base($"Manifest path '{relativePath}' rejected: {reason}")
        => RelativePath = relativePath;

    public string RelativePath { get; }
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
