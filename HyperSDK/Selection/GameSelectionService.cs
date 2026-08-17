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

    private string? _desiredUuid;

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
        _desiredUuid = settings.Launcher.LastGameUuid;

        _catalogSubscription = catalog.Games.Subscribe(Reconcile);
    }

    public IObservable<Game?> Current => _current;

    public Game? CurrentGame => _current.Value;

    public Task SelectAsync(string uuid, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(uuid)) return Task.CompletedTask;

        lock (_gate)
        {
            _desiredUuid = uuid;
        }

        var game = _catalog.Find(uuid);
        if (game is not null && !ReferenceEquals(game, _current.Value))
        {
            _current.OnNext(game);
            _telemetry?.Event("launcher_switch_game", new Dictionary<string, string>
            {
                ["uuid"] = uuid,
                ["app_code"] = game.AppCode ?? "",
            });
        }

        return PersistAsync(s => s with { LastGameUuid = uuid }, cancellationToken);
    }

    public Task ReorderAsync(IReadOnlyList<string> uuidsInOrder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uuidsInOrder);
        return PersistAsync(s => s with { GameOrder = [.. uuidsInOrder] }, cancellationToken);
    }

    private void Reconcile(IReadOnlyList<Game> games)
    {
        if (_disposed) return;

        string? desired;
        lock (_gate) desired = _desiredUuid;

        var resolved =
            (desired is { Length: > 0 }
                ? games.FirstOrDefault(g => string.Equals(g.Uuid, desired, StringComparison.Ordinal))
                : null)
            ?? games.FirstOrDefault();

        if (resolved?.Uuid == _current.Value?.Uuid && resolved is not null) return;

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
