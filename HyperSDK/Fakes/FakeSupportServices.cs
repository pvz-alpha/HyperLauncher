using System.Collections.Concurrent;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;

namespace HyperSDK.Fakes;

public sealed class FakeSettingsService : ISettingsService
{
    private readonly StateSignal<LauncherSettings> _launcher = new(new LauncherSettings());
    private readonly Signal<GameSettings> _gameChanged = new();
    private readonly ConcurrentDictionary<string, GameSettings> _games = new(StringComparer.Ordinal);

    public LauncherSettings Launcher => _launcher.Value;

    public IObservable<LauncherSettings> LauncherChanged => _launcher;

    public IObservable<GameSettings> GameChanged => _gameChanged;

    public Task UpdateLauncherAsync(
        Func<LauncherSettings, LauncherSettings> mutate,
        CancellationToken cancellationToken = default)
    {
        _launcher.OnNext(mutate(_launcher.Value));
        return Task.CompletedTask;
    }

    public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public GameSettings GetGame(string appCode) =>
        _games.GetOrAdd(appCode, static id => new GameSettings { AppCode = id });

    public Task UpdateGameAsync(
        string appCode,
        Func<GameSettings, GameSettings> mutate,
        CancellationToken cancellationToken = default)
    {
        var updated = mutate(GetGame(appCode));
        _games[appCode] = updated;
        _gameChanged.OnNext(updated);
        return Task.CompletedTask;
    }

    public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class FakeLocalizationService : ILocalizationService
{
    private readonly StateSignal<string> _language = new("zh-CN");

    public string Language => _language.Value;

    public IReadOnlyList<LocaleInfo> Available { get; } =
    [
        new("zh-CN", "简体中文", "Simplified Chinese"),
        new("zh-TW", "繁體中文", "Traditional Chinese"),
        new("en-US", "English", "English"),
        new("ja-JP", "日本語", "Japanese"),
        new("ko-KR", "한국어", "Korean"),
    ];

    public IObservable<string> LanguageChanged => _language;

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        var cut = key.LastIndexOf('.');
        return cut >= 0 && cut < key.Length - 1 ? key[(cut + 1)..] : key;
    }

    public string Format(string key, params object?[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, Get(key), args);

    public Task SetLanguageAsync(string language, CancellationToken cancellationToken = default)
    {
        _language.OnNext(language);
        return Task.CompletedTask;
    }
}

public sealed class FakeAccountService : IAccountService
{
    private readonly StateSignal<UserInfo?> _user = new(null);

    public IObservable<UserInfo?> User => _user;

    public IObservable<RxVoid> SessionExpired { get; } = new Signal<RxVoid>();
    public IObservable<AccountRestriction> SessionRestricted { get; } = new Signal<AccountRestriction>();

    public UserInfo? CurrentUser => _user.Value;

    public Task RestoreAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task ValidateSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<PhoneCodeResult> SendPhoneCodeAsync(
        string phone,
        AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PhoneCodeResult { Sent = true });

    public Task<UserInfo> SignInWithPasswordAsync(
        string phone,
        string password,
        AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default)
    {
        var user = new UserInfo { UserId = "10000000", Token = "design-token", Phone = phone };
        _user.OnNext(user);
        return Task.FromResult(user);
    }

    public Task<UserInfo> SignInWithPhoneCodeAsync(
        string phone,
        string code,
        AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default) =>
        SignInWithPasswordAsync(phone, code, verify, cancellationToken);

    public Task<ScanLoginTicket> CreateScanLoginAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ScanLoginTicket("design-scan", "https://example.invalid/"));

    public Task<ScanLoginResult> PollScanLoginAsync(ScanLoginTicket ticket, CancellationToken cancellationToken = default) =>
        Task.FromResult<ScanLoginResult>(ScanLoginProgress.Waiting);

    public Task<Uri> CreateBrowserSignInLinkAsync(Uri destination, string language, CancellationToken cancellationToken = default) =>
        Task.FromResult(destination);

    public Task<Uri?> CreateRecoveryLinkAsync(AccountRestriction restriction, string language, CancellationToken cancellationToken = default) =>
        Task.FromResult<Uri?>(null);

    public Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        _user.OnNext(null);
        return Task.CompletedTask;
    }
}

public sealed class FakeTokenStore : ITokenStore
{
    private string? _token;

    public Task<string?> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_token);

    public Task WriteAsync(string token, CancellationToken cancellationToken = default)
    {
        _token = token;
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        _token = null;
        return Task.CompletedTask;
    }
}

public sealed class FakeContentService : IContentService
{
    private readonly StateSignal<MainContent?> _content = new(MainContent.Empty);
    private readonly StateSignal<ContentUpdate> _updates =
        new(new ContentUpdate("", "", MainContent.Empty));

    public IObservable<MainContent?> Content => _content;

    public IObservable<ContentUpdate> Updates => _updates;

    public MainContent? CurrentContent => _content.Value;

    public ContentUpdate CurrentUpdate => _updates.Value;

    public Task<MainContent?> LoadAsync(string appCode, string language, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _updates.OnNext(new(appCode, language.ToLowerInvariant(), _content.Value));
        return Task.FromResult<MainContent?>(_content.Value);
    }

    public Task RefreshAsync(string appCode, string language, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<MainContent?> PreloadAsync(string appCode, string language, CancellationToken cancellationToken = default) =>
        Task.FromResult(_content.Value);

    public Task<GetSurveyPotResponse?> LoadSurveyAsync(string appCode, long lastTime, CancellationToken cancellationToken = default) =>
        Task.FromResult<GetSurveyPotResponse?>(null);

    public Task<GetKanbanResponse?> LoadDashboardAsync(
        string appCode,
        GameAccount? account = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<GetKanbanResponse?>(null);

    public Task<IReadOnlyList<GameImageEntry>> LoadGameImagesAsync(
        IReadOnlyList<string> appCodes,
        string language,
        CacheMode cacheMode,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<GameImageEntry>>([]);

    public Task<IReadOnlyList<GameAccount>?> LoadGameAccountsAsync(string appCode, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<GameAccount>?>([]);
}

public sealed class FakeGameProcessLauncher : IGameProcessLauncher
{
    private readonly StateSignal<IReadOnlySet<string>> _running =
        new(new HashSet<string>(StringComparer.Ordinal));
    private readonly Signal<string> _exited = new();

    public IObservable<IReadOnlySet<string>> Running => _running;

    public IObservable<string> Exited => _exited;

    public bool IsRunning(string appCode) => _running.Value.Contains(appCode);

    public async Task<GameLaunchResult> LaunchAsync(
        InstalledGame game,
        GameSettings settings,
        CancellationToken cancellationToken = default)
    {
        _running.OnNext(new HashSet<string>(_running.Value, StringComparer.Ordinal) { game.AppCode });

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(8), CancellationToken.None).ConfigureAwait(false);
            var next = new HashSet<string>(_running.Value, StringComparer.Ordinal);
            next.Remove(game.AppCode);
            _running.OnNext(next);
            _exited.OnNext(game.AppCode);
        }, CancellationToken.None);

        await Task.Yield();
        return new GameLaunchResult
        {
            Started = true,
            ProcessId = 4242,
            CommandLine = $"\"{game.ExecutablePath ?? "game.exe"}\" {settings.LaunchArguments}".TrimEnd(),
        };
    }
}

public sealed class FakeShortcutService : IShortcutService
{
    private readonly HashSet<string> _created = [with(StringComparer.OrdinalIgnoreCase)];

    public Task<bool> CreateDesktopShortcutAsync(
        string name,
        string targetPath,
        string? arguments = null,
        string? iconPath = null,
        CancellationToken cancellationToken = default)
    {
        _created.Add(name);
        return Task.FromResult(true);
    }

    public bool DesktopShortcutExists(string name) => _created.Contains(name);
}

public sealed class FakeMicrocodeService : IMicrocodeService
{
    public Task<MicrocodeInfo?> CheckAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<MicrocodeInfo?>(null);

    public Uri AdvisoryUri { get; } = new("https://www.intel.com/content/www/us/en/support/articles/000097294.html");
}

public sealed class FakeHardwareInfo : IHardwareInfo
{
    public Task<HardwareSnapshot> GetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new HardwareSnapshot
        {
            CpuName = "Unknown CPU",
            OsVersion = Environment.OSVersion.VersionString,
            TotalPhysicalMemory = 0,
        });
}

public sealed class TraceTelemetry : ITelemetry
{
    public void Event(string name, IReadOnlyDictionary<string, string>? properties = null)
    {
        var detail = properties is { Count: > 0 }
            ? " " + string.Join(' ', properties.Select(p => $"{p.Key}={p.Value}"))
            : "";
        System.Diagnostics.Trace.WriteLine($"[event] {name}{detail}");
    }

    public void Log(TelemetryLevel level, string message, Exception? exception = null) =>
        System.Diagnostics.Trace.WriteLine(
            exception is null ? $"[{level}] {message}" : $"[{level}] {message} :: {exception}");
}
