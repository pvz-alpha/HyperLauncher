namespace HyperSDK.Abstractions;

/// <summary>加载、观察和持久化启动器与游戏设置。</summary>
public interface ISettingsService
{
    /// <summary>获取当前启动器设置快照。</summary>
    LauncherSettings Launcher { get; }

    /// <summary>启动器设置变化流。</summary>
    IObservable<LauncherSettings> LauncherChanged { get; }

    /// <summary>以不可变变换更新启动器设置。</summary>
    Task UpdateLauncherAsync(
        Func<LauncherSettings, LauncherSettings> mutate,
        CancellationToken cancellationToken = default);

    /// <summary>立即把待写设置刷新到磁盘。</summary>
    Task FlushAsync(CancellationToken cancellationToken = default);

    /// <summary>获取指定游戏的设置快照。</summary>
    GameSettings GetGame(string appCode);

    /// <summary>任一游戏设置变化流。</summary>
    IObservable<GameSettings> GameChanged { get; }

    /// <summary>以不可变变换更新指定游戏设置。</summary>
    Task UpdateGameAsync(
        string appCode,
        Func<GameSettings, GameSettings> mutate,
        CancellationToken cancellationToken = default);

    /// <summary>从持久化存储加载设置。</summary>
    Task LoadAsync(CancellationToken cancellationToken = default);
}

/// <summary>提供本地化资源查询和语言切换。</summary>
public interface ILocalizationService
{

    /// <summary>获取当前语言标签。</summary>
    string Language { get; }

    /// <summary>获取可选语言列表。</summary>
    IReadOnlyList<LocaleInfo> Available { get; }

    /// <summary>语言变化流。</summary>
    IObservable<string> LanguageChanged { get; }

    /// <summary>按资源键获取本地化文本。</summary>
    string this[string key] { get; }

    /// <summary>按资源键获取本地化文本。</summary>
    string Get(string key);

    /// <summary>按资源键格式化本地化文本。</summary>
    string Format(string key, params object?[] args);

    /// <summary>切换并持久化当前语言。</summary>
    Task SetLanguageAsync(string language, CancellationToken cancellationToken = default);
}

public sealed record LocaleInfo(string Tag, string NativeName, string EnglishName);
