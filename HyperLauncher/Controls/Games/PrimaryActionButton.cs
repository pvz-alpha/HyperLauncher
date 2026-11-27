using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using HyperLauncher.Presentation;
using HyperSDK.Models;

namespace HyperLauncher.Controls.Games;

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

    public static readonly StyledProperty<string?> HoverLabelProperty =
        AvaloniaProperty.Register<PrimaryActionButton, string?>(nameof(HoverLabel));
    public static readonly StyledProperty<string?> ActionTooltipProperty =
        AvaloniaProperty.Register<PrimaryActionButton, string?>(nameof(ActionTooltip));

    public static readonly StyledProperty<string?> SubLineProperty =
        AvaloniaProperty.Register<PrimaryActionButton, string?>(nameof(SubLine));

    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<PrimaryActionButton, double>(nameof(Ratio));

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

    public static readonly StyledProperty<string?> MenuLabelProperty =
        AvaloniaProperty.Register<PrimaryActionButton, string?>(nameof(MenuLabel));

    public static readonly StyledProperty<bool> IsMotionReducedProperty =
        AvaloniaProperty.Register<PrimaryActionButton, bool>(nameof(IsMotionReduced));

    public static readonly DirectProperty<PrimaryActionButton, double> PillMinWidthProperty =
        AvaloniaProperty.RegisterDirect<PrimaryActionButton, double>(
            nameof(PillMinWidth), o => o.PillMinWidth);

    public static readonly DirectProperty<PrimaryActionButton, double> SubLineMaxWidthProperty =
        AvaloniaProperty.RegisterDirect<PrimaryActionButton, double>(
            nameof(SubLineMaxWidth), o => o.SubLineMaxWidth);

    private const double MenuMargin = 16 + 4;

    private double _pillMinWidth;
    private double _subLineMaxWidth;
    private Border? _pillSurface;

    public event EventHandler? ActionHoverChanged;

    public bool IsActionHovered { get; private set; }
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

    public string? HoverLabel
    {
        get => GetValue(HoverLabelProperty);
        set => SetValue(HoverLabelProperty, value);
    }

    public string? ActionTooltip
    {
        get => GetValue(ActionTooltipProperty);
        set => SetValue(ActionTooltipProperty, value);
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

    public string? MenuLabel
    {
        get => GetValue(MenuLabelProperty);
        set => SetValue(MenuLabelProperty, value);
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
        if (_pillSurface is not null)
        {
            _pillSurface.PointerEntered -= OnActionEntered;
            _pillSurface.PointerExited -= OnActionExited;
        }
        SetActionHover(false);
        base.OnApplyTemplate(e);
        _pillSurface = e.NameScope.Find<Border>("PART_PillSurface");
        if (_pillSurface is null) return;
        _pillSurface.PointerEntered += OnActionEntered;
        _pillSurface.PointerExited += OnActionExited;
    }

    private void OnActionEntered(object? sender, PointerEventArgs e) =>
        SetActionHover(e.Pointer.Type != PointerType.Touch);

    private void OnActionExited(object? sender, PointerEventArgs e) => SetActionHover(false);

    private void SetActionHover(bool hovered)
    {
        if (IsActionHovered == hovered) return;
        IsActionHovered = hovered;
        ActionHoverChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == AccentProperty) UpdateAccentPseudoClasses(Accent);
        else if (change.Property == SubLineProperty) UpdateSubLinePseudoClass(SubLine);
        else if (change.Property == StateProperty) PseudoClasses.Set(":in-game", State == MainButtonState.InGame);
        else if (change.Property == MainButtonWidthProperty ||
                 change.Property == MenuSizeProperty ||
                 change.Property == IsMenuVisibleProperty)
        {
            UpdateMetrics();
        }
    }

    private void UpdateMetrics()
    {
        PillMinWidth = Math.Max(0, MainButtonWidth - (IsMenuVisible ? MenuSize + MenuMargin : 0));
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

}

/// <summary>
/// 主按钮的操作区，对照官方 Web 0.2.15 主按钮：胶囊背景使用主题色（悬停/按下变色），仅 游戏中/已预约/
/// 服务停止/不可用 显示禁用灰；进度只体现在图标外圈的进度环，不填充按钮、不显示百分比。
/// </summary>
public class ActionPillButton : Button
{
    public static readonly StyledProperty<MainButtonState> StateProperty =
        AvaloniaProperty.Register<ActionPillButton, MainButtonState>(nameof(State));

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<ActionPillButton, string?>(nameof(Label));

    public static readonly StyledProperty<string?> HoverLabelProperty =
        AvaloniaProperty.Register<ActionPillButton, string?>(nameof(HoverLabel));

    public static readonly DirectProperty<ActionPillButton, string?> DisplayLabelProperty =
        AvaloniaProperty.RegisterDirect<ActionPillButton, string?>(nameof(DisplayLabel), button => button.DisplayLabel);

    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<ActionPillButton, double>(nameof(Ratio));

    public static readonly StyledProperty<bool> IsMotionReducedProperty =
        AvaloniaProperty.Register<ActionPillButton, bool>(nameof(IsMotionReduced));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<ActionPillButton, IBrush?>(nameof(AccentBrush));

    public static readonly StyledProperty<IBrush?> AccentHoverBrushProperty =
        AvaloniaProperty.Register<ActionPillButton, IBrush?>(nameof(AccentHoverBrush));

    public static readonly StyledProperty<IBrush?> AccentPressedBrushProperty =
        AvaloniaProperty.Register<ActionPillButton, IBrush?>(nameof(AccentPressedBrush));

    public ActionPillButton() => UpdateVisualState();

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

    public string? HoverLabel
    {
        get => GetValue(HoverLabelProperty);
        set => SetValue(HoverLabelProperty, value);
    }

    public string? DisplayLabel
    {
        get;
        private set => SetAndRaise(DisplayLabelProperty, ref field, value);
    }

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public bool IsMotionReduced
    {
        get => GetValue(IsMotionReducedProperty);
        set => SetValue(IsMotionReducedProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public IBrush? AccentHoverBrush
    {
        get => GetValue(AccentHoverBrushProperty);
        set => SetValue(AccentHoverBrushProperty, value);
    }

    public IBrush? AccentPressedBrush
    {
        get => GetValue(AccentPressedBrushProperty);
        set => SetValue(AccentPressedBrushProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(ActionPillButton);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == StateProperty || change.Property == IsPointerOverProperty)
            UpdateVisualState();
        else if (change.Property == IsMotionReducedProperty)
            PseudoClasses.Set(":motion-reduced", Motion.IsReduced(IsMotionReduced));

        if (change.Property == LabelProperty || change.Property == HoverLabelProperty ||
            change.Property == IsPointerOverProperty)
            DisplayLabel = IsPointerOver ? HoverLabel ?? Label : Label;
    }

    /// <summary>
    /// 官方按 state 选择 normal/hover 两套 {外圈, 图标}；悬停时只有提供 hover 变体的状态才切换图标。
    /// </summary>
    private void UpdateVisualState()
    {
        var normal = NormalLook(State);
        var look = IsPointerOver && HoverLook(State) is { } hover ? hover : normal;

        PseudoClasses.Set(":disabled-look", IsDisabledLook(State));
        PseudoClasses.Set(":ring-progress", look.Ring == PillRing.Progress);
        PseudoClasses.Set(":ring-solid", look.Ring == PillRing.Solid);
        PseudoClasses.Set(":glyph-arrow", look.Glyph == PillGlyph.Arrow);
        PseudoClasses.Set(":glyph-pause", look.Glyph == PillGlyph.Pause);
        PseudoClasses.Set(":glyph-alert", look.Glyph == PillGlyph.Alert);
        PseudoClasses.Set(":glyph-clock", look.Glyph == PillGlyph.Clock);
        PseudoClasses.Set(":glyph-play", look.Glyph == PillGlyph.PlayCircle);
        PseudoClasses.Set(":glyph-spinner", look.Glyph == PillGlyph.Spinner);
        PseudoClasses.Set(":glyph-none", look.Glyph == PillGlyph.None);
        // 官方下载中箭头循环下潜；悬停时换成暂停图标，不再循环。
        PseudoClasses.Set(":arrow-loop", State == MainButtonState.Downloading && !IsPointerOver);
    }

    private static bool IsDisabledLook(MainButtonState state) => state is
        MainButtonState.InGame or
        MainButtonState.Booked or
        MainButtonState.GameServiceStopped or
        MainButtonState.DisableDownload;

    private static PillLook NormalLook(MainButtonState state) => state switch
    {
        MainButtonState.DownloadGame or MainButtonState.UpdateGame => new(PillRing.Solid, PillGlyph.Arrow),
        MainButtonState.ContinueDownload or MainButtonState.Downloading => new(PillRing.Progress, PillGlyph.Arrow),
        MainButtonState.DownloadPaused => new(PillRing.Progress, PillGlyph.Pause),
        MainButtonState.QueuingDownload => new(PillRing.Progress, PillGlyph.Clock),
        MainButtonState.DownloadExcept => new(PillRing.Progress, PillGlyph.Alert),
        MainButtonState.CheckingDownloadZip or
            MainButtonState.CheckingGameComplete or
            MainButtonState.Installing or
            MainButtonState.PrepareStartGame => new(PillRing.None, PillGlyph.Spinner),
        MainButtonState.StartGame or
            MainButtonState.NeedLogin or
            MainButtonState.NeedPurchase or
            MainButtonState.Unbook or
            MainButtonState.InGame or
            MainButtonState.Booked => new(PillRing.None, PillGlyph.PlayCircle),
        MainButtonState.GameServiceStopped or
            MainButtonState.DisableDownload => new(PillRing.Solid, PillGlyph.Alert),
        _ => new(PillRing.None, PillGlyph.None),
    };

    private static PillLook? HoverLook(MainButtonState state) => state switch
    {
        MainButtonState.Downloading => new(PillRing.Progress, PillGlyph.Pause),
        MainButtonState.DownloadPaused or
            MainButtonState.QueuingDownload or
            MainButtonState.DownloadExcept => new(PillRing.Progress, PillGlyph.Arrow),
        _ => null,
    };

    private readonly record struct PillLook(PillRing Ring, PillGlyph Glyph);

    private enum PillRing
    {
        None,
        Solid,
        Progress,
    }

    private enum PillGlyph
    {
        None,
        Arrow,
        Pause,
        Alert,
        Clock,
        PlayCircle,
        Spinner,
    }
}
