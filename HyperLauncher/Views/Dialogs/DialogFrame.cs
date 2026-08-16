using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace HyperLauncher.Views.Dialogs;

public class DialogFrame : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<DialogFrame, string?>(nameof(Title));

    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<DialogFrame, string?>(nameof(Subtitle));

    public static readonly StyledProperty<object?> FooterProperty =
        AvaloniaProperty.Register<DialogFrame, object?>(nameof(Footer));

    public static readonly StyledProperty<ICommand?> CloseCommandProperty =
        AvaloniaProperty.Register<DialogFrame, ICommand?>(nameof(CloseCommand));

    public static readonly StyledProperty<bool> ShowCloseProperty =
        AvaloniaProperty.Register<DialogFrame, bool>(nameof(ShowClose), defaultValue: true);

    public static readonly StyledProperty<string?> CloseTooltipProperty =
        AvaloniaProperty.Register<DialogFrame, string?>(nameof(CloseTooltip));

    public static readonly DirectProperty<DialogFrame, bool> HasSubtitleProperty =
        AvaloniaProperty.RegisterDirect<DialogFrame, bool>(nameof(HasSubtitle), o => o.HasSubtitle);

    public static readonly DirectProperty<DialogFrame, bool> HasFooterProperty =
        AvaloniaProperty.RegisterDirect<DialogFrame, bool>(nameof(HasFooter), o => o.HasFooter);

    private bool _hasSubtitle;
    private bool _hasFooter;

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public object? Footer
    {
        get => GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }

    public ICommand? CloseCommand
    {
        get => GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }

    public bool ShowClose
    {
        get => GetValue(ShowCloseProperty);
        set => SetValue(ShowCloseProperty, value);
    }

    public string? CloseTooltip
    {
        get => GetValue(CloseTooltipProperty);
        set => SetValue(CloseTooltipProperty, value);
    }

    public bool HasSubtitle
    {
        get => _hasSubtitle;
        private set => SetAndRaise(HasSubtitleProperty, ref _hasSubtitle, value);
    }

    public bool HasFooter
    {
        get => _hasFooter;
        private set => SetAndRaise(HasFooterProperty, ref _hasFooter, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SubtitleProperty)
            HasSubtitle = !string.IsNullOrWhiteSpace(Subtitle);
        else if (change.Property == FooterProperty)
            HasFooter = Footer is not null;
    }
}
