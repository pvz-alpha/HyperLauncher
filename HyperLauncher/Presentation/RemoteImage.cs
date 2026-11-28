using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HyperLauncher.Services.Content;
using HyperSDK.Content;

namespace HyperLauncher.Presentation;

public static class RemoteImage
{
    private static readonly Lock CacheGate = new();
    private static readonly Dictionary<(string Url, int Width), Bitmap> Cache = [];

    public static async Task<Bitmap?> LoadAsync(
        MediaFileCache mediaCache,
        string? url,
        int decodeWidth,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mediaCache);
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;

        var key = (uri.AbsoluteUri, decodeWidth);
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
        }

        Bitmap? bitmap = null;
        try
        {
            await using var stream = await OpenReadAsync(mediaCache, uri, cancellationToken).ConfigureAwait(false);
            if (stream is not null)
            {
                bitmap = decodeWidth > 0
                    ? Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.HighQuality)
                    : new Bitmap(stream);
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ArgumentException or NotSupportedException)
        {
            Trace.WriteLine($"[image] {uri} did not decode: {ex.Message}");
        }

        if (bitmap is null) return null;

        Bitmap winner;
        lock (CacheGate)
        {
            if (Cache.TryAdd(key, bitmap)) return bitmap;
            winner = Cache[key];
        }

        // 另一请求已交付缓存位图，当前重复实例从未交给界面。
        bitmap.Dispose();
        return winner;
    }

    private static async Task<Stream?> OpenReadAsync(
        MediaFileCache mediaCache,
        Uri uri,
        CancellationToken cancellationToken)
    {
        if (string.Equals(uri.Scheme, "avares", StringComparison.OrdinalIgnoreCase))
        {
            return AssetLoader.Open(uri);
        }

        if (uri.IsFile)
        {
            return new FileStream(
                uri.LocalPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 64 * 1024,
                useAsync: true);
        }

        if (!SafeLink.IsAllowed(uri.AbsoluteUri)) return null;

        var path = await mediaCache
            .GetAsync(uri.AbsoluteUri, MediaCacheKind.Image, cancellationToken)
            .ConfigureAwait(false);
        if (path is null) return null;

        return new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            bufferSize: 64 * 1024,
            useAsync: true);
    }
}
