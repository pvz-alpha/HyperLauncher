using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HyperLauncher.Controls;

public sealed class StatGauge : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<StatGauge, double>(nameof(Value));

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<StatGauge, double>(nameof(Maximum), defaultValue: 1d);

    public static readonly StyledProperty<bool> IsUnknownProperty =
        AvaloniaProperty.Register<StatGauge, bool>(nameof(IsUnknown));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<StatGauge, IBrush?>(nameof(Fill));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<StatGauge, IBrush?>(nameof(Track));

    public static readonly StyledProperty<int> TickCountProperty =
        AvaloniaProperty.Register<StatGauge, int>(nameof(TickCount));

    public static readonly StyledProperty<IBrush?> TickBrushProperty =
        AvaloniaProperty.Register<StatGauge, IBrush?>(nameof(TickBrush));

    public static readonly StyledProperty<double> BarHeightProperty =
        AvaloniaProperty.Register<StatGauge, double>(nameof(BarHeight), defaultValue: 4d);

    static StatGauge()
    {
        AffectsRender<StatGauge>(
            ValueProperty,
            MaximumProperty,
            IsUnknownProperty,
            FillProperty,
            TrackProperty,
            TickCountProperty,
            TickBrushProperty,
            BarHeightProperty);

        AffectsMeasure<StatGauge>(BarHeightProperty);
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public bool IsUnknown
    {
        get => GetValue(IsUnknownProperty);
        set => SetValue(IsUnknownProperty, value);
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

    public int TickCount
    {
        get => GetValue(TickCountProperty);
        set => SetValue(TickCountProperty, value);
    }

    public IBrush? TickBrush
    {
        get => GetValue(TickBrushProperty);
        set => SetValue(TickBrushProperty, value);
    }

    public double BarHeight
    {
        get => GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(width, BarHeight);
    }

    public override void Render(DrawingContext context)
    {
        var height = Math.Min(BarHeight, Bounds.Height);
        var width = Bounds.Width;
        if (width <= 0 || height <= 0) return;

        var radius = height / 2;
        var top = (Bounds.Height - height) / 2;

        if (Track is { } track)
        {
            using (context.PushOpacity(IsUnknown ? 0.5 : 1))
            {
                context.DrawRectangle(track, null, new RoundedRect(
                    new Rect(0, top, width, height), radius));
            }
        }

        if (IsUnknown) return;

        var max = Maximum;
        var ratio = max > 0 ? Math.Clamp(Value / max, 0, 1) : 0;
        var filled = width * ratio;

        if (Fill is { } fill && filled > 0)
        {

            var drawn = Math.Max(filled, height);
            context.DrawRectangle(fill, null, new RoundedRect(
                new Rect(0, top, Math.Min(drawn, width), height), radius));
        }

        DrawTicks(context, width, top, height);
    }

    private void DrawTicks(DrawingContext context, double width, double top, double height)
    {
        var ticks = TickCount;
        if (ticks <= 1 || TickBrush is not { } brush) return;

        var spacing = width / ticks;
        if (spacing < 4) return;

        for (var i = 1; i < ticks; i++)
        {
            var x = spacing * i;
            context.FillRectangle(brush, new Rect(x - 0.5, top, 1, height));
        }
    }
}
