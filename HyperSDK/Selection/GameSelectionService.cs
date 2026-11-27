using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperSDK.Selection;

public sealed class GameSelectionService : IGameSelectionService, IDisposable
{
    private readonly IGameCatalogService _catalog;
    private readonly ISettingsService _settings;
    private readonly ITelemetry? _telemetry;
    private readonly StateSignal<Game?> _current = new(null);
    private readonly IDisposable _catalogSubscription;
    private readonly Lock _gate = new();

    private string? _desiredAppCode;

    private bool _disposed;

    public GameSelectionService(
        IGameCatalogService catalog,
        ISettingsService settings,
        ITelemetry? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(settings);

        _catalog = catalog;
        _settings = settings;
        _telemetry = telemetry;
        _desiredAppCode = settings.Launcher.LastGameAppCode;

        _catalogSubscription = catalog.Games.Subscribe(Reconcile);
    }

    public IObservable<Game?> Current => _current;

    public Game? CurrentGame => _current.Value;

    public Task SelectAsync(string appCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(appCode)) return Task.CompletedTask;

        lock (_gate)
        {
            _desiredAppCode = appCode;
        }

        var game = _catalog.Find(appCode);
        if (game is not null && !ReferenceEquals(game, _current.Value))
        {
            _current.OnNext(game);
            _telemetry?.Event("launcher_switch_game", new Dictionary<string, string>
            {
                ["app_code"] = game.AppCode ?? "",
            });
        }

        return PersistAsync(s => s with { LastGameAppCode = appCode }, cancellationToken);
    }

    public Task ReorderAsync(IReadOnlyList<string> appCodesInOrder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appCodesInOrder);
        // 顺序更新直接走设置写入口并透传异常，避免 MCP 等调用方在写入失败时误判为成功。
        string[] order = [.. appCodesInOrder];
        return _settings.UpdateLauncherAsync(s => s with { GameOrder = order }, cancellationToken);
    }

    private void Reconcile(IReadOnlyList<Game> games)
    {
        if (_disposed) return;

        string? desired;
        lock (_gate) desired = _desiredAppCode;

        var resolved =
            (desired is { Length: > 0 }
                ? games.FirstOrDefault(g => string.Equals(g.AppCode, desired, StringComparison.Ordinal))
                : null)
            ?? (games.Count > 0 ? games[0] : null);

        if (resolved?.AppCode == _current.Value?.AppCode && resolved is not null) return;

        _current.OnNext(resolved);
    }

    private async Task PersistAsync(
        Func<LauncherSettings, LauncherSettings> mutate,
        CancellationToken cancellationToken)
    {
        try
        {
            await _settings.UpdateLauncherAsync(mutate, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {

            _telemetry?.Log(TelemetryLevel.Warning, "Failed to persist game selection.", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _catalogSubscription.Dispose();
        _current.Dispose();
    }
}
