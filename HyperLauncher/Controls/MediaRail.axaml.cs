using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using HyperLauncher.ViewModels;

namespace HyperLauncher.Controls;

public partial class MediaRail : UserControl
{
    private CancellationTokenSource? _closeDelay;

    public MediaRail()
    {
        InitializeComponent();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelClose();
        CloseAllFlyouts();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnMediaPointerEntered(object? sender, PointerEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MediaLink { HasFlyout: true } link) return;

        CancelClose();
        CloseAllFlyouts(link);
        link.IsFlyoutOpen = true;
    }

    private void OnMediaPointerExited(object? sender, PointerEventArgs e)
    {
        if ((sender as Control)?.DataContext is MediaLink link) ScheduleClose(link);
    }

    private void OnFlyoutPointerEntered(object? sender, PointerEventArgs e)
    {
        CancelClose();
        if ((sender as Control)?.DataContext is MediaLink link) link.IsFlyoutOpen = true;
    }

    private void OnFlyoutPointerExited(object? sender, PointerEventArgs e)
    {
        if ((sender as Control)?.DataContext is MediaLink link) ScheduleClose(link);
    }

    private void ScheduleClose(MediaLink link)
    {
        CancelClose();
        _closeDelay = new CancellationTokenSource();
        _ = CloseAfterDelayAsync(link, _closeDelay.Token);
    }

    private static async Task CloseAfterDelayAsync(MediaLink link, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(180, cancellationToken).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() => link.IsFlyoutOpen = false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelClose()
    {
        if (_closeDelay is null) return;

        _closeDelay.Cancel();
        _closeDelay.Dispose();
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
