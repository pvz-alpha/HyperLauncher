using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Controls.Home;

/// <summary>主页热点入口的宿主控件；具体素材和跳转由主页 ViewModel 提供。</summary>
public partial class HotspotPanel : UserControl
{
    public HotspotPanel()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
