using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;

using HyperLauncher.ViewModels.Home;
namespace HyperLauncher.Controls.Home;

/// <summary>右侧媒体入口栏及其弹层打开状态。</summary>
public partial class MediaRail : UserControl
{
    private readonly MediaRailHighlight _hoverHighlight;
    private Button? _hoveredButton;
    private IDisposable? _closeDelay;
    private MediaLink? _activeLink;
    private bool _isPointerOverTarget;
    private bool _isPointerOverFlyout;

    public MediaRail()
    {
        InitializeComponent();
        _hoverHighlight = this.GetControl<MediaRailHighlight>("HoverHighlight");
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CloseFlyouts();
        base.OnDetachedFromVisualTree(e);
    }

    public void CloseFlyouts()
    {
        _hoveredButton = null;
        _hoverHighlight.Hover(null, TimeSpan.Zero);
        CancelClose();
        _activeLink = null;
        _isPointerOverTarget = false;
        _isPointerOverFlyout = false;
        CloseAllFlyouts();
    }

    private void OnButtonPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Button button || button.TranslatePoint(new Point(button.Bounds.Width / 2,
            button.Bounds.Height / 2), _hoverHighlight) is not { } center) return;

        _hoveredButton = button;
        _hoverHighlight.Hover(center, HoverDuration(button));
    }

    private void OnButtonPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is not Button button || !ReferenceEquals(_hoveredButton, button)) return;
        _hoveredButton = null;
        _hoverHighlight.Hover(null, HoverDuration(button));
    }

    private TimeSpan HoverDuration(Button button) => DataContext is GameHomeViewModel { IsMotionReduced: true }
        ? TimeSpan.Zero : TimeSpan.FromMilliseconds(button.Classes.Contains("utility") ? 300 : 200);

    private void OnSurveyRipplePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == OpacityProperty)
            _hoverHighlight?.InvalidateVisual();
    }

    private void OnMediaPointerEntered(object? sender, PointerEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MediaLink { HasFlyout: true } link) return;

        CancelClose();
        if (!ReferenceEquals(_activeLink, link)) _isPointerOverFlyout = false;
        _activeLink = link;
        _isPointerOverTarget = true;
        CloseAllFlyouts(link);
        link.IsFlyoutOpen = true;
    }

    private void OnMediaPointerExited(object? sender, PointerEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MediaLink link) return;
        if (!ReferenceEquals(_activeLink, link)) return;

        _isPointerOverTarget = false;
        ScheduleClose(link);
    }

    private void OnFlyoutPointerEntered(object? sender, PointerEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MediaLink link || !ReferenceEquals(_activeLink, link)) return;
        CancelClose();
        _isPointerOverFlyout = true;
        link.IsFlyoutOpen = true;
    }

    private void OnFlyoutPointerExited(object? sender, PointerEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MediaLink link || !ReferenceEquals(_activeLink, link)) return;
        _isPointerOverFlyout = false;
        ScheduleClose(link);
    }

    private void ScheduleClose(MediaLink link)
    {
        if (_isPointerOverTarget || _isPointerOverFlyout) return;

        CancelClose();
        _closeDelay = DispatcherTimer.RunOnce(() =>
        {
            _closeDelay = null;
            if (!ReferenceEquals(_activeLink, link) || _isPointerOverTarget || _isPointerOverFlyout) return;
            _activeLink = null;
            link.IsFlyoutOpen = false;
        }, TimeSpan.FromMilliseconds(180));
    }

    private void CancelClose()
    {
        _closeDelay?.Dispose();
        _closeDelay = null;
    }

    private void CloseAllFlyouts(MediaLink? except = null)
    {
        if (DataContext is not GameHomeViewModel viewModel) return;

        foreach (var link in viewModel.MediaLinks)
        {
            if (!ReferenceEquals(link, except)) link.IsFlyoutOpen = false;
        }
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
