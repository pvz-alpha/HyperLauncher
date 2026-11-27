using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Views.Dialogs.Notifications;

public partial class SingleEntView : UserControl
{
    public SingleEntView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
