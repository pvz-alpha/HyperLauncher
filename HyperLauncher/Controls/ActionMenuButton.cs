using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using HyperLauncher.ViewModels;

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

    public static readonly StyledProperty<bool> IsMotionReducedProperty =
        AvaloniaProperty.Register<ActionMenuButton, bool>(nameof(IsMotionReduced));

    public bool IsMotionReduced
    {
        get => GetValue(IsMotionReducedProperty);
        set => SetValue(IsMotionReducedProperty, value);
    }

    private const string PresenterThemeKey = "HlActionMenuPresenter";

    private IDisposable? _flyoutOpenWatch;
    private IDisposable? _menuPhaseCompletion;
    private bool _isMenuOpen;

    public ActionMenuButton() => UpdateMotionPseudoClass();

    protected override Type StyleKeyOverride => typeof(ActionMenuButton);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ItemsProperty && !MenuItemsEqual(change.GetOldValue<IReadOnlyList<ActionMenuEntry>?>(), Items))
            RebuildFlyout();
        else if (change.Property == IsMotionReducedProperty)
        {
            UpdateMotionPseudoClass();
            UpdateMenuState(_isMenuOpen, immediate: true);
        }
    }

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        RebuildFlyout();
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        DisposeFlyoutWatch();
        UpdateMenuState(isOpen: false, immediate: true);
        base.OnDetachedFromLogicalTree(e);
    }

    private void RebuildFlyout()
    {
        DisposeFlyoutWatch();
        UpdateMenuState(isOpen: false, immediate: true);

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
        _flyoutOpenWatch = flyout
            .GetObservable(FlyoutBase.IsOpenProperty)
            .DistinctUntilChanged()
            .Subscribe(isOpen => UpdateMenuState(isOpen, immediate: false));
    }

    private static bool MenuItemsEqual(
        IReadOnlyList<ActionMenuEntry>? previous,
        IReadOnlyList<ActionMenuEntry>? current) =>
        ReferenceEquals(previous, current) ||
        (previous is not null && current is not null && previous.SequenceEqual(current));

    private void UpdateMenuState(bool isOpen, bool immediate)
    {
        if (!immediate && isOpen == _isMenuOpen) return;

        _menuPhaseCompletion?.Dispose();
        _menuPhaseCompletion = null;
        _isMenuOpen = isOpen;

        var skipMotion = immediate || Motion.IsReduced(IsMotionReduced);
        if (isOpen)
        {
            PseudoClasses.Set(":menu-merged", true);
            PseudoClasses.Set(":menu-center-hidden", true);

            if (skipMotion)
            {
                PseudoClasses.Set(":menu-cross", true);
                return;
            }

            PseudoClasses.Set(":menu-cross", false);
            _menuPhaseCompletion = DispatcherTimer.RunOnce(() =>
            {
                _menuPhaseCompletion = null;
                if (_isMenuOpen) PseudoClasses.Set(":menu-cross", true);
            }, TimeSpan.FromMilliseconds(100));
            return;
        }

        PseudoClasses.Set(":menu-cross", false);

        if (skipMotion)
        {
            PseudoClasses.Set(":menu-center-hidden", false);
            PseudoClasses.Set(":menu-merged", false);
            return;
        }

        PseudoClasses.Set(":menu-merged", true);
        PseudoClasses.Set(":menu-center-hidden", true);
        _menuPhaseCompletion = DispatcherTimer.RunOnce(() =>
        {
            _menuPhaseCompletion = null;
            if (_isMenuOpen) return;

            PseudoClasses.Set(":menu-merged", false);
            PseudoClasses.Set(":menu-center-hidden", false);
        }, TimeSpan.FromMilliseconds(100));
    }

    private void DisposeFlyoutWatch()
    {
        _flyoutOpenWatch?.Dispose();
        _flyoutOpenWatch = null;
        _menuPhaseCompletion?.Dispose();
        _menuPhaseCompletion = null;
    }

    private void UpdateMotionPseudoClass() =>
        PseudoClasses.Set(":motion-reduced", Motion.IsReduced(IsMotionReduced));

    private T Resource<T>(string key, T fallback) =>
        this.TryFindResource(key, out var value) && value is T typed ? typed : fallback;
}
