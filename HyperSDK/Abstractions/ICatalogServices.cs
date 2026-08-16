using HyperSDK.Models;

namespace HyperSDK.Abstractions;

public interface IGameCatalogService
{

    IObservable<IReadOnlyList<Game>> Games { get; }

    IReadOnlyList<Game> Current { get; }

    Task RefreshAsync(CancellationToken cancellationToken = default);

    Game? Find(string uuid);
}

public interface IGameRegistry
{
    IObservable<IReadOnlyList<InstalledGame>> Installed { get; }

    IReadOnlyList<InstalledGame> Current { get; }

    InstalledGame? Find(string uuid);

    Task RefreshAsync(CancellationToken cancellationToken = default);

    Task RegisterAsync(InstalledGame game, CancellationToken cancellationToken = default);

    Task UnregisterAsync(string uuid, CancellationToken cancellationToken = default);
}

public sealed record InstalledGame
{
    public string Uuid { get; init; } = "";

    public string InstallPath { get; init; } = "";

    public string? Version { get; init; }

    public string? ExecutablePath { get; init; }

    public long SizeOnDisk { get; init; }

    public DateTimeOffset? InstalledAt { get; init; }

    public bool NeedsRepair { get; init; }
}

public interface IGameSelectionService
{

    IObservable<Game?> Current { get; }

    Game? CurrentGame { get; }

    Task SelectAsync(string uuid, CancellationToken cancellationToken = default);

    Task ReorderAsync(IReadOnlyList<string> uuidsInOrder, CancellationToken cancellationToken = default);
}
