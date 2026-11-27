using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace HyperLauncher.Controls.Games;

/// <summary>全部游戏页的单个磁贴，承载选择、快捷操作和拖动视觉。</summary>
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
