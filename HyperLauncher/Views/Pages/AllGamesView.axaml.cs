using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.Controls.Games;
using HyperLauncher.Presentation;
using HyperLauncher.Services.Shell;
using HyperLauncher.ViewModels.Games;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;

namespace HyperLauncher.Views.Pages;

/// <summary>
/// 全部游戏页的视图协调器，负责页面入退场和横向拖动排序手势，不保存业务状态。
/// </summary>
public partial class AllGamesView : UserControl
{
    private static readonly TimeSpan EnterDuration = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan HoverPreloadDelay = TimeSpan.FromMilliseconds(200);

    private readonly ReorderGesture _reorder;
    private readonly AllGamesViewModel _viewModel;
    private readonly INavigationService _navigation;
    private readonly ISettingsService _settings;

    private IDisposable? _activation;
    private IDisposable? _navigationWatch;
    private IDisposable? _transitionWatch;
    private IDisposable? _hoverPreload;
    private GameCard? _hoveredCard;
    private bool _isExiting;
    private int _motionGeneration;

    public AllGamesView()
    {
        InitializeComponent();
        IsHitTestVisible = false;

        _viewModel = AppHost.Get<AllGamesViewModel>();
        Root.DataContext = _viewModel;
        _navigation = AppHost.Get<INavigationService>();
        _settings = AppHost.Get<ISettingsService>();

        _reorder = new ReorderGesture(
            surface: GridSurface,
            orientation: Orientation.Horizontal,
            count: () => _viewModel.Games.Count,
            containerAt: CardAt,
            indicator: ShowIndicator,
            move: _viewModel.Move,
            commit: () => _viewModel.PersistOrder.Execute().Subscribe(),
            click: OpenGameAt,
            scroll: () => RowList.Scroll as ScrollViewer);

        GridSurface.SizeChanged += OnSurfaceSizeChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _activation = _viewModel.Activator.Activate();
        _reorder.Attach();

        _navigationWatch = _navigation.Current
            .DistinctUntilChanged()
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(OnPageChanged);

        _transitionWatch = _navigation.Transitioning
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(OnTransitioning);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelHoverPreload();
        _reorder.Detach();
        _navigationWatch?.Dispose();
        _navigationWatch = null;
        _transitionWatch?.Dispose();
        _transitionWatch = null;
        _activation?.Dispose();
        _activation = null;
        Interlocked.Increment(ref _motionGeneration);
        _isExiting = false;
        SetMotionState(opacity: 1, offsetX: 0, duration: null, isInteractive: true);

        base.OnDetachedFromVisualTree(e);
    }

    private void OnPageChanged(AppPage page)
    {
        IsHitTestVisible = page == AppPage.AllGames;
        if (page != AppPage.AllGames)
        {
            _isExiting = false;
            Interlocked.Increment(ref _motionGeneration);
            SetMotionState(opacity: 0, offsetX: -20, duration: null, isInteractive: false);
            return;
        }

        _isExiting = false;
        var generation = Interlocked.Increment(ref _motionGeneration);
        SetMotionState(opacity: 0, offsetX: -20, duration: null, isInteractive: false);

        if (Motion.IsReduced(_settings.Launcher.ReduceMotion))
        {
            SetMotionState(opacity: 1, offsetX: 0, duration: null, isInteractive: true);
            return;
        }

        // 延后一帧写入目标值，确保 Avalonia 已先渲染隐藏起点而不是跳过入场动画。
        Dispatcher.UIThread.Post(() =>
        {
            if (generation == Volatile.Read(ref _motionGeneration) &&
                _navigation.CurrentPage == AppPage.AllGames &&
                !_isExiting)
            {
                SetMotionState(opacity: 1, offsetX: 0, EnterDuration, isInteractive: true);
            }
        }, DispatcherPriority.Render);
    }

    private void OnTransitioning(NavigationTransition transition)
    {
        if (transition.From != AppPage.AllGames) return;
        if (transition.To == AppPage.AllGames)
        {
            // 快速切回全部游戏时撤销尚未完成的退场。
            _isExiting = false;
            Interlocked.Increment(ref _motionGeneration);
            SetMotionState(opacity: 1, offsetX: 0, EnterDuration, isInteractive: true);
            return;
        }
        CancelHoverPreload();

        _isExiting = true;
        Interlocked.Increment(ref _motionGeneration);
        SetMotionState(opacity: 0, offsetX: -10, ExitDuration, isInteractive: false);
    }

    private void SetMotionState(
        double opacity,
        double offsetX,
        TimeSpan? duration,
        bool isInteractive)
    {
        MotionContent.Transitions = duration is { } value
            ? BuildTransitions(value)
            : null;
        MotionContent.Opacity = opacity;
        MotionContent.RenderTransform = Translate(offsetX);
        MotionContent.IsHitTestVisible = isInteractive;
        MotionContent.IsEnabled = isInteractive;
    }

    private static Transitions BuildTransitions(TimeSpan duration) =>
    [
        new DoubleTransition
        {
            Property = OpacityProperty,
            Duration = duration,
            Easing = new SplineEasing(0.42, 0, 0.58, 1),
        },
        new TransformOperationsTransition
        {
            Property = RenderTransformProperty,
            Duration = duration,
            Easing = new SplineEasing(0.42, 0, 0.58, 1),
        },
    ];

    private static TransformOperations Translate(double x)
    {
        var transform = TransformOperations.CreateBuilder(1);
        transform.AppendTranslate(x, 0);
        return transform.Build();
    }

    private void OnSurfaceSizeChanged(object? sender, SizeChangedEventArgs e) =>
        _viewModel.SetViewportWidth(e.NewSize.Width);

    private void OnCardPointerEntered(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Mouse && !_isExiting &&
            sender is GameCard { DataContext: GameTileViewModel tile } card)
        {
            _viewModel.Preview(tile);
            CancelHoverPreload();
            _hoveredCard = card;
            _hoverPreload = DispatcherTimer.RunOnce(() => _ = _viewModel.PreloadAsync(tile), HoverPreloadDelay);
        }
    }

    private void OnCardPointerExited(object? sender, PointerEventArgs e)
    {
        if (ReferenceEquals(sender, _hoveredCard)) CancelHoverPreload();
    }

    private void CancelHoverPreload()
    {
        _hoverPreload?.Dispose();
        _hoverPreload = null;
        _hoveredCard = null;
    }

    private Control? CardAt(int index)
    {
        var columns = Math.Max(1, _viewModel.ColumnCount);
        if (RowList.ContainerFromIndex(index / columns) is not { } rowContainer) return null;

        return rowContainer.FindDescendantOfType<ItemsControl>()?.ContainerFromIndex(index % columns);
    }

    private void OpenGameAt(int index)
    {
        if ((uint)index >= (uint)_viewModel.Games.Count) return;

        _viewModel.OpenGame.Execute(_viewModel.Games[index]).Subscribe();
    }

    private void ShowIndicator(Rect? area)
    {
        if (area is not { } rect)
        {
            DropIndicator.IsVisible = false;
            return;
        }

        Canvas.SetLeft(DropIndicator, rect.X);
        Canvas.SetTop(DropIndicator, rect.Y);
        DropIndicator.Width = rect.Width;
        DropIndicator.Height = rect.Height;
        DropIndicator.IsVisible = true;
    }
}
