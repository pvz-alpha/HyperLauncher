using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;

namespace HyperLauncher.Controls;

public sealed record ActionMenuEntry(string Caption, ICommand? Command)
{

    public bool StartsGroup { get; init; }

    public bool IsCheckable { get; init; }

    public bool IsChecked { get; init; }
}

public class ActionMenuButton : Button
{
    public static readonly StyledProperty<IReadOnlyList<ActionMenuEntry>?> ItemsProperty =
        AvaloniaProperty.Register<ActionMenuButton, IReadOnlyList<ActionMenuEntry>?>(nameof(Items));

    public IReadOnlyList<ActionMenuEntry>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    private const string PresenterThemeKey = "HlActionMenuPresenter";

    protected override Type StyleKeyOverride => typeof(ActionMenuButton);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ItemsProperty) RebuildFlyout();
    }

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        RebuildFlyout();
    }

    private void RebuildFlyout()
    {
        var items = Items;
        if (items is null || items.Count == 0)
        {
            Flyout = null;
            return;
        }

        var flyout = new MenuFlyout
        {
            Placement = PlacementMode.TopEdgeAlignedRight,
            HorizontalOffset = 0,
            VerticalOffset = -8,
        };

        if (this.TryFindResource(PresenterThemeKey, out var theme) && theme is ControlTheme presenter)
        {
            flyout.FlyoutPresenterTheme = presenter;
        }

        foreach (var entry in items)
        {
            if (entry.StartsGroup && flyout.Items.Count > 0)
            {
                flyout.Items.Add(new Separator
                {
                    Height = 1,
                    Margin = Resource("HlInset4", new Thickness(4)),
                    Background = Resource<IBrush?>("HlDividerBrush", null),
                });
            }

            var item = new MenuItem
            {
                Header = entry.Caption,
                Command = entry.Command,
                MinHeight = Resource("HlMenuItemHeight", 42d),
                Padding = Resource("HlMenuItemPadding", new Thickness(8, 12)),
                CornerRadius = Resource("HlCornerRadiusSmall", new CornerRadius(4)),
                FontSize = Resource("HlFontSizeBody", 14d),
            };

            if (entry.IsCheckable)
            {
                item.ToggleType = MenuItemToggleType.CheckBox;
                item.IsChecked = entry.IsChecked;
            }

            flyout.Items.Add(item);
        }

        Flyout = flyout;
    }

    private T Resource<T>(string key, T fallback) =>
        this.TryFindResource(key, out var value) && value is T typed ? typed : fallback;
}
