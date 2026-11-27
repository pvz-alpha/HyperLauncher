namespace HyperSDK.Install;

public sealed class LocalFileDownloader : IFileDownloader, IFileSizeProbe
{

    public bool ComputeHash { get; init; }

    public async Task<DownloadedFile> DownloadAsync(
        FileDownloadRequest request, IProgress<long>? bytesDelta, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var source = ToLocalPath(request.Source);
        if (!DurableFile.Exists(source))
        {
            throw new FileDownloadException($"Source file not found: {source}")
            {
                RelativePath = request.RelativePath,
            };
        }

        try
        {
            await DurableFile.CopyAsync(source, request.DestinationPath, bytesDelta, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new FileDownloadException($"Could not copy {source}: {ex.Message}", ex)
            {
                RelativePath = request.RelativePath,
            };
        }

        var size = DurableFile.LengthOf(request.DestinationPath);
        var md5 = ComputeHash
            ? await DurableFile.TryComputeMd5Async(request.DestinationPath, null, ct).ConfigureAwait(false)
            : null;

        return new DownloadedFile(request.DestinationPath, size, md5);
    }

    public Task<long?> TryGetSizeAsync(Uri source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        var length = DurableFile.LengthOf(ToLocalPath(source));
        return Task.FromResult<long?>(length >= 0 ? length : null);
    }

    private static string ToLocalPath(Uri uri) =>
        uri.IsAbsoluteUri && uri.IsFile ? uri.LocalPath : uri.OriginalString;
}
