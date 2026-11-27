using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Views.Dialogs.Settings;

public partial class GameSettingsView : UserControl
{
    public GameSettingsView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private static void OnInstallPathToolTipOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (sender is TextBlock path)
            e.Cancel = !path.TextLayout.TextLines.Any(line => line.HasCollapsed);
    }
}
