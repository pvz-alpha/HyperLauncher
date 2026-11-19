using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HyperSDK.Content;

namespace HyperLauncher.Controls;

/// <summary>
/// 静态背景控件；通过缓存位图和交叉淡化保持游戏切换时的旧帧，避免窗口短暂露底。
/// </summary>
public sealed class BackgroundArt : Control
{

    public static readonly StyledProperty<IImage?> SourceProperty =
        AvaloniaProperty.Register<BackgroundArt, IImage?>(nameof(Source));

    public static readonly StyledProperty<double> FocalXProperty =
        AvaloniaProperty.Register<BackgroundArt, double>(nameof(FocalX), defaultValue: 0.62);

    public static readonly StyledProperty<double> FocalYProperty =
        AvaloniaProperty.Register<BackgroundArt, double>(nameof(FocalY), defaultValue: 0.42);

    public static readonly StyledProperty<double> OverscanProperty =
        AvaloniaProperty.Register<BackgroundArt, double>(nameof(Overscan), defaultValue: 1.027);

    public static readonly StyledProperty<bool> IsMotionReducedProperty =
        AvaloniaProperty.Register<BackgroundArt, bool>(nameof(IsMotionReduced));

    private static readonly StyledProperty<double> FadeProperty =
        AvaloniaProperty.Register<BackgroundArt, double>("Fade", defaultValue: 1d);

    private static readonly TimeSpan CrossFadeDuration = TimeSpan.FromMilliseconds(400);
    private IImage? _outgoing;

    static BackgroundArt()
    {
        AffectsRender<BackgroundArt>(
            SourceProperty,
            FocalXProperty,
            FocalYProperty,
            OverscanProperty,
            FadeProperty);
    }

    public BackgroundArt()
    {
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        Transitions = BuildTransitions(CrossFadeDuration);
    }

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public double FocalX
    {
        get => GetValue(FocalXProperty);
        set => SetValue(FocalXProperty, value);
    }

    public double FocalY
    {
        get => GetValue(FocalYProperty);
        set => SetValue(FocalYProperty, value);
    }

    public double Overscan
    {
        get => GetValue(OverscanProperty);
        set => SetValue(OverscanProperty, value);
    }

    public bool IsMotionReduced
    {
        get => GetValue(IsMotionReducedProperty);
        set => SetValue(IsMotionReducedProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SourceProperty)
        {
            OnSourceChanged(change.GetOldValue<IImage?>());
        }
        else if (change.Property == FadeProperty && change.GetNewValue<double>() >= 1)
        {

            _outgoing = null;
        }
        else if (change.Property == IsMotionReducedProperty)
        {
            Transitions = change.GetNewValue<bool>() ? null : BuildTransitions(CrossFadeDuration);
        }
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var progress = Math.Clamp(GetValue(FadeProperty), 0, 1);
        var overscan = IsMotionReduced ? 1 : Math.Max(1, Overscan);
        var drift = overscan - 1;

        if (_outgoing is { } previous && progress < 1)
        {
            var opacity = Source is null ? 1 - progress : 1 - (0.2 * progress);
            Draw(context, previous, bounds, opacity, 1 + (drift * (1 - progress)));
        }

        if (Source is { } current)
        {
            Draw(context, current, bounds, progress, 1 + (drift * progress));
        }
    }

    private void OnSourceChanged(IImage? previous)
    {
        _outgoing = previous;

        if (previous is null)
        {
            SetFadeWithoutTransition(1);
            return;
        }

        SetFadeWithoutTransition(0);
        SetValue(FadeProperty, 1d);
    }

    private void SetFadeWithoutTransition(double value)
    {
        var transitions = Transitions;
        Transitions = null;
        SetValue(FadeProperty, value);
        Transitions = transitions;
    }

    private static Transitions BuildTransitions(TimeSpan duration) => new()
    {
        new DoubleTransition
        {
            Property = FadeProperty,
            Duration = duration,
            Easing = new SplineEasing(0.42, 0, 0.58, 1),
        },
    };

    private void Draw(DrawingContext context, IImage image, Rect bounds, double opacity, double zoom)
    {
        var size = image.Size;
        if (size.Width <= 0 || size.Height <= 0 || opacity <= 0) return;

        var scale = Math.Max(bounds.Width / size.Width, bounds.Height / size.Height) * zoom;
        var width = size.Width * scale;
        var height = size.Height * scale;

        var destination = new Rect(
            (bounds.Width - width) * FocalX,
            (bounds.Height - height) * FocalY,
            width,
            height);

        using (context.PushOpacity(opacity))
        {
            context.DrawImage(image, new Rect(size), destination);
        }
    }
}

public static class ArtworkCache
{

    public const int WidthStep = 160;

    private const int MinWidth = 640;

    private const int MaxWidth = 2324;

    private const long BudgetBytes = 64L * 1024 * 1024;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Failed = new(StringComparer.Ordinal);

    private static long _bytes;
    private static long _hits;
    private static long _misses;
    private static long _clock;

    private sealed class Entry
    {
        public required Bitmap Bitmap { get; init; }

        public required long Bytes { get; init; }

        public long LastUsed { get; set; }
    }

    public static int Bucket(double width)
    {
        if (double.IsNaN(width) || width <= 0) return MinWidth;

        var stepped = (int)Math.Ceiling(width / WidthStep) * WidthStep;
        return Math.Clamp(stepped, MinWidth, MaxWidth);
    }

    public static Bitmap? GetEmbedded(Uri? source, int targetWidth)
    {
        if (source is null) return null;

        var key = Key(source, targetWidth);
        if (TryTake(key) is { } cached) return cached;

        lock (Gate)
        {
            if (Failed.Contains(key)) return null;
        }

        try
        {
            if (!AssetLoader.Exists(source)) return Reject(key, null);

            using var stream = AssetLoader.Open(source);
            return Store(key, Bitmap.DecodeToWidth(stream, targetWidth, BitmapInterpolationMode.HighQuality));
        }
        catch (Exception ex)
        {
            return Reject(key, ex);
        }
    }

    public static Bitmap? TryGetEmbedded(Uri? source, int targetWidth)
    {
        if (source is null) return null;
        return TryTake(Key(source, targetWidth));
    }

    public static async Task<Bitmap?> GetRemoteAsync(
        MediaFileCache mediaCache,
        Uri? source,
        int targetWidth,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mediaCache);
        if (source is null) return null;

        var key = Key(source, targetWidth);
        if (TryTake(key) is { } cached) return cached;

        lock (Gate)
        {
            if (Failed.Contains(key)) return null;
        }

        try
        {
            var path = await mediaCache
                .GetAsync(source.AbsoluteUri, MediaCacheKind.Image, cancellationToken)
                .ConfigureAwait(false);
            // 网络失败或清理缓存后的未命中仍允许下次请求重试。
            if (path is null) return null;

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 64 * 1024,
                useAsync: true);
            return Store(key, Bitmap.DecodeToWidth(stream, targetWidth, BitmapInterpolationMode.HighQuality));
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            return Reject(key, ex);
        }
    }

    public static async Task PreloadAsync(
        MediaFileCache mediaCache,
        IReadOnlyList<Uri> sources,
        int targetWidth,
        CancellationToken cancellationToken = default)
    {
        foreach (var source in sources)
        {
            if (cancellationToken.IsCancellationRequested) return;
            await GetRemoteAsync(mediaCache, source, targetWidth, cancellationToken).ConfigureAwait(false);
        }
    }

    public static (int Count, long Bytes, long Hits, long Misses) Snapshot()
    {
        lock (Gate)
        {
            return (Entries.Count, _bytes, _hits, _misses);
        }
    }

    public static void LogDiagnostics(string stage)
    {
        if (Environment.GetEnvironmentVariable("HL_ART_DIAG") != "1") return;

        try
        {
            var (count, bytes, hits, misses) = Snapshot();
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.Now:HH:mm:ss.fff} {stage} entries={count} decoded={bytes / 1024.0 / 1024.0:F2}MB hits={hits} misses={misses} managed={GC.GetTotalMemory(false) / 1024.0 / 1024.0:F1}MB workingset={Environment.WorkingSet / 1024.0 / 1024.0:F1}MB{Environment.NewLine}");

            File.AppendAllText(Path.Combine(Path.GetTempPath(), "hyperlauncher-art.log"), line);
        }
        catch (IOException)
        {

        }
    }

    private static string Key(Uri source, int targetWidth) =>
        string.Create(CultureInfo.InvariantCulture, $"{source.AbsoluteUri}|{targetWidth}");

    private static Bitmap? TryTake(string key)
    {
        lock (Gate)
        {
            if (!Entries.TryGetValue(key, out var entry)) return null;

            entry.LastUsed = ++_clock;
            _hits++;
            return entry.Bitmap;
        }
    }

    private static Bitmap Store(string key, Bitmap bitmap)
    {
        var size = bitmap.PixelSize;
        var bytes = (long)size.Width * size.Height * 4;

        lock (Gate)
        {
            _misses++;
            Entries[key] = new Entry { Bitmap = bitmap, Bytes = bytes, LastUsed = ++_clock };
            _bytes += bytes;
            Trim(key);
        }

        return bitmap;
    }

    private static Bitmap? Reject(string key, Exception? error)
    {
        lock (Gate)
        {
            Failed.Add(key);
        }

        if (error is not null) Trace.WriteLine($"[artwork] {key} failed: {error.Message}");
        return null;
    }

    private static void Trim(string keep)
    {
        while (_bytes > BudgetBytes && Entries.Count > 1)
        {
            string? oldest = null;
            var oldestUse = long.MaxValue;

            foreach (var (key, entry) in Entries)
            {
                if (string.Equals(key, keep, StringComparison.Ordinal)) continue;
                if (entry.LastUsed >= oldestUse) continue;

                oldest = key;
                oldestUse = entry.LastUsed;
            }

            if (oldest is null) return;

            _bytes -= Entries[oldest].Bytes;
            Entries.Remove(oldest);
        }
    }
}
