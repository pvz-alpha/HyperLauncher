using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using HyperLauncher.Composition;
using HyperLauncher.ViewModels;
using HyperSDK.Models;

namespace HyperLauncher.Controls;

public partial class NoticePanel : UserControl
{
    public static readonly StyledProperty<GameTheme> AccentProperty =
        AvaloniaProperty.Register<NoticePanel, GameTheme>(nameof(Accent), defaultValue: GameTheme.Endfield);

    private IDisposable? _activation;
    private bool _attached;

    public NoticePanel()
    {
        InitializeComponent();

        DataContext = AppHost.Get<NoticePanelViewModel>();
        UpdateAccentPseudoClasses(Accent);
    }

    public GameTheme Accent
    {
        get => GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AccentProperty) UpdateAccentPseudoClasses(Accent);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Activate();
        Dispatcher.UIThread.Post(UpdateBottomFade, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Deactivate();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (!_attached) return;

        Deactivate();
        Activate();
    }

    private void Activate()
    {
        if (!_attached) return;
        if (DataContext is NoticePanelViewModel vm) _activation = vm.Activator.Activate();
    }

    private void Deactivate()
    {
        _activation?.Dispose();
        _activation = null;
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => UpdateBottomFade();

    private void UpdateBottomFade()
    {
        var scroll = this.FindControl<ScrollViewer>("NoticeScroll");
        var fade = this.FindControl<Border>("BottomFade");
        if (scroll is null || fade is null) return;

        const double tolerance = 1;
        var remaining = scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y;
        fade.IsVisible = remaining > tolerance;
    }

    private void UpdateAccentPseudoClasses(GameTheme accent)
    {
        PseudoClasses.Set(":endfield", accent is GameTheme.Endfield or GameTheme.Theme3);
        PseudoClasses.Set(":arknights", accent == GameTheme.Arknights);
        PseudoClasses.Set(":popucom", accent == GameTheme.Popucom);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
