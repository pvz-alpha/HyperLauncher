using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using HyperLauncher.Presentation;
using HyperLauncher.ViewModels.Shell;
using HyperLauncher.Views.Pages;

namespace HyperLauncher.Views
{
    /// <summary>
    /// 无系统标题栏的固定尺寸窗口；仅在非交互区域接管拖动，避免吞掉内部按钮输入。
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly WindowVisibilityTransition _visibilityTransition;
        private IPointer? _pageDragPointer;
        private PixelPoint _pageDragOrigin;
        private PixelPoint _windowDragOrigin;
        private bool _draggingPage;

        public MainWindow()
        {
            InitializeComponent();

            _visibilityTransition = new WindowVisibilityTransition(this,
                () => DataContext is MainViewModel vm ? vm.UseMotion : !Motion.IsReducedByOs);
            this.FindControl<Button>("MinimizeButton")!.Click += (_, _) => _visibilityTransition.Minimize();

            this.FindControl<Button>("CloseButton")!.Click += (_, _) => Close();

            PropertyChanged += (_, e) =>
            {
                if (e.Property == WindowStateProperty && DataContext is MainViewModel vm)
                {
                    vm.IsWindowMaximized = WindowState == WindowState.Maximized;
                }
            };
        }

        internal void HideToTray() => _visibilityTransition.HideToTray();

        internal void ShowAndActivate() => _visibilityTransition.ShowAndActivate();

        private void OnAccountMenuOpened(object? sender, EventArgs e) =>
            this.FindControl<Button>("AccountCentreMenuItem")?.Focus(NavigationMethod.Pointer);

        private void OnAccountMenuKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || DataContext is not MainViewModel vm) return;
            vm.IsAccountMenuOpen = false;
            this.FindControl<Button>("AccountButton")?.Focus();
            e.Handled = true;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);

            StopPageDrag();
            if (e.Handled || e.Source is not Control source) return;
            var point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed) return;

            if (source.FindAncestorOfType<GameHomeView>(includeSelf: true) is { } home)
            {
                if (!home.IsPageGestureSource(source) || !e.Pointer.IsPrimary) return;
                // 单击和双击由页面消费。拖动超过阈值后才捕获指针，以屏幕像素累计位移。
                _pageDragOrigin = this.PointToScreen(point.Position);
                _windowDragOrigin = Position;
                _pageDragPointer = e.Pointer;
                return;
            }

            if (source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
            BeginMoveDrag(e);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_pageDragPointer != e.Pointer) return;

            var point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed)
            {
                StopPageDrag();
                return;
            }

            var screen = this.PointToScreen(point.Position);
            var dx = screen.X - _pageDragOrigin.X;
            var dy = screen.Y - _pageDragOrigin.Y;
            if (!_draggingPage)
            {
                if (Math.Abs(dx) < 4 * RenderScaling && Math.Abs(dy) < 4 * RenderScaling) return;
                _draggingPage = true;
                e.Pointer.Capture(this);
            }

            Position = new PixelPoint(_windowDragOrigin.X + dx, _windowDragOrigin.Y + dy);
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            StopPageDrag();
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            if (e.Source == this) StopPageDrag();
        }

        private void StopPageDrag()
        {
            var pointer = _pageDragPointer;
            _pageDragPointer = null;
            _draggingPage = false;
            if (pointer?.Captured == this) pointer.Capture(null);
        }
    }
}
