using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace HyperLauncher.Controls.Home;

/// <summary>整条媒体栏共用一个随指针移动的悬停高亮。</summary>
public sealed class MediaRailHighlight : Control
{
    private const double Diameter = 30;
    private const double BackdropRedrawPadding = 20;
    private static readonly BoxShadows HoverShadow = BoxShadows.Parse("0 2 8.66 0 #8C000000");
    private static readonly IBrush HoverFill = new ImmutableSolidColorBrush(Colors.White, 0.25);

    private static readonly StyledProperty<double> HighlightOpacityProperty =
        AvaloniaProperty.Register<MediaRailHighlight, double>("HighlightOpacity");

    private Point _center;
    private TimeSpan _duration;

    static MediaRailHighlight() => AffectsRender<MediaRailHighlight>(HighlightOpacityProperty);

    public void Hover(Point? center, TimeSpan duration)
    {
        if (center is { } next && _center != next)
        {
            Transitions = null;
            SetValue(HighlightOpacityProperty, 0);
            _center = next;
        }

        if (Transitions is null || _duration != duration)
        {
            _duration = duration;
            Transitions = duration == TimeSpan.Zero ? null :
            [
                new DoubleTransition
                {
                    Property = HighlightOpacityProperty,
                    Duration = duration,
                    Easing = new SplineEasing(0.4, 0, 0.2, 1)
                }
            ];
        }
        SetValue(HighlightOpacityProperty, center.HasValue ? 1 : 0);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        // 局部重绘时 Skia 仍会从更新范围外取样。范围必须覆盖整个玻璃层和 6px 模糊核的外沿。
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size).Inflate(BackdropRedrawPadding));

        var opacity = GetValue(HighlightOpacityProperty);
        if (opacity <= 0) return;

        var circle = new Rect(_center.X - Diameter / 2, _center.Y - Diameter / 2, Diameter, Diameter);
        using var fade = context.PushOpacity(opacity);
        context.DrawRectangle(HoverFill, null, circle, Diameter / 2, Diameter / 2, HoverShadow);
    }
}
