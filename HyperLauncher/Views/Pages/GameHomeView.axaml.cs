using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using HyperLauncher.Composition;
using HyperLauncher.Controls;
using HyperLauncher.ViewModels;

namespace HyperLauncher.Views.Pages;

public partial class GameHomeView : UserControl
{
    private static readonly TimeSpan ResizeSettle = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan VideoFadeInDuration = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan VideoFadeOutDuration = TimeSpan.FromMilliseconds(300);

    private const double BackgroundAspectRatio = 5d / 3d;
    private const double BackgroundOverscan = 1.027;
    private const double DecodeQualityMargin = 1.1;

    private readonly GameHomeViewModel? _model;
    private readonly Control _footerArea;
    private readonly Control _hotspotArea;
    private readonly MediaRail _mediaRailArea;

    private IDisposable? _layoutWatch;
    private string? _openedVideoSource;
    private int _presentationGeneration;

    public GameHomeView()
    {
        InitializeComponent();

        _footerArea = FooterArea;
        _hotspotArea = HotspotArea;
        _mediaRailArea = MediaRailArea;
        _model = AppHost.Get<GameHomeViewModel>();
        Root.DataContext = _model;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (_model is null) return;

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

        _model.PresentationChanging += OnPresentationChanging;
        _model.PresentationPrepared += OnPresentationPrepared;
        _model.Activator.Activate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Interlocked.Increment(ref _presentationGeneration);
        _layoutWatch?.Dispose();
        _layoutWatch = null;
        if (_model is not null)
        {
            _model.PresentationChanging -= OnPresentationChanging;
            _model.PresentationPrepared -= OnPresentationPrepared;
        }
        SetContentMotion(hidden: false, animate: false);

        if (_model is not null)
        {
            _model.Activator.Deactivate();
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackgroundVideoOpening(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player) return;

        _openedVideoSource = null;
        SetVideoTransition(player, VideoFadeInDuration);
        SetVideoOpacityWithoutTransition(player, 0);
    }

    private void OnBackgroundVideoOpened(object? sender, EventArgs e)
    {
        if (sender is FfmpegVideoSurface player) _openedVideoSource = player.Source;
    }

    private void OnBackgroundVideoClosing(object? sender, EventArgs e)
    {
        if (sender is not FfmpegVideoSurface player) return;

        if (Motion.IsReduced(_model?.IsMotionReduced ?? false))
        {
            SetVideoOpacityWithoutTransition(player, 0);
            return;
        }

        SetVideoTransition(player, VideoFadeOutDuration);
        player.Opacity = 0;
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

            SetVideoTransition(player, VideoFadeInDuration);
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

    private static void SetVideoTransition(FfmpegVideoSurface player, TimeSpan duration)
    {
        player.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = duration,
                Easing = new SplineEasing(0.42, 0, 0.58, 1),
            },
        };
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

    private void OnPresentationChanging(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _presentationGeneration);
        _mediaRailArea.CloseFlyouts();
        SetContentMotion(hidden: true, animate: false);
    }

    private void OnPresentationPrepared(object? sender, EventArgs e)
    {
        var generation = Volatile.Read(ref _presentationGeneration);
        if (Motion.IsReduced(_model?.IsMotionReduced ?? false))
        {
            SetContentMotion(hidden: false, animate: false);
            return;
        }

        // 下一渲染拍再提交目标值，确保绑定刷新前隐藏起点已经生效。
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != Volatile.Read(ref _presentationGeneration)) return;
            SetContentMotion(hidden: false, animate: true);
        }, DispatcherPriority.Render);
    }

    private void SetContentMotion(bool hidden, bool animate)
    {
        SetMotionState(_footerArea, 0, 20, hidden, animate);
        SetMotionState(_hotspotArea, 0, 20, hidden, animate);
        SetMotionState(_mediaRailArea, 20, 0, hidden, animate);
    }

    private static void SetMotionState(
        Control? target,
        double offsetX,
        double offsetY,
        bool hidden,
        bool animate)
    {
        if (target is null) return;

        var transitions = target.Transitions;
        if (!animate) target.Transitions = null;

        target.Opacity = hidden ? 0 : 1;
        target.IsHitTestVisible = !hidden;
        target.IsEnabled = !hidden;
        target.RenderTransform = hidden
            ? Translate(offsetX, offsetY)
            : TransformOperations.Identity;

        if (!animate) target.Transitions = transitions;
    }

    private static TransformOperations Translate(double x, double y)
    {
        var builder = TransformOperations.CreateBuilder(1);
        builder.AppendTranslate(x, y);
        return builder.Build();
    }

    private static double RequiredArtworkWidth(Rect bounds, double renderScaling)
    {
        var coverWidth = Math.Max(bounds.Width, bounds.Height * BackgroundAspectRatio);
        return coverWidth * Math.Max(1, renderScaling) * BackgroundOverscan * DecodeQualityMargin;
    }
}
