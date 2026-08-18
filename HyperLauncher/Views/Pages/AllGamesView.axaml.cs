using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using HyperLauncher.Controls;
using HyperLauncher.Composition;
using HyperLauncher.ViewModels;

namespace HyperLauncher.Views.Pages;

public partial class AllGamesView : UserControl
{
    private readonly ReorderGesture _reorder;
    private IDisposable? _activation;

    public AllGamesView()
    {
        InitializeComponent();

        Root.DataContext = AppHost.Get<AllGamesViewModel>();

        _reorder = new ReorderGesture(
            surface: GridSurface,
            orientation: Orientation.Horizontal,
            count: () => ViewModel?.Games.Count ?? 0,
            containerAt: CardAt,
            indicator: ShowIndicator,
            move: (from, to) => ViewModel?.Move(from, to),
            commit: () => ViewModel?.PersistOrder.Execute().Subscribe(),
            click: OpenGameAt,
            scroll: () => RowList.Scroll as ScrollViewer);

        GridSurface.SizeChanged += OnSurfaceSizeChanged;
    }

    private AllGamesViewModel? ViewModel => Root.DataContext as AllGamesViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _activation = ViewModel?.Activator.Activate();
        _reorder.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _reorder.Detach();
        _activation?.Dispose();
        _activation = null;

        base.OnDetachedFromVisualTree(e);
    }

    private void OnSurfaceSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ViewModel?.SetViewportWidth(e.NewSize.Width);

    private Control? CardAt(int index)
    {
        if (ViewModel is not { } vm) return null;

        var columns = Math.Max(1, vm.ColumnCount);
        if (RowList.ContainerFromIndex(index / columns) is not { } rowContainer) return null;

        return rowContainer.FindDescendantOfType<ItemsControl>()?.ContainerFromIndex(index % columns);
    }

    private void OpenGameAt(int index)
    {
        if (ViewModel is not { } vm) return;
        if ((uint)index >= (uint)vm.Games.Count) return;

        vm.OpenGame.Execute(vm.Games[index]).Subscribe();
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
