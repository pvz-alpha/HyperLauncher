using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

using HyperLauncher.Presentation;
namespace HyperLauncher.Controls.Games;

public sealed record ActionMenuEntry(string Caption, ICommand? Command)
{
    public bool StartsGroup { get; init; }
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

        if (change.Property == ItemsProperty)
        {
            var previous = change.GetOldValue<IReadOnlyList<ActionMenuEntry>?>();
            if (!MenuItemsEqual(previous, Items) && !TryUpdateFlyout(previous)) RebuildFlyout();
        }
        else if (change.Property == IsMotionReducedProperty)
        {
            UpdateMotionPseudoClass();
            if (Motion.IsReduced(IsMotionReduced) && Flyout is FadingMenuFlyout { IsClosing: true } flyout)
                flyout.CloseImmediately();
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
        if (Flyout is FadingMenuFlyout flyout) flyout.CloseImmediately();
        UpdateMenuState(isOpen: false, immediate: true);
        base.OnDetachedFromLogicalTree(e);
    }

    private void RebuildFlyout()
    {
        DisposeFlyoutWatch();
        if (Flyout is FadingMenuFlyout previous) previous.CloseImmediately();
        UpdateMenuState(isOpen: false, immediate: true);

        var items = Items;
        if (items is null || items.Count == 0)
        {
            Flyout = null;
            return;
        }

        var flyout = new FadingMenuFlyout(this)
        {
            Placement = PlacementMode.TopEdgeAlignedRight,
            HorizontalOffset = 0,
            VerticalOffset = -8,
            OverlayDismissEventPassThrough = true,
            OverlayInputPassThroughElement = this,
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
                IsEnabled = entry.Command is not null,
                MinHeight = Resource("HlMenuItemHeight", 42d),
                Padding = Resource("HlMenuItemPadding", new Thickness(8, 12)),
                CornerRadius = Resource("HlCornerRadiusSmall", new CornerRadius(4)),
                FontSize = Resource("HlFontSizeBody", 14d),
            };

            flyout.Items.Add(item);
        }

        Flyout = flyout;
        _flyoutOpenWatch = flyout
            .GetObservable(FlyoutBase.IsOpenProperty)
            .DistinctUntilChanged()
            .Subscribe(isOpen => UpdateMenuState(isOpen, immediate: false));
    }

    private bool TryUpdateFlyout(IReadOnlyList<ActionMenuEntry>? previous)
    {
        if (Flyout is not FadingMenuFlyout flyout || Items is not { } entries || previous?.Count != entries.Count)
            return false;

        for (var i = 0; i < entries.Count; i++)
        {
            if (previous[i].StartsGroup != entries[i].StartsGroup) return false;
        }

        // 任务状态变化可能只影响某一行的可用性，保持当前打开的菜单和焦点。
        var index = 0;
        foreach (var item in flyout.Items.OfType<MenuItem>())
        {
            var entry = entries[index++];
            item.Header = entry.Caption;
            item.Command = entry.Command;
            item.IsEnabled = entry.Command is not null;
        }

        return true;
    }

    protected override void OnClick()
    {
        if (Flyout is FadingMenuFlyout { IsClosing: true } flyout) flyout.Reopen();
        else base.OnClick();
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

    private sealed class FadingMenuFlyout(ActionMenuButton owner) : MenuFlyout
    {
        private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(300);
        private Control? _presenter;
        private IDisposable? _exit;

        public bool IsClosing => _exit is not null;

        protected override Control CreatePresenter() => _presenter = base.CreatePresenter();

        protected override void OnOpened()
        {
            base.OnOpened();
            if (_presenter is not { } presenter) return;

            presenter.Transitions = null;
            presenter.IsHitTestVisible = true;
            if (Motion.IsReduced(owner.IsMotionReduced))
            {
                presenter.Opacity = 1;
                return;
            }

            presenter.Opacity = 0;
            presenter.Transitions =
            [
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = FadeDuration,
                    Easing = new SplineEasing(0.42, 0, 0.58, 1),
                },
            ];
            presenter.Opacity = 1;
        }

        protected override void OnClosing(CancelEventArgs args)
        {
            base.OnClosing(args);
            if (args.Cancel || Motion.IsReduced(owner.IsMotionReduced) || _presenter is not { } presenter) return;

            args.Cancel = true;
            if (IsClosing) return;

            owner.UpdateMenuState(isOpen: false, immediate: false);
            presenter.IsHitTestVisible = false;
            presenter.Opacity = 0;
            _exit = DispatcherTimer.RunOnce(CloseImmediately, FadeDuration);
        }

        protected override void OnClosed()
        {
            _exit?.Dispose();
            _exit = null;
            base.OnClosed();
        }

        public void CloseImmediately() => HideCore(canCancel: false);

        public void Reopen()
        {
            _exit?.Dispose();
            _exit = null;
            if (_presenter is { } presenter)
            {
                presenter.IsHitTestVisible = true;
                presenter.Opacity = 1;
            }
            owner.UpdateMenuState(isOpen: true, immediate: false);
        }
    }
}
