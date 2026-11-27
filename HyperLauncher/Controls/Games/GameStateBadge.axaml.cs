using Avalonia;
using Avalonia.Controls;

namespace HyperLauncher.Controls.Games;

/// <summary>游戏安装/下载状态的紧凑徽标，依据可用空间切换简略与展开布局。</summary>
public partial class GameStateBadge : UserControl
{

    public static readonly StyledProperty<bool> CompactProperty =
        AvaloniaProperty.Register<GameStateBadge, bool>(nameof(Compact));

    public static readonly DirectProperty<GameStateBadge, bool> ExpandedProperty =
        AvaloniaProperty.RegisterDirect<GameStateBadge, bool>(nameof(Expanded), o => o.Expanded);

    public GameStateBadge()
    {
        InitializeComponent();
    }

    public bool Compact
    {
        get => GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    public bool Expanded => !Compact;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == CompactProperty)
        {
            RaisePropertyChanged(ExpandedProperty, !Expanded, Expanded);
        }
    }
}
