using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace HyperLauncher.Controls.Rendering;

/// <summary>
/// 在圆角范围内模糊已经绘制的画面，使用与静态和视频壁纸相同的渲染目标。
/// </summary>
public sealed class BackdropBlur : Control
{
    public static readonly StyledProperty<double> BlurRadiusProperty =
        AvaloniaProperty.Register<BackdropBlur, double>(nameof(BlurRadius), validate: IsValidRadius);

    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        Border.CornerRadiusProperty.AddOwner<BackdropBlur>();

    static BackdropBlur() => AffectsRender<BackdropBlur>(BlurRadiusProperty, CornerRadiusProperty);

    public double BlurRadius
    {
        get => GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    public CornerRadius CornerRadius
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

    private sealed class BlurOperation(Rect bounds, double blurRadius, CornerRadius cornerRadius) : ICustomDrawOperation
    {
        private readonly SKRoundRect _clip = CreateClip(bounds, cornerRadius);
        // 输出圆角裁剪不限制滤镜输入。按 CSS backdrop-filter 在控件边界镜像取样，避免引入页框像素。
        private readonly SKImageFilter _blur = SKImageFilter.CreateBlur((float)blurRadius, (float)blurRadius,
            SKShaderTileMode.Mirror, input: null, cropRect: SKRect.Create((float)bounds.Width, (float)bounds.Height));

        public Rect Bounds { get; } = bounds;
        private double BlurRadius { get; } = blurRadius;
        private CornerRadius CornerRadius { get; } = cornerRadius;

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

            var clipRect = _clip.Rect;
            var localClip = canvas.LocalClipBounds;
            var visible = SKRect.Intersect(clipRect, localClip);
            if (visible.IsEmpty) return;

            var isPartial = localClip.Left > clipRect.Left + 0.5f
                || localClip.Top > clipRect.Top + 0.5f
                || localClip.Right < clipRect.Right - 0.5f
                || localClip.Bottom < clipRect.Bottom - 0.5f;

            // 局部脏矩形重绘时，SaveLayer 的 Backdrop 仍会越过脏区读取上一帧残留的前景像素，
            // 从而在悬停行、滚动区或浮层边缘混出深色框线。直接对当前有效脏区做 Surface 切片快照再模糊，
            // 可在物理上隔绝脏区外的旧帧像素。
            if (lease.SkSurface is { } surface)
            {
                var matrix = canvas.TotalMatrix;
                var mappedControl = matrix.MapRect(clipRect);
                var deviceControl = SKRectI.Round(mappedControl);
                var deviceVisible = SKRectI.Intersect(deviceControl, canvas.DeviceClipBounds);

                if (!deviceVisible.IsEmpty)
                {
                    using var snapshot = surface.Snapshot(deviceVisible);
                    if (snapshot is not null)
                    {
                        var scaleX = MathF.Sqrt(matrix.ScaleX * matrix.ScaleX + matrix.SkewY * matrix.SkewY);
                        var scaleY = MathF.Sqrt(matrix.ScaleY * matrix.ScaleY + matrix.SkewX * matrix.SkewX);
                        if (scaleX <= 0) scaleX = 1;
                        if (scaleY <= 0) scaleY = 1;

                        var sigmaX = (float)BlurRadius * scaleX;
                        var sigmaY = (float)BlurRadius * scaleY;
                        var tileMode = isPartial ? SKShaderTileMode.Clamp : SKShaderTileMode.Mirror;
                        var padX = (float)Math.Ceiling(sigmaX * 3f);
                        var padY = (float)Math.Ceiling(sigmaY * 3f);
                        var drawRect = new SKRect(
                            deviceVisible.Left - padX,
                            deviceVisible.Top - padY,
                            deviceVisible.Right + padX,
                            deviceVisible.Bottom + padY);
                        using var shader = snapshot.ToShader(
                            tileMode,
                            tileMode,
                            SKMatrix.CreateTranslation(deviceVisible.Left, deviceVisible.Top));
                        using var blur = SKImageFilter.CreateBlur(sigmaX, sigmaY);
                        using var paint = new SKPaint
                        {
                            Shader = shader,
                            ImageFilter = blur,
                            Color = SKColors.White.WithAlpha((byte)Math.Round(opacity * 255)),
                        };

                        var restoreCount = canvas.Save();
                        try
                        {
                            canvas.ClipRoundRect(_clip, antialias: true);
                            canvas.ResetMatrix();
                            canvas.ClipRect(deviceVisible);
                            canvas.DrawRect(drawRect, paint);
                        }
                        finally
                        {
                            canvas.RestoreToCount(restoreCount);
                        }
                        return;
                    }
                }
            }

            using var fallbackPaint = opacity < 1
                ? new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(opacity * 255)) }
                : null;
            var layer = new SKCanvasSaveLayerRec { Bounds = clipRect, Backdrop = _blur, Paint = fallbackPaint };
            var fallbackRestore = canvas.Save();
            try
            {
                canvas.ClipRoundRect(_clip, antialias: true);
                canvas.SaveLayer(in layer);
            }
            finally
            {
                canvas.RestoreToCount(fallbackRestore);
            }
        }

        public void Dispose()
        {
            _blur.Dispose();
            _clip.Dispose();
        }

        private static SKRoundRect CreateClip(Rect bounds, CornerRadius cornerRadius)
        {
            var clip = new SKRoundRect();
            var rect = new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height);
            ReadOnlySpan<SKPoint> radii =
            [
                new((float)cornerRadius.TopLeft, (float)cornerRadius.TopLeft),
                new((float)cornerRadius.TopRight, (float)cornerRadius.TopRight),
                new((float)cornerRadius.BottomRight, (float)cornerRadius.BottomRight),
                new((float)cornerRadius.BottomLeft, (float)cornerRadius.BottomLeft),
            ];
            clip.SetRectRadii(rect, radii);
            return clip;
        }
    }
}
