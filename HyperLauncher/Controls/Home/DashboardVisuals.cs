using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HyperLauncher.Controls.Home;

/// <summary>按素材的原始 SVG 坐标绘制，避免遮罩外的路径撑大测量范围。</summary>
public sealed class DashboardVector : Control
{
    public static readonly StyledProperty<DrawingImage?> SourceProperty =
        AvaloniaProperty.Register<DashboardVector, DrawingImage?>(nameof(Source));

    static DashboardVector() => AffectsRender<DashboardVector>(SourceProperty);

    public DrawingImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        using var clip = context.PushClip(new Rect(Bounds.Size));
        Source?.Drawing?.Draw(context);
    }
}

public sealed class DashboardTaskBar : Control
{
    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<DashboardTaskBar, double>(nameof(Ratio));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<DashboardTaskBar, IBrush?>(nameof(Fill));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<DashboardTaskBar, IBrush?>(nameof(Track));

    public static readonly StyledProperty<double> RevealProperty =
        AvaloniaProperty.Register<DashboardTaskBar, double>(nameof(Reveal), 1d);

    static DashboardTaskBar() =>
        AffectsRender<DashboardTaskBar>(RatioProperty, RevealProperty, FillProperty, TrackProperty);

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public double Reveal
    {
        get => GetValue(RevealProperty);
        set => SetValue(RevealProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var radius = Bounds.Height / 2;
        var track = new Rect(Bounds.Size);
        context.DrawRectangle(Track, null, track, radius, radius);

        var width = track.Width * Math.Clamp(Ratio, 0, 1) * Math.Clamp(Reveal, 0, 1);
        if (width > 0)
        {
            var fillRadius = Math.Min(radius, width / 2);
            context.DrawRectangle(Fill, null, new Rect(0, 0, width, track.Height), fillRadius, fillRadius);
        }
    }
}
