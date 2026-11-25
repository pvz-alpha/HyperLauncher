using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.ViewModels.Dialogs;

namespace HyperLauncher.Views.Dialogs;

public partial class LauncherSettingsView : UserControl
{
    public LauncherSettingsView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnAuditModeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control toggle || toggle.FindAncestorOfType<ScrollViewer>() is not { } scroll) return;

        // 上方发行方选项改变页面高度，布局完成后保持底部开关可见。
        Dispatcher.UIThread.Post(scroll.ScrollToEnd, DispatcherPriority.Loaded);
    }

    private void OnSpeedLimitKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitSpeedLimit(sender);
        e.Handled = true;
    }

    private void OnSpeedLimitLostFocus(object? sender, RoutedEventArgs e) => CommitSpeedLimit(sender);

    private static void CommitSpeedLimit(object? sender)
    {
        if (sender is not TextBox { DataContext: LauncherSettingsViewModel model } input) return;
        model.CommitSpeedLimit(input.Text);
        input.SetCurrentValue(TextBox.TextProperty, model.SpeedLimitText);
    }
}
