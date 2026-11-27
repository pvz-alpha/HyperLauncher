using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HyperLauncher.Controls.Overlays;

public sealed class TooltipBubble : Decorator
{
    private const double ArrowSpace = 8;
    private const double ArrowSize = 12;
    private const double ArrowInset = ArrowSize * 0.1;
    private const double ArrowRadius = 3;
    private const double BodyRadius = 8;

    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        Border.BackgroundProperty.AddOwner<TooltipBubble>();

    public static readonly StyledProperty<Dock> ArrowSideProperty =
        AvaloniaProperty.Register<TooltipBubble, Dock>(nameof(ArrowSide), Dock.Bottom);

    private Geometry? _outline;

    static TooltipBubble()
    {
        AffectsMeasure<TooltipBubble>(ArrowSideProperty);
        AffectsRender<TooltipBubble>(BackgroundProperty, ArrowSideProperty);
    }

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public Dock ArrowSide
    {
        get => GetValue(ArrowSideProperty);
        set => SetValue(ArrowSideProperty, value);
    }

    private Thickness ArrowMargin => ArrowSide switch
    {
        Dock.Top => new Thickness(0, ArrowSpace, 0, 0),
        Dock.Left => new Thickness(ArrowSpace, 0, 0, 0),
        Dock.Right => new Thickness(0, 0, ArrowSpace, 0),
        _ => new Thickness(0, 0, 0, ArrowSpace)
    };

    protected override Size MeasureOverride(Size availableSize)
    {
        var margin = ArrowMargin;
        return base.MeasureOverride(availableSize.Deflate(margin)).Inflate(margin);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var body = new Rect(finalSize).Deflate(ArrowMargin);
        Child?.Arrange(body.Deflate(Padding));
        _outline = body.Width > 0 && body.Height > 0 ? CreateOutline(body) : null;
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        if (_outline is { } outline)
            context.DrawGeometry(Background, null, outline);
    }

    private CombinedGeometry CreateOutline(Rect body)
    {
        var center = ArrowSide switch
        {
            Dock.Top => new Point(body.Center.X, body.Top + ArrowInset),
            Dock.Left => new Point(body.Left + ArrowInset, body.Center.Y),
            Dock.Right => new Point(body.Right - ArrowInset, body.Center.Y),
            _ => new Point(body.Center.X, body.Bottom - ArrowInset)
        };
        var arrow = new RectangleGeometry(
            new Rect(center.X - ArrowSize / 2, center.Y - ArrowSize / 2, ArrowSize, ArrowSize), ArrowRadius, ArrowRadius)
        {
            Transform = new RotateTransform(45, center.X, center.Y),
        };

        // 合并后只绘制和投影一次，避免主体的阴影压在箭头根部。
        return new CombinedGeometry(GeometryCombineMode.Union, new RectangleGeometry(body, BodyRadius, BodyRadius), arrow);
    }
}
