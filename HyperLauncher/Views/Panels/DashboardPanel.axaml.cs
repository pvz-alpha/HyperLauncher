using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.VisualTree;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperLauncher.ViewModels;
using HyperSDK.Abstractions;
using ReactiveUI;
using ReactiveUI.Avalonia;

namespace HyperLauncher.Views.Panels;

/// <summary>角色看板视图，负责向 ViewModel 反馈复制和用户交互，不自行拉取角色数据。</summary>
public partial class DashboardPanel : ReactiveUserControl<DashboardViewModel>
{
    public static readonly StyledProperty<bool> IsOpenProperty =
        AvaloniaProperty.Register<DashboardPanel, bool>(nameof(IsOpen));

    public static readonly StyledProperty<bool> IsMotionReducedProperty =
        AvaloniaProperty.Register<DashboardPanel, bool>(nameof(IsMotionReduced));

    public static readonly DirectProperty<DashboardPanel, double> ProgressRevealProperty =
        AvaloniaProperty.RegisterDirect<DashboardPanel, double>(nameof(ProgressReveal), panel => panel.ProgressReveal);

    private static readonly IEasing EaseOut = new SplineEasing { X1 = 0, Y1 = 0, X2 = 0.58, Y2 = 1 };
    private static readonly IEasing EaseInOut = new SplineEasing { X1 = 0.42, Y1 = 0, X2 = 0.58, Y2 = 1 };
    private static readonly TransformOperations ClosedTransform = TransformOperations.Parse("translateY(102px)");

    private readonly Transitions _slideTransitions = new()
    {
        new TransformOperationsTransition
        {
            Property = RenderTransformProperty,
            Duration = TimeSpan.FromMilliseconds(300),
            Easing = new SplineEasing { X1 = 0.4, Y1 = 0, X2 = 0.2, Y2 = 1 },
        },
    };

    private readonly List<EntranceTrack> _entranceTracks = [];
    private int _entranceGeneration;
    private double _progressReveal = 1d;

    public bool IsOpen
    {
        get => GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public bool IsMotionReduced
    {
        get => GetValue(IsMotionReducedProperty);
        set => SetValue(IsMotionReducedProperty, value);
    }

    public double ProgressReveal
    {
        get => _progressReveal;
        private set => SetAndRaise(ProgressRevealProperty, ref _progressReveal, value);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026",
        Justification = "ReactiveUI view activation observes IViewFor.ViewModel by expression. " +
                        "The UI assembly is rooted via TrimmerRootAssembly so that property survives trimming.")]
    public DashboardPanel()
    {
        InitializeComponent();

        this.WhenActivated((MultipleDisposable disposables) =>
        {
            if (ViewModel is not { } vm) return;

            vm.CopyUid
                .Where(static uid => !string.IsNullOrEmpty(uid))
                .Subscribe(uid => _ = CopyToClipboardAsync(vm, uid!))
                .DisposeWith(disposables);

            vm.WhenAnyValue(x => x.Snapshot, x => x.ShowsReadouts, static (snapshot, ready) => ready ? snapshot : null)
                .Select(snapshot => snapshot?.Identity)
                .DistinctUntilChanged()
                .Subscribe(_ => RestartReadoutEntrance())
                .DisposeWith(disposables);
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is not DashboardViewModel) DataContext = CreateViewModel();

        base.OnAttachedToVisualTree(e);
        ApplyOpenState(animate: false);
        RestartReadoutEntrance();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopReadoutEntrance();
        Surface.Transitions = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsOpenProperty)
        {
            ApplyOpenState(animate: true);
            RestartReadoutEntrance();
        }
        else if (change.Property == IsMotionReducedProperty && Motion.IsReduced(IsMotionReduced))
        {
            ApplyOpenState(animate: false);
            StopReadoutEntrance();
        }
    }

    private void ApplyOpenState(bool animate)
    {
        if (Surface is not { } surface) return;

        var useTransition = animate && IsEffectivelyVisible && this.IsAttachedToVisualTree() && !Motion.IsReduced(IsMotionReduced);
        surface.Transitions = useTransition ? _slideTransitions : null;
        surface.RenderTransform = IsOpen ? TransformOperations.Identity : ClosedTransform;
        IsHitTestVisible = IsOpen;
        surface.IsEnabled = IsOpen;
        if (!IsOpen) ToolTip.SetIsOpen(DashboardHelp, false);
    }

    private void RestartReadoutEntrance()
    {
        StopReadoutEntrance();
        if (!IsOpen || !IsEffectivelyVisible || Motion.IsReduced(IsMotionReduced) ||
            ViewModel is not { ShowsReadouts: true, Snapshot: { } snapshot } ||
            TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return;
        }

        var endfield = snapshot.IsEndfield;
        var backgroundDelay = endfield ? 100 : 0;
        AddTrack(RearLayer, backgroundDelay, 300, x: 40);
        AddTrack(MiddleLayer, backgroundDelay + 70, 300, x: 40);
        AddTrack(FrontLayer, backgroundDelay + 140, 300, x: 40);
        AddTrack(DashboardHelp, 0, 500);
        AddTrack(GameBadge, backgroundDelay, 500, x: -22, blur: true);
        AddTrack(CharacterReadout, backgroundDelay + 140, 500, x: -22, blur: true);

        if (endfield)
        {
            AddTrack(EndfieldDots, 240, 300, y: 80);
            AddTrack(EndfieldTicks, 240, 300, y: -80);
            AddTrack(EndfieldPattern, 240, 300);
            AddTrack(EndfieldSanity, 100, 500, x: -22, blur: true);
            AddTrack(EndfieldDaily, 350, 500, x: 32);
            AddTrack(EndfieldWeekly, 400, 500, x: 32);
            AddTrack(EndfieldProtocol, 450, 500, x: 32);
            AddTrack(EndfieldAuthority, 500, 500, x: 32);
            ProgressReveal = 0;
        }
        else
        {
            AddTrack(ArknightsDots, 140, 300, y: 60);
            AddTrack(RhodesEmblem, 140, 300, y: -60);
            AddTrack(ArknightsPattern, 140, 300);
            AddTrack(ArknightsSanity, 0, 500, x: -22, blur: true);
            AddTrack(ArknightsSanityDivider, 140, 300, x: 40);
            AddTrack(ArknightsDaily, 140, 500, x: -22, blur: true);
            AddTrack(ArknightsDailyDivider, 280, 300, x: 40);
            AddTrack(ArknightsWeekly, 280, 500, x: -22, blur: true);
            AddTrack(ArknightsRecruit, 420, 300, x: 30);
            AddTrack(ArknightsSecurity, 520, 300, x: 30);
            AddTrack(ArknightsAnnihilation, 620, 300, x: 30);
            AddTrack(ArknightsThemeSong, 720, 300, x: 30);
        }

        // 截断旧渲染回调，避免快速关开或切换角色时覆盖新一轮的起点。
        var generation = _entranceGeneration;
        TimeSpan? start = null;
        topLevel.RequestAnimationFrame(OnFrame);
        return;

        void OnFrame(TimeSpan now)
        {
            if (generation != _entranceGeneration) return;

            start ??= now;
            var elapsed = (now - start.Value).TotalMilliseconds;
            var finished = true;
            foreach (var track in _entranceTracks) finished &= track.Apply(elapsed);

            if (endfield) ProgressReveal = EaseInOut.Ease(Math.Clamp((elapsed - 500) / 600, 0, 1));

            if (finished && ProgressReveal >= 1) StopReadoutEntrance();
            else topLevel.RequestAnimationFrame(OnFrame);
        }
    }

    private void AddTrack(Control target, int delay, int duration, double x = 0, double y = 0, bool blur = false)
    {
        var track = new EntranceTrack(target, delay, duration, x, y, blur);
        track.Apply(0);
        _entranceTracks.Add(track);
    }

    private void StopReadoutEntrance()
    {
        _entranceGeneration++;
        foreach (var track in _entranceTracks) track.Reset();
        _entranceTracks.Clear();
        ProgressReveal = 1;
    }

    private sealed class EntranceTrack(Control target, int delay, int duration, double x, double y, bool blur)
    {
        private readonly TranslateTransform _translation = new();
        private readonly BlurEffect? _blur = blur ? new BlurEffect() : null;
        private bool _finished;

        public bool Apply(double elapsed)
        {
            if (_finished) return true;

            var time = Math.Clamp((elapsed - delay) / duration, 0, 1);
            if (time >= 1)
            {
                Reset();
                _finished = true;
                return true;
            }

            var progress = EaseOut.Ease(time);
            var remaining = 1 - progress;
            _translation.X = x * remaining;
            _translation.Y = y * remaining;
            target.Opacity = progress;
            target.RenderTransform = _translation;
            if (_blur is not null)
            {
                _blur.Radius = 20 * remaining;
                target.Effect = _blur;
            }
            return false;
        }

        public void Reset()
        {
            target.Opacity = 1;
            target.RenderTransform = null;
            target.Effect = null;
        }
    }

    private void OnShowDisclaimer(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button) ToolTip.SetIsOpen(button, true);
    }

    private static DashboardViewModel CreateViewModel() =>
        AppHost.IsBuilt
            ? new DashboardViewModel(
                AppHost.Get<IAccountService>(),
                AppHost.Get<IContentService>(),
                AppHost.Get<IGameSelectionService>(),
                AppHost.Get<ILocalizationService>(),
                AppHost.Get<IToastService>(),
                AppHost.Get<IDialogService>())
            : new DashboardViewModel();

    private async Task CopyToClipboardAsync(DashboardViewModel viewModel, string uid)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        try
        {
            await clipboard.SetTextAsync(uid);
            viewModel.NotifyUidCopied();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[dashboard] {ex}");
        }
    }
}
