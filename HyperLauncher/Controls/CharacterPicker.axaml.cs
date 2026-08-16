using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Controls;

public partial class CharacterPicker : UserControl
{
    public CharacterPicker()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
