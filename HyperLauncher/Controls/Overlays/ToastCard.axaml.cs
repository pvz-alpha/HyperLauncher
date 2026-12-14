using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;

namespace HyperLauncher.Controls.Overlays;

/// <summary>官方 CToastWnd 风格的单条提示卡片：纯深色圆角卡片、单行居中/多行左对齐、悬停暂停与淡入恢复。</summary>
public partial class ToastCard : UserControl
{
    public ToastCard()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is ToastEntry entry)
            Dispatcher.UIThread.Post(entry.BeginEnter, DispatcherPriority.Render);
    }

    private void OnMessageTextSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not TextBlock textBlock) return;
        // 对齐官方 CToastWnd::0x140209150：单行居中（AlignCenter），多行左对齐垂直居中（AlignLeft|AlignVCenter）。
        var alignment = textBlock.TextLayout.TextLines.Count > 1
            ? TextAlignment.Left
            : TextAlignment.Center;
        if (textBlock.TextAlignment != alignment)
            textBlock.TextAlignment = alignment;
    }

    private void OnPointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is ToastEntry entry) entry.IsHovered = true;
    }

    private void OnPointerExited(object? sender, PointerEventArgs e)
    {
        if (DataContext is ToastEntry entry) entry.IsHovered = false;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
