using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;

namespace HyperLauncher.Controls;

/// <summary>整条媒体栏共用一个随指针移动的悬停高亮。</summary>
public sealed class MediaRailHighlight : Control
{
    private const double Diameter = 30;
    private const double BackdropRedrawPadding = 20;
    private static readonly BoxShadows HoverShadow = BoxShadows.Parse("0 2 8.66 0 #8C000000");

    private static readonly StyledProperty<double> HighlightOpacityProperty =
        AvaloniaProperty.Register<MediaRailHighlight, double>("HighlightOpacity");

    private Point _center;
    private bool _hovered;

    static MediaRailHighlight() => AffectsRender<MediaRailHighlight>(HighlightOpacityProperty);

    public void Hover(Point? center, TimeSpan duration)
    {
        if (center is { } next && _center != next)
        {
            Transitions = null;
            SetValue(HighlightOpacityProperty, 0);
            _center = next;
        }

        _hovered = center.HasValue;
        Transitions = duration == TimeSpan.Zero ? null :
        [
            new DoubleTransition
            {
                Property = HighlightOpacityProperty,
                Duration = duration,
                Easing = new SplineEasing(0.4, 0, 0.2, 1)
            }
        ];
        SetValue(HighlightOpacityProperty, _hovered ? 1 : 0);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        // 局部重绘时 Skia 仍会从更新范围外取样。范围必须覆盖整个玻璃层和 6px 模糊核的外沿。
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size).Inflate(BackdropRedrawPadding));

        var opacity = GetValue(HighlightOpacityProperty);
        if (!_hovered && opacity <= 0) return;

        var circle = new Rect(_center.X - Diameter / 2, _center.Y - Diameter / 2, Diameter, Diameter);
        var fill = new SolidColorBrush(Colors.White, opacity * 0.25);
        context.DrawRectangle(fill, null, circle, Diameter / 2, Diameter / 2, _hovered ? HoverShadow : default);
    }
}
