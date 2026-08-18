using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using HyperLauncher.Composition;
using HyperLauncher.Controls;
using HyperLauncher.ViewModels;

namespace HyperLauncher.Views.Pages;

public partial class GameHomeView : UserControl
{
    private static readonly TimeSpan ResizeSettle = TimeSpan.FromMilliseconds(120);

    private const double BackgroundAspectRatio = 5d / 3d;
    private const double BackgroundOverscan = 1.027;
    private const double DecodeQualityMargin = 1.1;

    private readonly GameHomeViewModel? _model;

    private IDisposable? _layoutWatch;
    private string? _openedVideoSource;

    public GameHomeView()
    {
        InitializeComponent();

        _model = AppHost.Get<GameHomeViewModel>();
        Root.DataContext = _model;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (_model is null) return;

        _model.Activator.Activate();

        var topLevel = TopLevel.GetTopLevel(this);
        var renderScaling = topLevel is null
            ? Signal.Emit(1d)
            : Signal
                .FromEventPattern(
                    handler => topLevel.ScalingChanged += handler,
                    handler => topLevel.ScalingChanged -= handler)
                .Select(_ => topLevel.RenderScaling)
                .StartWith(topLevel.RenderScaling);

        _layoutWatch = this.GetObservable(BoundsProperty)
            .CombineLatest(renderScaling, static (bounds, scaling) => (bounds, scaling))
            .DistinctUntilChanged()
            .Throttle(ResizeSettle, AvaloniaScheduler.Instance)
            .Subscribe(layout =>
            {
                _model.DisplayWidth = layout.bounds.Width;
                _model.ArtworkWidth = RequiredArtworkWidth(layout.bounds, layout.scaling);
            });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _layoutWatch?.Dispose();
        _layoutWatch = null;

        _model?.Activator.Deactivate();

        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackgroundVideoOpening(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player) return;

        _openedVideoSource = null;
        SetVideoOpacityWithoutTransition(player, 0);
    }

    private void OnBackgroundVideoOpened(object? sender, EventArgs e)
    {
        if (sender is FfmpegVideoSurface player) _openedVideoSource = player.Source;
    }

    private void OnBackgroundVideoFirstFramePresented(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_model?.ShowDynamicWallpaper != true ||
                !VideoSourcesEqual(player.Source, _model.BackgroundVideoSource))
            {
                return;
            }

            if (_model.IsMotionReduced)
            {
                SetVideoOpacityWithoutTransition(player, 1);
                return;
            }

            player.Opacity = 1;
        });
    }

    private void OnBackgroundVideoFailed(object? sender, EventArgs e)
    {
        if (sender is FfmpegVideoSurface player)
            _model?.TryRecoverFromCachedVideoFailure(player.Source);
    }

    private void OnBackgroundVideoEnded(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player || _model?.ShowDynamicWallpaper != true) return;
        if (!player.IsEnded) return;
        if (!VideoSourcesEqual(_openedVideoSource, _model.BackgroundVideoSource)) return;

        if (_model.TryUseCachedVideoAtLoopBoundary()) return;

        player.Play();
    }

    private static void SetVideoOpacityWithoutTransition(FfmpegVideoSurface player, double opacity)
    {
        var transitions = player.Transitions;
        player.Transitions = null;
        player.Opacity = opacity;
        player.Transitions = transitions;
    }

    private static bool VideoSourcesEqual(string? opened, string? current)
    {
        if (string.Equals(opened, current, StringComparison.Ordinal)) return true;
        if (string.IsNullOrWhiteSpace(opened) || string.IsNullOrWhiteSpace(current)) return false;

        if (!Uri.TryCreate(opened, UriKind.Absolute, out var openedUri) ||
            !Uri.TryCreate(current, UriKind.Absolute, out var currentUri))
        {
            return string.Equals(opened, current, StringComparison.OrdinalIgnoreCase);
        }

        if (openedUri.IsFile && currentUri.IsFile)
        {
            return string.Equals(
                openedUri.LocalPath,
                currentUri.LocalPath,
                StringComparison.OrdinalIgnoreCase);
        }

        return openedUri.Equals(currentUri);
    }

    private static double RequiredArtworkWidth(Rect bounds, double renderScaling)
    {
        var coverWidth = Math.Max(bounds.Width, bounds.Height * BackgroundAspectRatio);
        return coverWidth * Math.Max(1, renderScaling) * BackgroundOverscan * DecodeQualityMargin;
    }
}