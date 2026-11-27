using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

using HyperLauncher.Presentation;
namespace HyperLauncher.Controls.Games;

/// <summary>
/// 进度值的补间器。官方用 framer-motion 补间（按钮圆环 300ms、浮窗进度条 200ms）；
/// 进度回退（换阶段从头开始）时直接跳到新值，避免倒着走一圈。
/// </summary>
internal sealed class RatioAnimator(Control owner, TimeSpan duration)
{
    private double _from;
    private double _target;
    private TimeSpan? _startedAt;
    private bool _frameRequested;

    public double Shown { get; private set; }

    public void SetTarget(double target, bool animate)
    {
        target = double.IsFinite(target) ? Math.Clamp(target, 0, 1) : 0;
        if (target.Equals(_target) && _startedAt is null && Shown.Equals(target)) return;

        _target = target;
        if (!animate || target < Shown || TopLevel.GetTopLevel(owner) is null)
        {
            Shown = target;
            _startedAt = null;
            owner.InvalidateVisual();
            return;
        }

        _from = Shown;
        _startedAt = null;
        RequestFrame();
    }

    private void RequestFrame()
    {
        if (_frameRequested || TopLevel.GetTopLevel(owner) is not { } topLevel) return;
        _frameRequested = true;
        topLevel.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan now)
    {
        _frameRequested = false;
        _startedAt ??= now;

        var t = Math.Clamp((now - _startedAt.Value).TotalMilliseconds / duration.TotalMilliseconds, 0, 1);
        // framer-motion 默认 easeOut：cubic-bezier(0, 0, 0.58, 1) 近似为三次缓出。
        var eased = 1 - Math.Pow(1 - t, 3);
        Shown = _from + (_target - _from) * eased;
        owner.InvalidateVisual();

        if (t < 1) RequestFrame();
        else _startedAt = null;
    }
}

/// <summary>
/// 主按钮与预下载按钮图标外的 26px 进度环：r=12、线宽 2，轨道 20% 不透明度，从 12 点方向顺时针增长。
/// </summary>
public sealed class ActionProgressRing : Control
{
    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<ActionProgressRing, double>(nameof(Ratio));

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<ActionProgressRing, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<bool> IsMotionReducedProperty =
        AvaloniaProperty.Register<ActionProgressRing, bool>(nameof(IsMotionReduced));

    public static readonly StyledProperty<double> RingRadiusProperty =
        AvaloniaProperty.Register<ActionProgressRing, double>(nameof(RingRadius), 12);

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<ActionProgressRing, double>(nameof(StrokeThickness), 2);

    public static readonly StyledProperty<double> TrackOpacityProperty =
        AvaloniaProperty.Register<ActionProgressRing, double>(nameof(TrackOpacity), 0.2);

    private readonly RatioAnimator _animator;

    static ActionProgressRing() => AffectsRender<ActionProgressRing>(
        StrokeProperty, RingRadiusProperty, StrokeThicknessProperty, TrackOpacityProperty);

    public ActionProgressRing()
    {
        _animator = new RatioAnimator(this, TimeSpan.FromMilliseconds(300));
        Width = 26;
        Height = 26;
    }

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public bool IsMotionReduced
    {
        get => GetValue(IsMotionReducedProperty);
        set => SetValue(IsMotionReducedProperty, value);
    }

    public double RingRadius
    {
        get => GetValue(RingRadiusProperty);
        set => SetValue(RingRadiusProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public double TrackOpacity
    {
        get => GetValue(TrackOpacityProperty);
        set => SetValue(TrackOpacityProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RatioProperty)
            _animator.SetTarget(Ratio, animate: !Motion.IsReduced(IsMotionReduced));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 重新挂载（换游戏、换阶段）时直接显示当前值，与官方按 step 重建圆环一致。
        _animator.SetTarget(Ratio, animate: false);
    }

    public override void Render(DrawingContext context)
    {
        if (Stroke is not { } stroke) return;

        var radius = RingRadius;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        using (context.PushOpacity(TrackOpacity))
            context.DrawEllipse(null, new Pen(stroke, StrokeThickness), center, radius, radius);

        var ratio = _animator.Shown;
        if (ratio <= 0) return;

        var pen = new Pen(stroke, StrokeThickness, lineCap: PenLineCap.Round);
        if (ratio >= 0.9999)
        {
            context.DrawEllipse(null, pen, center, radius, radius);
            return;
        }

        var angle = ratio * Math.PI * 2;
        var start = new Point(center.X, center.Y - radius);
        var end = new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(start, isFilled: false);
            g.ArcTo(end, new Size(radius, radius), 0, isLargeArc: ratio > 0.5, SweepDirection.Clockwise);
            g.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, pen, geometry);
    }
}

/// <summary>
/// 下载浮窗进度条：8px 高、18px 圆角的 10% 白色轨道，内衬 3px 宽、旋转 15° 的斜纹（间隔 3px，左右内边距 4px），
/// 主题色填充从左侧滑入并带 12px 暗色光晕。对照官方 <c>#progress-bar</c>。
/// </summary>
public sealed class HatchedProgressBar : Control
{
    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<HatchedProgressBar, double>(nameof(Ratio));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<HatchedProgressBar, IBrush?>(nameof(Fill));

    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)).ToImmutable();
    private static readonly IBrush StripeBrush = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)).ToImmutable();
    private static readonly BoxShadows Glow = BoxShadows.Parse("0 0 12 3 #5918171A");

    private const double StripeWidth = 3;
    private const double StripeGap = 3;
    private const double StripeHeight = 10;
    private const double PaddingX = 4;
    private const double PaddingY = 2;

    private readonly RatioAnimator _animator;
    private StreamGeometry? _stripes;
    private Size _stripesFor;

    static HatchedProgressBar() => AffectsRender<HatchedProgressBar>(FillProperty);

    public HatchedProgressBar()
    {
        _animator = new RatioAnimator(this, TimeSpan.FromMilliseconds(200));
        Height = 8;
    }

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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RatioProperty) _animator.SetTarget(Ratio, animate: true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 浮窗每次打开都是新的弹层，官方首帧不做动画（transition duration 0）。
        _animator.SetTarget(Ratio, animate: false);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var radius = height / 2;
        var track = new RoundedRect(new Rect(0, 0, width, height), radius);
        context.DrawRectangle(TrackBrush, null, track);

        using (context.PushClip(new Rect(PaddingX, PaddingY, Math.Max(0, width - PaddingX * 2), Math.Max(0, height - PaddingY * 2))))
            context.DrawGeometry(StripeBrush, null, StripesFor(Bounds.Size));

        if (Fill is not { } fill || _animator.Shown <= 0) return;

        // 官方填充条与轨道等宽，用 translateX(-100% + p%) 滑入；圆角裁剪让前沿呈弧形。
        var offset = width * (_animator.Shown - 1);
        using (context.PushClip(track))
            context.DrawRectangle(fill, null, new RoundedRect(new Rect(offset, 0, width, height), radius), Glow);
    }

    private StreamGeometry StripesFor(Size size)
    {
        if (_stripes is not null && _stripesFor == size) return _stripes;

        // 3px×10px 的竖条绕中心旋转 15°，即上下各水平偏移 5·tan15°。
        var skew = StripeHeight / 2 * Math.Tan(15 * Math.PI / 180);
        var centerY = size.Height / 2;
        var top = centerY - StripeHeight / 2;
        var bottom = centerY + StripeHeight / 2;
        var count = Math.Max(50, (int)Math.Floor((size.Width - 8 + 3) / 6));

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            for (var i = 0; i < count; i++)
            {
                var cx = PaddingX + i * (StripeWidth + StripeGap) + StripeWidth / 2;
                if (cx - StripeWidth > size.Width) break;
                g.BeginFigure(new Point(cx - StripeWidth / 2 + skew, top), isFilled: true);
                g.LineTo(new Point(cx + StripeWidth / 2 + skew, top));
                g.LineTo(new Point(cx + StripeWidth / 2 - skew, bottom));
                g.LineTo(new Point(cx - StripeWidth / 2 - skew, bottom));
                g.EndFigure(isClosed: true);
            }
        }

        _stripes = geometry;
        _stripesFor = size;
        return geometry;
    }
}
