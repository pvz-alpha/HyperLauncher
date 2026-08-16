using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.FFmpegVideoPlayer;
using HyperLauncher.ViewModels;
using ReactiveUI;

namespace HyperLauncher.Views.Pages;

public partial class GameHomeView : UserControl
{
    private static readonly TimeSpan ResizeSettle = TimeSpan.FromMilliseconds(120);

    private const double BackgroundAspectRatio = 5d / 3d;
    private const double BackgroundOverscan = 1.027;
    private const double DecodeQualityMargin = 1.1;

    private readonly GameHomeViewModel? _model;

    private IDisposable? _layoutWatch;

    public GameHomeView()
    {
        InitializeComponent();

        _model = new GameHomeViewModel();
        Root.DataContext = _model;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (_model is null) return;

        _model.Activator.Activate();

        var topLevel = TopLevel.GetTopLevel(this);
        var renderScaling = topLevel is null
            ? Observable.Return(1d)
            : Observable
                .FromEventPattern(
                    handler => topLevel.ScalingChanged += handler,
                    handler => topLevel.ScalingChanged -= handler)
                .Select(_ => topLevel.RenderScaling)
                .StartWith(topLevel.RenderScaling);

        _layoutWatch = this.GetObservable(BoundsProperty)
            .CombineLatest(renderScaling, static (bounds, scaling) => (bounds, scaling))
            .DistinctUntilChanged()
            .Throttle(ResizeSettle, RxSchedulers.MainThreadScheduler)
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

    private void OnBackgroundVideoEnded(object? sender, EventArgs e)
    {
        if (sender is not VideoPlayerControl player || _model?.ShowDynamicWallpaper != true) return;

        player.Seek(0);
        player.Play();
    }

    private static double RequiredArtworkWidth(Rect bounds, double renderScaling)
    {
        var coverWidth = Math.Max(bounds.Width, bounds.Height * BackgroundAspectRatio);
        return coverWidth * Math.Max(1, renderScaling) * BackgroundOverscan * DecodeQualityMargin;
    }

}
