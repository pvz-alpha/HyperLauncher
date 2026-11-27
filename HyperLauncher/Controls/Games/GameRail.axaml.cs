using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.ViewModels.Games;
using HyperLauncher.Composition;

namespace HyperLauncher.Controls.Games;

/// <summary>
/// 左侧游戏栏视图；纵向排序与全部游戏页共用 <see cref="ReorderGesture"/>，避免两套手势语义漂移。
/// </summary>
public partial class GameRail : UserControl
{
    private readonly ReorderGesture _reorder;
    private readonly GameRailViewModel _viewModel;
    private IDisposable? _activation;

    public GameRail()
    {
        InitializeComponent();

        _viewModel = AppHost.Get<GameRailViewModel>();
        DataContext = _viewModel;

        _reorder = new ReorderGesture(
            surface: TileSurface,
            orientation: Orientation.Vertical,
            count: () => _viewModel.Games.Count,
            containerAt: index => Tiles.ContainerFromIndex(index),
            indicator: ShowIndicator,
            move: _viewModel.Move,
            commit: () => _viewModel.PersistOrder.Execute().Subscribe(),
            click: OpenGameAt,
            scroll: () => TileScroll,
            useMouseDistance: true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _activation = _viewModel.Activator.Activate();
        _reorder.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _reorder.Detach();
        _activation?.Dispose();
        _activation = null;

        base.OnDetachedFromVisualTree(e);
    }

    private void OpenGameAt(int index)
    {
        if ((uint)index >= (uint)_viewModel.Games.Count) return;

        _viewModel.OpenGame.Execute(_viewModel.Games[index]).Subscribe();
    }

    private void ShowIndicator(Rect? area)
    {
        if (area is not { } rect)
        {
            DropIndicator.IsVisible = false;
            return;
        }

        Canvas.SetLeft(DropIndicator, rect.X);
        Canvas.SetTop(DropIndicator, rect.Y);
        DropIndicator.Width = rect.Width;
        DropIndicator.Height = rect.Height;
        DropIndicator.IsVisible = true;
    }
}

/// <summary>
/// 可复用的单轴长按拖动排序手势，负责指针捕获、边缘自动滚动和释放后的位移回弹。
/// </summary>
internal sealed class ReorderGesture
{

    private const double DragSlop = 10;
    private const double RailMouseDragDistance = 8;

    private static readonly TimeSpan HoldDelay = TimeSpan.FromMilliseconds(200);

    private const double EdgeScrollMargin = 48;
    private const double EdgeScrollStep = 16;

    private readonly Control _surface;
    private readonly Orientation _orientation;
    private readonly Func<int> _count;
    private readonly Func<int, Control?> _containerAt;
    private readonly Action<Rect?> _indicator;
    private readonly Action<int, int> _move;
    private readonly Action _commit;
    private readonly Action<int> _click;
    private readonly Func<ScrollViewer?> _scroll;
    private readonly bool _useMouseDistance;

    private readonly DispatcherTimer _hold;
    private readonly DispatcherTimer _autoScroll;

    private TopLevel? _window;
    private IPointer? _pointer;
    private Control? _dragged;
    private IDisposable? _settleCompletion;
    private SettleState? _settle;
    private int _fromIndex = -1;
    private int _insertIndex = -1;
    private Point _origin;
    private Point _current;
    private bool _pressed;
    private bool _armed;

    public ReorderGesture(
        Control surface,
        Orientation orientation,
        Func<int> count,
        Func<int, Control?> containerAt,
        Action<Rect?> indicator,
        Action<int, int> move,
        Action commit,
        Action<int> click,
        Func<ScrollViewer?> scroll,
        bool useMouseDistance = false)
    {
        _surface = surface;
        _orientation = orientation;
        _count = count;
        _containerAt = containerAt;
        _indicator = indicator;
        _move = move;
        _commit = commit;
        _click = click;
        _scroll = scroll;
        _useMouseDistance = useMouseDistance;

        _hold = new DispatcherTimer { Interval = HoldDelay };
        _hold.Tick += (_, _) => Arm();

        _autoScroll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _autoScroll.Tick += (_, _) => ScrollAtEdges();
    }

    public void Attach()
    {

        _surface.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        _surface.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        _surface.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
        _surface.PointerCaptureLost += OnCaptureLost;

        _window = TopLevel.GetTopLevel(_surface);
        _window?.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    public void Detach()
    {
        _surface.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
        _surface.RemoveHandler(InputElement.PointerMovedEvent, OnMoved);
        _surface.RemoveHandler(InputElement.PointerReleasedEvent, OnReleased);
        _surface.PointerCaptureLost -= OnCaptureLost;

        _window?.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        _window = null;

        StopSettle();
        Cancel();
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        StopSettle();
        Cancel();

        if (!e.GetCurrentPoint(_surface).Properties.IsLeftButtonPressed) return;

        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;

        var index = IndexOfContainerUnder(e.Source as Visual);
        if (index < 0) return;

        _pressed = true;
        _pointer = e.Pointer;
        _fromIndex = index;
        _origin = e.GetPosition(_surface);
        _current = _origin;
        if (!_useMouseDistance || e.Pointer.Type != PointerType.Mouse)
            _hold.Start();

        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressed) return;

        _current = e.GetPosition(_surface);

        if (!_armed)
        {
            var travel = _current - _origin;
            var withinSlop = _useMouseDistance && e.Pointer.Type == PointerType.Mouse
                ? (travel.X * travel.X) + (travel.Y * travel.Y) < RailMouseDragDistance * RailMouseDragDistance
                : Math.Abs(travel.X) + Math.Abs(travel.Y) < DragSlop;
            if (withinSlop) return;
            Arm();
        }

        UpdateDrag();
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressed) return;

        _hold.Stop();

        if (_armed)
        {
            _current = e.GetPosition(_surface);
            Drop();

            e.Handled = true;
        }
        else
        {
            var index = _fromIndex;
            ResetState();
            if (index >= 0) _click(index);
        }
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Cancel();

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_armed || e.Key != Key.Escape) return;

        Cancel();
        e.Handled = true;
    }

    private void Arm()
    {
        _hold.Stop();
        if (_armed || !_pressed) return;

        var container = _containerAt(_fromIndex);
        if (container is null)
        {
            ResetState();
            return;
        }

        _armed = true;
        _dragged = container;
        _pointer?.Capture(_surface);

        container.ZIndex = 50;
        container.Opacity = 0.94;
        container.RenderTransformOrigin = RelativePoint.Center;

        _autoScroll.Start();
        UpdateDrag();
    }

    private void UpdateDrag()
    {
        if (_dragged is null) return;

        var travel = DragOffset(_dragged);
        _dragged.RenderTransform = Lift(travel.X, travel.Y);

        _insertIndex = InsertionIndexAt(_current);
        _indicator(IndicatorRect(_insertIndex));
    }

    private void Drop()
    {
        var dragged = _dragged;
        if (dragged is null)
        {
            ResetState();
            return;
        }

        var from = _fromIndex;
        var insert = _insertIndex < 0 ? from : _insertIndex;
        var to = insert > from ? insert - 1 : insert;

        var landedFrom = OriginIn(dragged, _surface) + DragOffset(dragged);

        ClearLift(dragged);
        _indicator(null);
        _autoScroll.Stop();

        var moved = to != from && (uint)to < (uint)_count();
        if (moved) _move(from, to);

        ResetState();

        _surface.UpdateLayout();

        if (_containerAt(moved ? to : from) is { } settled)
        {
            StartSettle(settled, landedFrom - OriginIn(settled, _surface));
        }

        if (moved) _commit();
    }

    private void Cancel()
    {
        _hold.Stop();
        _autoScroll.Stop();

        if (_dragged is { } dragged) ClearLift(dragged);
        _indicator(null);

        ResetState();
    }

    private Vector DragOffset(Control container)
    {
        var dx = _current.X - _origin.X;
        var dy = _current.Y - _origin.Y;
        if (_orientation == Orientation.Horizontal) return new Vector(dx, dy);

        var top = OriginIn(container, _surface).Y;
        var limit = Math.Max(0, _surface.Bounds.Height - container.Bounds.Height);
        return new Vector(0, Math.Clamp(top + dy, 0, limit) - top);
    }

    private void ResetState()
    {
        if (_armed && ReferenceEquals(_pointer?.Captured, _surface)) _pointer?.Capture(null);

        _hold.Stop();
        _autoScroll.Stop();
        _pressed = false;
        _armed = false;
        _dragged = null;
        _pointer = null;
        _fromIndex = -1;
        _insertIndex = -1;
    }

    private void ScrollAtEdges()
    {
        if (!_armed || _scroll() is not { } scroll) return;

        var height = _surface.Bounds.Height;
        var step = _current.Y switch
        {
            var y when y < EdgeScrollMargin => -EdgeScrollStep,
            var y when y > height - EdgeScrollMargin => EdgeScrollStep,
            _ => 0d,
        };

        if (step == 0) return;

        var limit = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        var next = Math.Clamp(scroll.Offset.Y + step, 0, limit);
        if (Math.Abs(next - scroll.Offset.Y) < 0.01) return;

        scroll.Offset = scroll.Offset.WithY(next);
        UpdateDrag();
    }

    private int IndexOfContainerUnder(Visual? source)
    {
        if (source is null) return -1;

        for (var i = _count() - 1; i >= 0; i--)
        {
            var container = _containerAt(i);
            if (container is null) continue;
            if (ReferenceEquals(container, source) || container.IsVisualAncestorOf(source)) return i;
        }

        return -1;
    }

    private int InsertionIndexAt(Point point)
    {
        var count = _count();
        var best = -1;
        var bestDistance = double.MaxValue;
        var after = false;

        for (var i = 0; i < count; i++)
        {
            var container = _containerAt(i);
            if (container is null || container.Bounds.Width <= 0 || container.Bounds.Height <= 0) continue;

            var rect = new Rect(OriginIn(container, _surface), container.Bounds.Size);
            var distance = SquaredDistance(rect, point);
            if (distance >= bestDistance) continue;

            bestDistance = distance;
            best = i;
            after = _orientation == Orientation.Vertical
                ? point.Y > rect.Center.Y
                : point.X > rect.Center.X;
        }

        return best < 0 ? -1 : after ? best + 1 : best;
    }

    private Rect? IndicatorRect(int insert)
    {
        const double Thickness = 3;
        const double Inset = 10;

        var count = _count();
        if (insert < 0 || count == 0) return null;

        if (insert < count && _containerAt(insert) is { } next && next.Bounds.Width > 0)
        {
            var rect = new Rect(OriginIn(next, _surface), next.Bounds.Size);
            return _orientation == Orientation.Vertical
                ? new Rect(rect.X + Inset, rect.Y - (Thickness / 2), Math.Max(0, rect.Width - (Inset * 2)), Thickness)
                : new Rect(rect.X - (Thickness / 2), rect.Y + Inset, Thickness, Math.Max(0, rect.Height - (Inset * 2)));
        }

        if (_containerAt(count - 1) is not { } last || last.Bounds.Width <= 0) return null;

        var tail = new Rect(OriginIn(last, _surface), last.Bounds.Size);
        return _orientation == Orientation.Vertical
            ? new Rect(tail.X + Inset, tail.Bottom - (Thickness / 2), Math.Max(0, tail.Width - (Inset * 2)), Thickness)
            : new Rect(tail.Right - (Thickness / 2), tail.Y + Inset, Thickness, Math.Max(0, tail.Height - (Inset * 2)));
    }

    private void StartSettle(Control control, Vector residual)
    {
        StopSettle();
        if (Math.Abs(residual.X) < 0.5 && Math.Abs(residual.Y) < 0.5) return;

        var start = TransformOperations.CreateBuilder(2);
        start.AppendTranslate(residual.X, residual.Y);
        start.AppendScale(1.04, 1.04);

        var duration = Resource("HlDurationQuick", TimeSpan.FromMilliseconds(200));
        var transitions = new Transitions
        {
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = duration,
                Easing = Resource<Easing>("HlEaseStandard", new CubicEaseOut()),
            },
        };

        var state = new SettleState(control, control.Transitions, control.RenderTransform, control.ZIndex);
        _settle = state;

        control.Transitions = null;
        control.RenderTransform = start.Build();
        control.Transitions = transitions;
        control.ZIndex = 50;
        control.RenderTransform = TransformOperations.Identity;

        _settleCompletion = DispatcherTimer.RunOnce(() => StopSettle(state), duration);
    }

    private void StopSettle(SettleState? expected = null)
    {
        if (expected is not null && !ReferenceEquals(_settle, expected)) return;

        _settleCompletion?.Dispose();
        _settleCompletion = null;
        if (_settle is not { } state) return;

        _settle = null;
        state.Control.Transitions = null;
        state.Control.RenderTransform = state.RenderTransform;
        state.Control.Transitions = state.Transitions;
        state.Control.ZIndex = state.ZIndex;
    }

    private sealed record SettleState(
        Control Control,
        Transitions? Transitions,
        ITransform? RenderTransform,
        int ZIndex);

    private static TransformOperations Lift(double dx, double dy)
    {
        var builder = TransformOperations.CreateBuilder(2);
        builder.AppendTranslate(dx, dy);
        builder.AppendScale(1.04, 1.04);
        return builder.Build();
    }

    private static void ClearLift(Control control)
    {
        control.RenderTransform = null;
        control.Opacity = 1;
        control.ZIndex = 0;
    }

    private static Point OriginIn(Visual visual, Visual ancestor)
    {
        var x = 0d;
        var y = 0d;

        for (Visual? current = visual; current is not null && !ReferenceEquals(current, ancestor); current = current.GetVisualParent())
        {
            x += current.Bounds.X;
            y += current.Bounds.Y;
        }

        return new Point(x, y);
    }

    private static double SquaredDistance(Rect rect, Point point)
    {
        var dx = Math.Max(0, Math.Max(rect.X - point.X, point.X - rect.Right));
        var dy = Math.Max(0, Math.Max(rect.Y - point.Y, point.Y - rect.Bottom));
        return (dx * dx) + (dy * dy);
    }

    private static T Resource<T>(string key, T fallback) where T : class =>
        Application.Current is { } app && app.TryFindResource(key, out var found) && found is T typed
            ? typed
            : fallback;

    private static TimeSpan Resource(string key, TimeSpan fallback) =>
        Application.Current is { } app && app.TryFindResource(key, out var found) && found is TimeSpan span
            ? span
            : fallback;
}
