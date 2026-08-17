namespace HyperSDK.Abstractions;

public interface ISettingsService
{
    LauncherSettings Launcher { get; }

    IObservable<LauncherSettings> LauncherChanged { get; }

    Task UpdateLauncherAsync(
        Func<LauncherSettings, LauncherSettings> mutate,
        CancellationToken cancellationToken = default);

    Task FlushAsync(CancellationToken cancellationToken = default);

    GameSettings GetGame(string uuid);

    IObservable<GameSettings> GameChanged { get; }

    Task UpdateGameAsync(
        string uuid,
        Func<GameSettings, GameSettings> mutate,
        CancellationToken cancellationToken = default);

    Task LoadAsync(CancellationToken cancellationToken = default);
}

public interface ILocalizationService
{

    string Language { get; }

    IReadOnlyList<LocaleInfo> Available { get; }

    IObservable<string> LanguageChanged { get; }

    string this[string key] { get; }

    string Get(string key);

    string Format(string key, params object?[] args);

    Task SetLanguageAsync(string language, CancellationToken cancellationToken = default);
}

public sealed record LocaleInfo(string Tag, string NativeName, string EnglishName);
