using System.Reactive.Linq;
using System.Reactive.Subjects;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperSDK.Fakes;

public static class FakeData
{
    public const string EndfieldUuid = "endfield-0000-0000-0000-000000000001";
    public const string ArknightsUuid = "arknights-000-0000-0000-000000000002";
    public const string PopucomUuid = "popucom-0000-0000-0000-000000000003";

    public const string EndfieldAppCode = "6LL0KJuqHBVz33WK";
    public const string PopucomAppCode = "Vp2jukCCSUGztqli";

    public const string ArknightsAppCode = "GzD1CpaWgmSq1wew";

    public static IReadOnlyList<Game> Games { get; } =
    [
        new Game
        {
            Uuid = EndfieldUuid,
            AppCode = EndfieldAppCode,
            GameName = "Endfield",
            DisplayName = "明日方舟：终末地",
            Theme = GameTheme.Endfield,
            State = GameState.Installed,
            IsGame = true,
        },
        new Game
        {
            Uuid = ArknightsUuid,
            AppCode = ArknightsAppCode,
            GameName = "Arknights",
            DisplayName = "明日方舟",
            Theme = GameTheme.Arknights,
            State = GameState.Download,
            IsGame = true,
            DownloadState = new DownloadState
            {
                Step = DownloadPhase.Download,
                Progress = new DownloadProgress
                {
                    From = 0,
                    To = 32_212_254_720,
                    Value = 11_274_289_152,
                    Speed = 18_874_368,
                    RemainingTime = 1_110,
                },
            },
        },
        new Game
        {
            Uuid = PopucomUuid,
            AppCode = PopucomAppCode,
            GameName = "POPUCOM",
            DisplayName = "泡姆泡姆",
            Theme = GameTheme.Popucom,
            State = GameState.Uninstalled,
            IsGame = true,
        },
    ];
}

public sealed class FakeGameCatalogService : IGameCatalogService
{
    private readonly BehaviorSubject<IReadOnlyList<Game>> _games = new(FakeData.Games);

    public IObservable<IReadOnlyList<Game>> Games => _games;

    public IReadOnlyList<Game> Current => _games.Value;

    public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Game? Find(string uuid) =>
        _games.Value.FirstOrDefault(g => string.Equals(g.Uuid, uuid, StringComparison.Ordinal));
}

public sealed class FakeGameRegistry : IGameRegistry
{
    private readonly BehaviorSubject<IReadOnlyList<InstalledGame>> _installed = new(
    [
        new InstalledGame
        {
            Uuid = FakeData.EndfieldUuid,
            InstallPath = @"D:\Games\Endfield Game",
            Version = "1.0.0",
            SizeOnDisk = 48_318_382_080,
            InstalledAt = DateTimeOffset.Now.AddDays(-9),
        },
    ]);

    public IObservable<IReadOnlyList<InstalledGame>> Installed => _installed;

    public IReadOnlyList<InstalledGame> Current => _installed.Value;

    public InstalledGame? Find(string uuid) =>
        _installed.Value.FirstOrDefault(g => string.Equals(g.Uuid, uuid, StringComparison.Ordinal));

    public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task RegisterAsync(InstalledGame game, CancellationToken cancellationToken = default)
    {
        _installed.OnNext([.. _installed.Value.Where(g => g.Uuid != game.Uuid), game]);
        return Task.CompletedTask;
    }

    public Task UnregisterAsync(string uuid, CancellationToken cancellationToken = default)
    {
        _installed.OnNext([.. _installed.Value.Where(g => g.Uuid != uuid)]);
        return Task.CompletedTask;
    }
}

public sealed class FakeGameSelectionService(IGameCatalogService catalog) : IGameSelectionService
{
    private readonly BehaviorSubject<Game?> _current = new(catalog.Current.FirstOrDefault());
    private readonly IGameCatalogService _catalog = catalog;

    public IObservable<Game?> Current => _current;

    public Game? CurrentGame => _current.Value;

    public Task SelectAsync(string uuid, CancellationToken cancellationToken = default)
    {
        var game = _catalog.Find(uuid);
        if (game is not null) _current.OnNext(game);
        return Task.CompletedTask;
    }

    public Task ReorderAsync(IReadOnlyList<string> uuidsInOrder, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
