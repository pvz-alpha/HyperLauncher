using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperSDK.Fakes;

public static class FakeData
{
    public const string EndfieldChannelUuid = "endfield-0000-0000-0000-000000000001";
    public const string ArknightsChannelUuid = "arknights-000-0000-0000-000000000002";
    public const string PopucomChannelUuid = "popucom-0000-0000-0000-000000000003";

    public const string EndfieldAppCode = "6LL0KJuqHBVz33WK";
    public const string PopucomAppCode = "Vp2jukCCSUGztqli";

    public const string ArknightsAppCode = "GzD1CpaWgmSq1wew";

    public static IReadOnlyList<Game> Games { get; } =
    [
        new Game
        {
            AppCode = EndfieldAppCode,
            ChannelUuid = EndfieldChannelUuid,
            GameName = "Endfield",
            DisplayName = "明日方舟：终末地",
            Theme = GameTheme.Endfield,
            State = GameState.Installed,
            IsGame = true,
        },
        new Game
        {
            AppCode = ArknightsAppCode,
            ChannelUuid = ArknightsChannelUuid,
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
            AppCode = PopucomAppCode,
            ChannelUuid = PopucomChannelUuid,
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
    private readonly StateSignal<IReadOnlyList<Game>> _games = new(FakeData.Games);

    public IObservable<IReadOnlyList<Game>> Games => _games;

    public IReadOnlyList<Game> Current => _games.Value;

    public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Game? Find(string appCode) =>
        _games.Value.FirstOrDefault(g => string.Equals(g.AppCode, appCode, StringComparison.Ordinal));
}

public sealed class FakeGameRegistry : IGameRegistry
{
    private readonly StateSignal<IReadOnlyList<InstalledGame>> _installed = new(
    [
        new InstalledGame
        {
            AppCode = FakeData.EndfieldAppCode,
            InstallPath = @"D:\Games\Endfield Game",
            Version = "1.0.0",
            SizeOnDisk = 48_318_382_080,
            InstalledAt = DateTimeOffset.Now.AddDays(-9),
        },
    ]);

    public IObservable<IReadOnlyList<InstalledGame>> Installed => _installed;

    public IReadOnlyList<InstalledGame> Current => _installed.Value;

    public InstalledGame? Find(string appCode) =>
        _installed.Value.FirstOrDefault(g => string.Equals(g.AppCode, appCode, StringComparison.Ordinal));

    public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task RegisterAsync(InstalledGame game, CancellationToken cancellationToken = default)
    {
        _installed.OnNext([.. _installed.Value.Where(g => g.AppCode != game.AppCode), game]);
        return Task.CompletedTask;
    }

    public Task UnregisterAsync(string appCode, CancellationToken cancellationToken = default)
    {
        _installed.OnNext([.. _installed.Value.Where(g => g.AppCode != appCode)]);
        return Task.CompletedTask;
    }
}

public sealed class FakeGameSelectionService(IGameCatalogService catalog) : IGameSelectionService
{
    private readonly StateSignal<Game?> _current = new(catalog.Current is [var game, ..] ? game : null);
    private readonly IGameCatalogService _catalog = catalog;

    public IObservable<Game?> Current => _current;

    public Game? CurrentGame => _current.Value;

    public Task SelectAsync(string appCode, CancellationToken cancellationToken = default)
    {
        var game = _catalog.Find(appCode);
        if (game is not null) _current.OnNext(game);
        return Task.CompletedTask;
    }

    public Task ReorderAsync(IReadOnlyList<string> appCodesInOrder, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
