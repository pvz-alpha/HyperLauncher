using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using HyperLauncher.ViewModels.Dialogs;

namespace HyperLauncher.Views.Dialogs;

public partial class LauncherSettingsView : UserControl
{
    public LauncherSettingsView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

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
