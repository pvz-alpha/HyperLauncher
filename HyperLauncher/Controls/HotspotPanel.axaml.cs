using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Controls;

public partial class HotspotPanel : UserControl
{
    public HotspotPanel()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
