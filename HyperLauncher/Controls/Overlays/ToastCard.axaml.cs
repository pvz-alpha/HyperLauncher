using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Controls.Overlays;

/// <summary>单条通知卡片，悬停时暂停其自动关闭计时。</summary>
public partial class ToastCard : UserControl
{
    public ToastCard()
    {
        InitializeComponent();
    }

    private void OnPointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is ToastEntry entry) entry.IsHovered = true;
    }

    private void OnPointerExited(object? sender, PointerEventArgs e)
    {
        if (DataContext is ToastEntry entry) entry.IsHovered = false;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not ToastEntry entry) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        e.Handled = true;
        entry.Dismiss.Execute().Subscribe();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
