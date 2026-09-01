using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using HyperLauncher.ViewModels;

namespace HyperLauncher.Views
{
    /// <summary>
    /// 无系统标题栏的固定尺寸窗口；仅在非交互区域接管拖动，避免吞掉内部按钮输入。
    /// </summary>
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();

            this.FindControl<Button>("MinimizeButton")!.Click += (_, _) =>
                WindowState = WindowState.Minimized;

            this.FindControl<Button>("CloseButton")!.Click += (_, _) => Close();

            PropertyChanged += (_, e) =>
            {
                if (e.Property == WindowStateProperty && DataContext is MainViewModel vm)
                {
                    vm.IsWindowMaximized = WindowState == WindowState.Maximized;
                }
            };
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);

            if (e.Source is not Control source) return;

            if (source.FindAncestorOfType<Button>() is not null) return;

            var point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed) return;

            BeginMoveDrag(e);
        }
    }
}
