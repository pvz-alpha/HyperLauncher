using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Views.Dialogs;

public partial class MessageCenterView : UserControl
{
    public MessageCenterView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
