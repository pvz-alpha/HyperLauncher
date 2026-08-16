using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace HyperLauncher.Controls;

public partial class GameCard : UserControl
{

    public static readonly StyledProperty<ICommand?> QuickActionCommandProperty =
        AvaloniaProperty.Register<GameCard, ICommand?>(nameof(QuickActionCommand));

    public GameCard()
    {
        InitializeComponent();
    }

    public ICommand? QuickActionCommand
    {
        get => GetValue(QuickActionCommandProperty);
        set => SetValue(QuickActionCommandProperty, value);
    }
}
