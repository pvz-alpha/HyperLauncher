using HyperSDK.Abstractions;
using HyperSDK.Install;
using ReactiveUI.Primitives.Signals;
using System.Text.Json;

namespace HyperSDK.Storage;

/// <summary>
/// 启动器与游戏设置的单写入者。内存快照先发布、磁盘写入经防抖和原子替换提交，读取损坏文件会隔离而不覆盖。
/// </summary>
public sealed class SettingsService : ISettingsService, IDisposable
{

    private static readonly TimeSpan FlushDebounce = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan MaxFlushDelay = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();

    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private readonly StateSignal<LauncherSettings> _launcher = new(new LauncherSettings());
    private readonly Signal<GameSettings> _gameChanged = new();
    private readonly IObservable<GameSettings> _gameChangedReplayed;
    private readonly Dictionary<string, GameSettings> _games = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Timer _flushTimer;

    private readonly string _dataDirectory;
    private readonly string _settingsFile;
    private readonly string _corruptFile;
    private readonly bool _importOfficialOnFirstRun;
    private readonly string? _officialIdentityKey;

    private LauncherSettings _launcherValue = new();
    private bool _dirty;
    private long _oldestDirtyTicks;
    private bool _disposed;

    public SettingsService(BootstrapContext bootstrap, bool importOfficialOnFirstRun = false)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);

        _dataDirectory = StoragePaths.Resolve(bootstrap.DataDirectory);
        _settingsFile = StoragePaths.SettingsFile(_dataDirectory);
        _corruptFile = StoragePaths.CorruptSettingsFile(_dataDirectory);
        _importOfficialOnFirstRun = importOfficialOnFirstRun;
        _officialIdentityKey = bootstrap.OfficialIdentityKey;

        _flushTimer = new Timer(static state => _ = ((SettingsService)state!).FlushInBackgroundAsync(),
            this, Timeout.Infinite, Timeout.Infinite);

        _gameChangedReplayed = Signal.Create<GameSettings>(Subscribe);
    }

    public string SettingsFilePath => _settingsFile;

    public LauncherSettings Launcher
    {
        get { lock (_gate) return _launcherValue; }
    }

    public IObservable<LauncherSettings> LauncherChanged => _launcher;

    public IObservable<GameSettings> GameChanged => _gameChangedReplayed;

    private IDisposable Subscribe(IObserver<GameSettings> observer)
    {
        lock (_gate)
        {
            if (_disposed)
            {

                foreach (var settings in _games.Values) observer.OnNext(settings);
                return _gameChanged.Subscribe(observer);
            }

            var subscription = _gameChanged.Subscribe(observer);
            foreach (var settings in _games.Values) observer.OnNext(settings);
            return subscription;
        }
    }

    public Task UpdateLauncherAsync(
        Func<LauncherSettings, LauncherSettings> mutate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var updated = mutate(_launcherValue);
            if (updated is null) return Task.CompletedTask;

            _launcherValue = updated;
            MarkDirty();
            _launcher.OnNext(updated);
        }

        return Task.CompletedTask;
    }

    public GameSettings GetGame(string appCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(appCode);

        lock (_gate)
        {
            return _games.TryGetValue(appCode, out var settings)
                ? settings
                : new GameSettings { AppCode = appCode };
        }
    }

    public Task UpdateGameAsync(
        string appCode,
        Func<GameSettings, GameSettings> mutate,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(appCode);
        ArgumentNullException.ThrowIfNull(mutate);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var current = _games.TryGetValue(appCode, out var existing)
                ? existing
                : new GameSettings { AppCode = appCode };
            var updated = mutate(current);
            if (updated is null) return Task.CompletedTask;

            updated = updated.AppCode == appCode ? updated : updated with { AppCode = appCode };

            _games[appCode] = updated;
            MarkDirty();
            _gameChanged.OnNext(updated);
        }

        return Task.CompletedTask;
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_disposed) return;
        }

        var existed = DurableFile.Exists(_settingsFile);
        var document = existed ? await ReadAsync(cancellationToken).ConfigureAwait(false) : null;

        if (!existed && _importOfficialOnFirstRun) document = ImportFromOfficial();
        document ??= new SettingsDocument();

        LauncherSettings launcher;
        GameSettings[] games;
        lock (_gate)
        {
            _launcherValue = document.Launcher ?? new LauncherSettings();
            _games.Clear();

            foreach (var (appCode, settings) in document.Games ?? [])
            {
                if (string.IsNullOrEmpty(appCode) || settings is null) continue;
                _games[appCode] = settings.AppCode == appCode
                    ? settings
                    : settings with { AppCode = appCode };
            }

            launcher = _launcherValue;
            games = [.. _games.Values];

            _launcher.OnNext(launcher);
            foreach (var settings in games) _gameChanged.OnNext(settings);
        }
    }

    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
        }

        return FlushCoreAsync(cancellationToken);
    }

    private async Task FlushCoreAsync(CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SettingsDocument snapshot;

            lock (_gate)
            {
                if (!_dirty) return;
                _dirty = false;
                snapshot = new SettingsDocument
                {
                    Launcher = _launcherValue,
                    Games = new Dictionary<string, GameSettings>(_games, StringComparer.Ordinal),
                };
            }

            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, StorageJsonContext.Default.SettingsDocument);
                await DurableFile.WriteAllBytesAtomicAsync(_settingsFile, bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lock (_gate) _dirty = true;
                throw;
            }
            catch
            {

                lock (_gate) _dirty = true;
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task FlushInBackgroundAsync()
    {
        try
        {
            await FlushCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {

        }
    }

    private void MarkDirty()
    {
        if (_disposed) return;

        var now = Environment.TickCount64;
        if (!_dirty)
        {
            _dirty = true;
            _oldestDirtyTicks = now;
        }

        var remainingBudget = (long)MaxFlushDelay.TotalMilliseconds - (now - _oldestDirtyTicks);
        var due = Math.Clamp(remainingBudget, 0, (long)FlushDebounce.TotalMilliseconds);

        try { _flushTimer.Change(due, Timeout.Infinite); }
        catch (ObjectDisposedException) {   }
    }

    private async Task<SettingsDocument?> ReadAsync(CancellationToken cancellationToken)
    {
        SettingsDocument? document;
        bool unparseable;

        try
        {
            await using var stream = DurableFile.OpenRead(_settingsFile);
            document = await JsonSerializer
                .DeserializeAsync(stream, StorageJsonContext.Default.SettingsDocument, cancellationToken)
                .ConfigureAwait(false);

            unparseable = document is null;
        }
        catch (JsonException)
        {
            document = null;
            unparseable = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {

            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {

            return null;
        }

        if (unparseable) Quarantine();
        return document;
    }

    private void Quarantine()
    {
        try
        {
            File.Move(LongPath.Ext(_settingsFile), LongPath.Ext(_corruptFile), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {

        }
    }

    private SettingsDocument ImportFromOfficial()
    {
        var document = new SettingsDocument();
        var official = OfficialConfigReader.TryRead(_officialIdentityKey);

        return official?.Language is { Length: > 0 } language
            ? document with { Launcher = document.Launcher with { Language = language } }
            : document;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _flushTimer.Dispose();

        try
        {
            FlushCoreAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception)
        {

        }

        _writeGate.Dispose();

        _launcher.OnCompleted();
        _gameChanged.OnCompleted();
    }
}
