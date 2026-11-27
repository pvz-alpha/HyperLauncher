using Avalonia.Threading;
using HyperLauncher.Presentation;
using HyperSDK.Abstractions;

namespace HyperLauncher.Services.Shell;

public enum AppPage
{

    GameHome,

    AllGames,

    NotAvailable,
}

/// <summary>维护主窗口页面导航和退场过渡。</summary>
public interface INavigationService
{
    /// <summary>当前页面变化流。</summary>
    IObservable<AppPage> Current { get; }

    /// <summary>页面切换开始事件流。</summary>
    IObservable<NavigationTransition> Transitioning { get; }

    /// <summary>获取当前页面。</summary>
    AppPage CurrentPage { get; }

    /// <summary>导航到指定页面。</summary>
    void NavigateTo(AppPage page);
}

public readonly record struct NavigationTransition(AppPage From, AppPage To);

public sealed class NavigationService : INavigationService, IDisposable
{
    private static readonly TimeSpan AllGamesExitDuration = TimeSpan.FromMilliseconds(100);

    private readonly ISettingsService _settings;
    private readonly IGameSelectionService _selection;
    private readonly StateSignal<AppPage> _current = new(AppPage.GameHome);
    private readonly Signal<NavigationTransition> _transitioning = new();

    private IDisposable? _pendingNavigation;
    private AppPage? _pendingPage;
    private int _navigationGeneration;

    public NavigationService(ISettingsService settings, IGameSelectionService selection)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _selection = selection;
    }

    public IObservable<AppPage> Current => _current;

    public IObservable<NavigationTransition> Transitioning => _transitioning;

    public AppPage CurrentPage => _current.Value;

    public void NavigateTo(AppPage page)
    {
        var target = ResolvePage(page);
        var from = _current.Value;
        if (_pendingNavigation is not null && _pendingPage == page) return;
        if (from == target && _pendingNavigation is null) return;

        _pendingNavigation?.Dispose();
        _pendingNavigation = null;
        _pendingPage = null;
        var generation = Interlocked.Increment(ref _navigationGeneration);

        if (from == target)
        {
            _transitioning.OnNext(new NavigationTransition(from, target));
            return;
        }

        if (from != AppPage.AllGames || Motion.IsReduced(_settings.Launcher.ReduceMotion))
        {
            _current.OnNext(target);
            return;
        }

        _transitioning.OnNext(new NavigationTransition(from, target));
        _pendingPage = page;
        _pendingNavigation = DispatcherTimer.RunOnce(() =>
        {
            _pendingNavigation = null;
            _pendingPage = null;
            if (generation == Volatile.Read(ref _navigationGeneration))
                _current.OnNext(ResolvePage(page));
        }, AllGamesExitDuration);
    }

    private AppPage ResolvePage(AppPage page) =>
        page == AppPage.GameHome && _selection.CurrentGame is null or { Show404Page: true }
            ? AppPage.NotAvailable : page;

    public void Dispose()
    {
        _pendingNavigation?.Dispose();
        _pendingNavigation = null;
        _pendingPage = null;
        _transitioning.Dispose();
        _current.Dispose();
    }
}
