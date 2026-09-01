using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using HyperSDK.Models;

namespace HyperLauncher.Controls;

public partial class PrimaryActionButtonStyles : Styles
{
    public PrimaryActionButtonStyles(IServiceProvider? serviceProvider = null) =>
        AvaloniaXamlLoader.Load(serviceProvider, this);
}

public class PrimaryActionButton : TemplatedControl
{

    public static readonly StyledProperty<double> MainButtonWidthProperty =
        AvaloniaProperty.Register<PrimaryActionButton, double>(nameof(MainButtonWidth), defaultValue: 220d);

    public static readonly StyledProperty<double> MenuSizeProperty =
        AvaloniaProperty.Register<PrimaryActionButton, double>(nameof(MenuSize), defaultValue: 52d);

    public static readonly StyledProperty<MainButtonState> StateProperty =
        AvaloniaProperty.Register<PrimaryActionButton, MainButtonState>(nameof(State));

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<PrimaryActionButton, string?>(nameof(Label));

    public static readonly StyledProperty<string?> ReadoutProperty =
        AvaloniaProperty.Register<PrimaryActionButton, string?>(nameof(Readout));

    public static readonly StyledProperty<string?> SubLineProperty =
        AvaloniaProperty.Register<PrimaryActionButton, string?>(nameof(SubLine));

    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<PrimaryActionButton, double>(nameof(Ratio));

    public static readonly StyledProperty<bool> IsIndeterminateProperty =
        AvaloniaProperty.Register<PrimaryActionButton, bool>(nameof(IsIndeterminate));

    public static readonly StyledProperty<GameTheme> AccentProperty =
        AvaloniaProperty.Register<PrimaryActionButton, GameTheme>(nameof(Accent), defaultValue: GameTheme.Endfield);

    public static readonly StyledProperty<ICommand?> CommandProperty =
        AvaloniaProperty.Register<PrimaryActionButton, ICommand?>(nameof(Command));

    public static readonly StyledProperty<object?> CommandParameterProperty =
        AvaloniaProperty.Register<PrimaryActionButton, object?>(nameof(CommandParameter));

    public static readonly StyledProperty<IReadOnlyList<ActionMenuEntry>?> MenuItemsProperty =
        AvaloniaProperty.Register<PrimaryActionButton, IReadOnlyList<ActionMenuEntry>?>(nameof(MenuItems));

    public static readonly StyledProperty<bool> IsMenuVisibleProperty =
        AvaloniaProperty.Register<PrimaryActionButton, bool>(nameof(IsMenuVisible), defaultValue: true);

    public static readonly StyledProperty<string?> MenuTooltipProperty =
        AvaloniaProperty.Register<PrimaryActionButton, string?>(nameof(MenuTooltip));

    public static readonly StyledProperty<bool> IsMotionReducedProperty =
        AvaloniaProperty.Register<PrimaryActionButton, bool>(nameof(IsMotionReduced));

    public static readonly DirectProperty<PrimaryActionButton, double> PillMinWidthProperty =
        AvaloniaProperty.RegisterDirect<PrimaryActionButton, double>(
            nameof(PillMinWidth), o => o.PillMinWidth);

    public static readonly DirectProperty<PrimaryActionButton, double> SubLineMaxWidthProperty =
        AvaloniaProperty.RegisterDirect<PrimaryActionButton, double>(
            nameof(SubLineMaxWidth), o => o.SubLineMaxWidth);

    private const double MenuGap = 8;

    private double _pillMinWidth;
    private double _subLineMaxWidth;
    private ActionPillButton? _pill;

    /// <summary>内部主操作区域进入，用于让外部下载浮窗避开相邻菜单按钮。</summary>
    public event EventHandler<PointerEventArgs>? PrimaryPointerEntered;

    /// <summary>内部主操作区域离开。</summary>
    public event EventHandler<PointerEventArgs>? PrimaryPointerExited;

    public PrimaryActionButton()
    {
        Styles.Add(new PrimaryActionButtonStyles());

        UpdateAccentPseudoClasses(Accent);
        UpdateSubLinePseudoClass(SubLine);
        UpdateMetrics();
    }

    public double MainButtonWidth
    {
        get => GetValue(MainButtonWidthProperty);
        set => SetValue(MainButtonWidthProperty, value);
    }

    public double MenuSize
    {
        get => GetValue(MenuSizeProperty);
        set => SetValue(MenuSizeProperty, value);
    }

    public MainButtonState State
    {
        get => GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string? Readout
    {
        get => GetValue(ReadoutProperty);
        set => SetValue(ReadoutProperty, value);
    }

    public string? SubLine
    {
        get => GetValue(SubLineProperty);
        set => SetValue(SubLineProperty, value);
    }

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public bool IsIndeterminate
    {
        get => GetValue(IsIndeterminateProperty);
        set => SetValue(IsIndeterminateProperty, value);
    }

    public GameTheme Accent
    {
        get => GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public ICommand? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }

    public IReadOnlyList<ActionMenuEntry>? MenuItems
    {
        get => GetValue(MenuItemsProperty);
        set => SetValue(MenuItemsProperty, value);
    }

    public bool IsMenuVisible
    {
        get => GetValue(IsMenuVisibleProperty);
        set => SetValue(IsMenuVisibleProperty, value);
    }

    public string? MenuTooltip
    {
        get => GetValue(MenuTooltipProperty);
        set => SetValue(MenuTooltipProperty, value);
    }

    public bool IsMotionReduced
    {
        get => GetValue(IsMotionReducedProperty);
        set => SetValue(IsMotionReducedProperty, value);
    }

    public double PillMinWidth
    {
        get => _pillMinWidth;
        private set => SetAndRaise(PillMinWidthProperty, ref _pillMinWidth, value);
    }

    public double SubLineMaxWidth
    {
        get => _subLineMaxWidth;
        private set => SetAndRaise(SubLineMaxWidthProperty, ref _subLineMaxWidth, value);
    }

    protected override Type StyleKeyOverride => typeof(PrimaryActionButton);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        DetachPillEvents();
        base.OnApplyTemplate(e);

        _pill = e.NameScope.Find("PART_Pill") as ActionPillButton;
        if (_pill is null) return;

        _pill.PointerEntered += OnPillPointerEntered;
        _pill.PointerExited += OnPillPointerExited;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == AccentProperty) UpdateAccentPseudoClasses(Accent);
        else if (change.Property == SubLineProperty) UpdateSubLinePseudoClass(SubLine);
        else if (change.Property == MainButtonWidthProperty ||
                 change.Property == MenuSizeProperty ||
                 change.Property == IsMenuVisibleProperty)
        {
            UpdateMetrics();
        }
    }

    private void UpdateMetrics()
    {
        PillMinWidth = Math.Max(0, MainButtonWidth - (IsMenuVisible ? MenuSize + MenuGap : 0));
        SubLineMaxWidth = MainButtonWidth * 2;
    }

    private void UpdateAccentPseudoClasses(GameTheme accent)
    {
        PseudoClasses.Set(":endfield", accent is GameTheme.Endfield or GameTheme.Theme3);
        PseudoClasses.Set(":arknights", accent == GameTheme.Arknights);
        PseudoClasses.Set(":popucom", accent == GameTheme.Popucom);
    }

    private void UpdateSubLinePseudoClass(string? subLine) =>
        PseudoClasses.Set(":subline", !string.IsNullOrWhiteSpace(subLine));

    private void OnPillPointerEntered(object? sender, PointerEventArgs e) =>
        PrimaryPointerEntered?.Invoke(this, e);

    private void OnPillPointerExited(object? sender, PointerEventArgs e) =>
        PrimaryPointerExited?.Invoke(this, e);

    private void DetachPillEvents()
    {
        if (_pill is null) return;
        _pill.PointerEntered -= OnPillPointerEntered;
        _pill.PointerExited -= OnPillPointerExited;
        _pill = null;
    }
}

public class ActionPillButton : Button
{
    public static readonly StyledProperty<MainButtonState> StateProperty =
        AvaloniaProperty.Register<ActionPillButton, MainButtonState>(nameof(State));

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<ActionPillButton, string?>(nameof(Label));

    public static readonly StyledProperty<string?> ReadoutProperty =
        AvaloniaProperty.Register<ActionPillButton, string?>(nameof(Readout));

    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<ActionPillButton, double>(nameof(Ratio));

    public static readonly StyledProperty<bool> IsIndeterminateProperty =
        AvaloniaProperty.Register<ActionPillButton, bool>(nameof(IsIndeterminate));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<ActionPillButton, IBrush?>(nameof(AccentBrush));

    public ActionPillButton()
    {
        UpdateStatePseudoClasses(State);
        UpdateReadoutPseudoClass(Readout);
    }

    public MainButtonState State
    {
        get => GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string? Readout
    {
        get => GetValue(ReadoutProperty);
        set => SetValue(ReadoutProperty, value);
    }

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public bool IsIndeterminate
    {
        get => GetValue(IsIndeterminateProperty);
        set => SetValue(IsIndeterminateProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(ActionPillButton);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == StateProperty) UpdateStatePseudoClasses(State);
        else if (change.Property == ReadoutProperty) UpdateReadoutPseudoClass(Readout);
    }

    private void UpdateStatePseudoClasses(MainButtonState state)
    {
        var kind = KindOf(state);
        PseudoClasses.Set(":kind-accent", kind == PillKind.Accent);
        PseudoClasses.Set(":kind-progress", kind == PillKind.Progress);
        PseudoClasses.Set(":kind-muted", kind == PillKind.Muted);
        PseudoClasses.Set(":kind-warning", kind == PillKind.Warning);
        PseudoClasses.Set(":kind-error", kind == PillKind.Error);
        PseudoClasses.Set(":kind-outline-accent", kind == PillKind.OutlineAccent);
        PseudoClasses.Set(":kind-outline", kind == PillKind.Outline);
        PseudoClasses.Set(":kind-inert", kind == PillKind.Inert);

        var icon = IconOf(state);
        PseudoClasses.Set(":icon-download", icon == PillIcon.Download);
        PseudoClasses.Set(":icon-play", icon == PillIcon.Play);
        PseudoClasses.Set(":icon-playring", icon == PillIcon.PlayRing);
        PseudoClasses.Set(":icon-pause", icon == PillIcon.Pause);
        PseudoClasses.Set(":icon-alert", icon == PillIcon.Alert);
        PseudoClasses.Set(":icon-clock", icon == PillIcon.Clock);
        PseudoClasses.Set(":icon-spinner", icon == PillIcon.Spinner);
        PseudoClasses.Set(":icon-none", icon == PillIcon.None);
    }

    private void UpdateReadoutPseudoClass(string? readout) =>
        PseudoClasses.Set(":readout", !string.IsNullOrWhiteSpace(readout));

    private static PillKind KindOf(MainButtonState state) => state switch
    {
        MainButtonState.DownloadGame or
            MainButtonState.UpdateGame or
            MainButtonState.StartGame or
            MainButtonState.ContinueDownload => PillKind.Accent,

        MainButtonState.Downloading or
            MainButtonState.CheckingDownloadZip or
            MainButtonState.Installing or
            MainButtonState.CheckingGameComplete => PillKind.Progress,

        MainButtonState.InGame or
            MainButtonState.PrepareStartGame or
            MainButtonState.QueuingDownload => PillKind.Muted,

        MainButtonState.DownloadPaused => PillKind.Warning,
        MainButtonState.DownloadExcept => PillKind.Error,

        MainButtonState.NeedLogin or MainButtonState.NeedPurchase => PillKind.OutlineAccent,
        MainButtonState.Booked or MainButtonState.Unbook => PillKind.Outline,

        _ => PillKind.Inert,
    };

    private static PillIcon IconOf(MainButtonState state) => state switch
    {
        MainButtonState.DownloadGame or
            MainButtonState.UpdateGame or
            MainButtonState.ContinueDownload or
            MainButtonState.Downloading => PillIcon.Download,

        MainButtonState.StartGame => PillIcon.Play,
        MainButtonState.InGame => PillIcon.PlayRing,
        MainButtonState.DownloadPaused => PillIcon.Pause,
        MainButtonState.DownloadExcept => PillIcon.Alert,
        MainButtonState.QueuingDownload => PillIcon.Clock,

        MainButtonState.PrepareStartGame or
            MainButtonState.CheckingDownloadZip or
            MainButtonState.Installing or
            MainButtonState.CheckingGameComplete => PillIcon.Spinner,

        _ => PillIcon.None,
    };

    private enum PillKind
    {
        Accent,
        Progress,
        Muted,
        Warning,
        Error,
        OutlineAccent,
        Outline,
        Inert,
    }

    private enum PillIcon
    {
        None,
        Download,
        Play,
        PlayRing,
        Pause,
        Alert,
        Clock,
        Spinner,
    }
}

public class ActionProgressFill : Control
{
    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<ActionProgressFill, double>(nameof(Ratio));

    public static readonly StyledProperty<double> PhaseProperty =
        AvaloniaProperty.Register<ActionProgressFill, double>(nameof(Phase));

    public static readonly StyledProperty<bool> IsIndeterminateProperty =
        AvaloniaProperty.Register<ActionProgressFill, bool>(nameof(IsIndeterminate));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<ActionProgressFill, IBrush?>(nameof(Fill));

    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        AvaloniaProperty.Register<ActionProgressFill, CornerRadius>(nameof(CornerRadius));

    private static readonly IBrush SheenBrush = CreateSheenBrush();

    static ActionProgressFill()
    {
        AffectsRender<ActionProgressFill>(
            RatioProperty,
            PhaseProperty,
            IsIndeterminateProperty,
            FillProperty,
            CornerRadiusProperty);
    }

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public double Phase
    {
        get => GetValue(PhaseProperty);
        set => SetValue(PhaseProperty, value);
    }

    public bool IsIndeterminate
    {
        get => GetValue(IsIndeterminateProperty);
        set => SetValue(IsIndeterminateProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0 || Fill is not { } fill) return;

        var radius = Math.Min(CornerRadius.TopLeft > 0 ? CornerRadius.TopLeft : height / 2, height / 2);
        var clip = new RoundedRect(new Rect(0, 0, width, height), radius);

        using var _ = context.PushClip(clip);

        if (IsIndeterminate)
        {
            var bandWidth = Math.Max(height * 2, width * 0.3);
            var x = Phase * (width + bandWidth) - bandWidth;
            context.DrawRectangle(fill, null, new Rect(x, 0, bandWidth, height));
            return;
        }

        var filled = width * Math.Clamp(Ratio, 0, 1);
        if (filled <= 0) return;

        context.DrawRectangle(fill, null, new Rect(0, 0, filled, height));

        using var __ = context.PushClip(new Rect(0, 0, filled, height));

        var sheenWidth = height * 1.6;
        var sheenX = Phase * (filled + sheenWidth) - sheenWidth;
        context.DrawRectangle(SheenBrush, null, new Rect(sheenX, 0, sheenWidth, height));
    }

    private static IBrush CreateSheenBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0),
                new GradientStop(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF), 0.5),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1),
            },
        };

        return brush.ToImmutable();
    }
}
