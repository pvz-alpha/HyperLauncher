using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Views.Dialogs;

public partial class PersonalCenterView : UserControl
{
    public PersonalCenterView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
