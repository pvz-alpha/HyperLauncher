using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Views.Dialogs;

public partial class GameSettingsView : UserControl
{
    public GameSettingsView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
