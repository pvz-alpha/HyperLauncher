using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace HyperLauncher.Controls;

/// <summary>
/// 在圆角范围内模糊已经绘制的画面，使用与静态和视频壁纸相同的渲染目标。
/// </summary>
public sealed class BackdropBlur : Control
{
    public static readonly StyledProperty<double> BlurRadiusProperty =
        AvaloniaProperty.Register<BackdropBlur, double>(nameof(BlurRadius), validate: IsValidRadius);

    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<BackdropBlur, double>(nameof(CornerRadius), validate: IsValidRadius);

    static BackdropBlur() => AffectsRender<BackdropBlur>(BlurRadiusProperty, CornerRadiusProperty);

    public double BlurRadius
    {
        get => GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (BlurRadius > 0 && bounds.Width > 0 && bounds.Height > 0)
            context.Custom(new BlurOperation(bounds, BlurRadius, CornerRadius));
    }

    private static bool IsValidRadius(double radius) => radius >= 0 && double.IsFinite(radius);

    private sealed class BlurOperation(Rect bounds, double blurRadius, double cornerRadius) : ICustomDrawOperation
    {
        private readonly SKRect _rect = new(0, 0, (float)bounds.Width, (float)bounds.Height);
        private readonly SKImageFilter _blur = SKImageFilter.CreateBlur((float)blurRadius, (float)blurRadius, SKShaderTileMode.Clamp);

        public Rect Bounds { get; } = bounds;
        private double BlurRadius { get; } = blurRadius;
        private double CornerRadius { get; } = cornerRadius;

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => other is BlurOperation operation &&
            Bounds == operation.Bounds && BlurRadius == operation.BlurRadius && CornerRadius == operation.CornerRadius;

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature feature)
                return;

            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            var opacity = Math.Clamp(lease.CurrentOpacity, 0, 1);
            if (opacity <= 0) return;

            using var clip = new SKRoundRect(_rect, (float)CornerRadius, (float)CornerRadius);
            using var paint = opacity < 1 ? new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(opacity * 255)) } : null;
            var layer = new SKCanvasSaveLayerRec { Bounds = _rect, Backdrop = _blur, Paint = paint };
            var restoreCount = canvas.Save();
            try
            {
                canvas.ClipRoundRect(clip, antialias: true);
                canvas.SaveLayer(in layer);
            }
            finally
            {
                canvas.RestoreToCount(restoreCount);
            }
        }

        public void Dispose() => _blur.Dispose();
    }
}
