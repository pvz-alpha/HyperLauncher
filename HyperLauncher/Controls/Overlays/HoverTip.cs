using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace HyperLauncher.Controls.Overlays;

internal sealed class HoverTip
{
    private static readonly ConditionalWeakTable<Control, HoverTip> Tips = new();

    private readonly Control _owner;
    private readonly TextBlock _text;
    private readonly TooltipBubble _bubble;
    private readonly Border _surface;
    private readonly HoverPopup _popup;
    private WindowBase? _window;
    private bool _tracksHover;

    private HoverTip(Control owner)
    {
        _owner = owner;
        _text = new TextBlock
        {
            FontSize = 13,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Application.Current?.FindResource("HlTooltipForegroundBrush") as IBrush,
        };
        _bubble = new TooltipBubble { Child = _text };
        _surface = new Border { Child = _bubble };
        _popup = new HoverPopup
        {
            Child = _surface,
            PlacementTarget = owner,
            PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.SlideX | PopupPositionerConstraintAdjustment.SlideY,
            ShouldUseOverlayLayer = true,
            IsHitTestVisible = false
        };
        ((ISetLogicalParent)_popup).SetParent(owner);
        _popup.Closed += OnPopupClosed;
        owner.DetachedFromVisualTree += (_, _) => _popup.Dismiss();
    }

    public static void UseForTextTips() => ToolTip.TipProperty.Changed.AddClassHandler<Control>(OnTipChanged);

    public static void SetText(Control owner, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            if (Tips.TryGetValue(owner, out var tip)) tip._popup.IsShown = false;
            return;
        }

        Tips.GetValue(owner, static control => new HoverTip(control)).Show(text);
    }

    public static void Dismiss(Control owner)
    {
        if (Tips.TryGetValue(owner, out var tip)) tip._popup.Dismiss();
    }

    private static void OnTipChanged(Control owner, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.NewValue is string text)
        {
            var tip = Tips.GetValue(owner, static control => new HoverTip(control));
            tip.TrackHover();
            if (owner.IsPointerOver || tip._popup.IsShown) SetText(owner, text);
        }
        else if (Tips.TryGetValue(owner, out var tip))
        {
            tip._popup.IsShown = false;
            if (args.NewValue is not null) owner.ClearValue(ToolTip.ServiceEnabledProperty);
        }
    }

    private void TrackHover()
    {
        // 保留 ToolTip.Tip 作为自动化帮助文字，绘制交由支持退场的浮层。
        ToolTip.SetServiceEnabled(_owner, false);
        if (_tracksHover) return;
        _tracksHover = true;
        _owner.PointerEntered += (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Touch) SetText(_owner, ToolTip.GetTip(_owner) as string);
        };
        _owner.PointerExited += (_, _) => _popup.IsShown = false;
        _owner.LostFocus += (_, _) =>
        {
            if (!_owner.IsPointerOver) _popup.IsShown = false;
        };
    }

    private void Show(string text)
    {
        if (!_owner.IsEffectivelyVisible || (!_owner.IsEffectivelyEnabled && !ToolTip.GetShowOnDisabled(_owner))) return;
        if (TopLevel.GetTopLevel(_owner) is not { } root) return;
        _text.Text = text;
        if (_popup.IsShown) return;

        var placement = ToolTip.GetPlacement(_owner);
        if (placement == PlacementMode.Pointer)
        {
            var bottom = _owner.TranslatePoint(new Point(0, _owner.Bounds.Height), root);
            placement = bottom is { Y: var y } && root.ClientSize.Height - y < 64 ? PlacementMode.Top : PlacementMode.Bottom;
        }

        _bubble.ArrowSide = placement switch
        {
            PlacementMode.Bottom => Dock.Top,
            PlacementMode.Left => Dock.Right,
            PlacementMode.Right => Dock.Left,
            _ => Dock.Bottom
        };
        // Popup 直接承载的控件不保留外边距，留白由外层容器提供。
        _surface.Padding = _bubble.ArrowSide is Dock.Left or Dock.Right ? new Thickness(12) : new Thickness(12, 8, 12, 14);
        _popup.Placement = placement;
        _popup.HorizontalOffset = ToolTip.GetHorizontalOffset(_owner);
        _popup.VerticalOffset = _owner.IsSet(ToolTip.VerticalOffsetProperty)
            ? ToolTip.GetVerticalOffset(_owner) : placement == PlacementMode.Top ? 10 : 0;
        _popup.IsShown = true;
        _owner.LayoutUpdated -= OnOwnerLayoutUpdated;
        _owner.LayoutUpdated += OnOwnerLayoutUpdated;
        if (_window is null && _popup.IsOpen && root is WindowBase window)
        {
            _window = window;
            window.Deactivated += OnWindowDeactivated;
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => _popup.Dismiss();

    private void OnOwnerLayoutUpdated(object? sender, EventArgs e)
    {
        if (!_owner.IsEffectivelyVisible || (!_owner.IsEffectivelyEnabled && !ToolTip.GetShowOnDisabled(_owner)))
            _popup.Dismiss();
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        _owner.LayoutUpdated -= OnOwnerLayoutUpdated;
        if (_window is not { } window) return;
        window.Deactivated -= OnWindowDeactivated;
        _window = null;
    }
}
