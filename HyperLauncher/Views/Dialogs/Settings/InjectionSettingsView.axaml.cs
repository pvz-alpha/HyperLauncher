using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Views.Dialogs.Settings;

public partial class InjectionSettingsView : UserControl
{
    public InjectionSettingsView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
