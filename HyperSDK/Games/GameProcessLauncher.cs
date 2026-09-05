using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Install;

namespace HyperSDK.Games;

public sealed class GameProcessLauncher : IGameProcessLauncher, IDisposable
{

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorBadExeFormat = 193;
    private const int ErrorElevationRequired = 740;
    private const int ErrorCancelled = 1223;

    private static readonly string[] ForeignLauncherBinaries =
    [
        "Launcher.exe", "Games.exe", "Updater.exe", "Patch.exe", "Uninstall.exe",
    ];

    private static readonly IReadOnlySet<string> Empty = new HashSet<string>(StringComparer.Ordinal);

    private readonly BootstrapContext _bootstrap;
    private readonly ISettingsService _settings;
    private readonly GameLaunchProfile _profile;
    private readonly RunningGameStore _store;
    private readonly ILocalizationService? _localization;
    private readonly ITelemetry? _telemetry;
    private readonly IGameInjectionService? _injection;

    private readonly ConcurrentDictionary<int, TrackedProcess> _tracked = new();
    private readonly StateSignal<IReadOnlySet<string>> _running = new(Empty);
    private readonly Signal<string> _exited = new();
    private readonly Lock _publishLock = new();

    private bool _disposed;

    public GameProcessLauncher(
        BootstrapContext bootstrap,
        ISettingsService settings,
        GameLaunchProfile? profile = null,
        ILocalizationService? localization = null,
        ITelemetry? telemetry = null,
        IGameInjectionService? injection = null)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(settings);

        _bootstrap = bootstrap;
        _settings = settings;
        _profile = profile ?? GameLaunchProfile.Default;
        _localization = localization;
        _telemetry = telemetry;
        _injection = injection;
        _store = new RunningGameStore(bootstrap.DataDirectory);
    }

    public IObservable<IReadOnlySet<string>> Running => _running;

    public IObservable<string> Exited => _exited;

    public bool IsRunning(string appCode) => _running.Value.Contains(appCode);

    public GameLaunchProfile Profile => _profile;

    public bool TryGetProcessId(string appCode, out int processId)
    {
        foreach (var tracked in _tracked.Values)
        {
            if (!string.Equals(tracked.AppCode, appCode, StringComparison.Ordinal)) continue;
            processId = tracked.ProcessId;
            return true;
        }

        processId = 0;
        return false;
    }

    public async Task<GameLaunchResult> LaunchAsync(
        InstalledGame game,
        GameSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (TryGetProcessId(game.AppCode, out var alreadyRunning))
        {
            return new GameLaunchResult
            {
                Started = false,
                ProcessId = alreadyRunning,
                Error = Text(TextKeys.AlreadyRunning),
            };
        }

        var (executable, appCode, detectedSubChannel) = await ResolveTargetAsync(game, cancellationToken)
            .ConfigureAwait(false);
        if (executable is null)
        {
            return new GameLaunchResult { Started = false, Error = Text(TextKeys.NotFound) };
        }

        if (IsForeignLauncherBinary(executable))
        {
            return new GameLaunchResult
            {
                Started = false,
                CommandLine = GameCommandLineBuilder.Quote(executable),
                Error = Text(TextKeys.Failed),
            };
        }

        var commandLine = GameCommandLineBuilder.Build(new GameLaunchRequest
        {
            ExecutablePath = executable,
            Language = _localization?.Language ?? _settings.Launcher.Language,
            SubChannel = detectedSubChannel ?? _bootstrap.SubChannel,
            AppCode = appCode,
            RenderMode = settings.RenderMode,
            UserArguments = settings.LaunchArguments,
            Profile = _profile,
        });

        var workingDirectory = Path.GetDirectoryName(executable) ?? game.InstallPath;

        cancellationToken.ThrowIfCancellationRequested();
        return await Start(game.AppCode, executable, workingDirectory, commandLine, settings.Injection, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ReattachAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var records = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        var reattached = 0;

        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (record.ProcessId <= 0 || _tracked.ContainsKey(record.ProcessId)) continue;

            var process = TryOpenRecorded(record);
            if (process is null) continue;

            Attach(record.AppCode, process, record.StartedAt, record.ExecutablePath, record.CommandLine, record.Elevated);
            reattached++;
        }

        PublishRunning();

        if (records.Count > 0) _store.ScheduleSave(Snapshot);

        if (reattached > 0)
        {
            _telemetry?.Event("launcher_game_reattach", new Dictionary<string, string>
            {
                ["count"] = reattached.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        }
    }

    private async Task<GameLaunchResult> Start(
        string appCode,
        string executable,
        string workingDirectory,
        GameCommandLine commandLine,
        GameInjectionSettings injectionSettings,
        CancellationToken cancellationToken)
    {
        Process? process;
        // app.manifest 要求启动器以管理员身份运行，普通 CreateProcess 会让游戏继承该令牌，
        // 这与官方 Games.exe 的启动链一致。SDK 被单独承载时仍保留 runas 回退。
        var elevated = Environment.IsPrivilegedProcess;

        try
        {
            process = Process.Start(PlainStartInfo(executable, workingDirectory, commandLine));
        }
        catch (Win32Exception refused) when (refused.NativeErrorCode == ErrorElevationRequired)
        {

            elevated = true;

            try
            {
                process = Process.Start(ElevatedStartInfo(executable, workingDirectory, commandLine));
            }
            catch (Win32Exception declined) when (declined.NativeErrorCode == ErrorCancelled)
            {

                _telemetry?.Log(TelemetryLevel.Info, $"Elevation declined for {appCode}.");
                return new GameLaunchResult { Started = false, CommandLine = commandLine.FullCommandLine };
            }
            catch (Win32Exception failed)
            {
                return Failure(appCode, failed, commandLine);
            }
        }
        catch (Win32Exception failed)
        {
            return Failure(appCode, failed, commandLine);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or PlatformNotSupportedException)
        {
            _telemetry?.Log(TelemetryLevel.Error, $"Launch of {appCode} failed.", ex);
            return new GameLaunchResult
            {
                Started = false,
                CommandLine = commandLine.FullCommandLine,
                Error = Text(TextKeys.Failed),
            };
        }

        if (process is null)
        {

            return new GameLaunchResult
            {
                Started = false,
                CommandLine = commandLine.FullCommandLine,
                Error = Text(TextKeys.Failed),
            };
        }

        // 注入在独立线程执行；Process.Start 后不能把耗时的 Win32 调用放回 Avalonia 调度线程。
        if (_injection is not null && injectionSettings.Enabled && injectionSettings.DllPaths is { Count: > 0 })
        {
            GameInjectionResult injection;
            try
            {
                injection = await Task.Run(
                        () => _injection.Inject(process.Id, injectionSettings),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or IOException)
            {
                TerminateUntrackedProcess(process);
                _telemetry?.Log(TelemetryLevel.Error, $"DLL injection for {appCode} failed.", ex);
                return new GameLaunchResult
                {
                    Started = false,
                    ProcessId = process.Id,
                    CommandLine = commandLine.FullCommandLine,
                    Error = Text(TextKeys.Failed),
                };
            }

            if (!injection.Succeeded || cancellationToken.IsCancellationRequested)
            {
                TerminateUntrackedProcess(process);
                _telemetry?.Event("launcher_game_injection_failed", new Dictionary<string, string>
                {
                    ["app_code"] = appCode,
                    ["method"] = injectionSettings.Method.ToString(),
                    ["count"] = injectionSettings.DllPaths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["injected"] = injection.InjectedCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["error"] = (injection.Win32Error ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
                return new GameLaunchResult
                {
                    Started = false,
                    ProcessId = process.Id,
                    CommandLine = commandLine.FullCommandLine,
                    Error = Text(TextKeys.Failed),
                };
            }

            _telemetry?.Event("launcher_game_injection", new Dictionary<string, string>
            {
                ["app_code"] = appCode,
                ["method"] = injectionSettings.Method.ToString(),
                ["count"] = injection.InjectedCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        }

        var startedAt = StartTimeOf(process);
        Attach(appCode, process, startedAt, executable, commandLine.FullCommandLine, elevated);
        PublishRunning();
        _store.ScheduleSave(Snapshot);

        _telemetry?.Event("launcher_game_launch", new Dictionary<string, string>
        {
            ["app_code"] = appCode,
            ["pid"] = process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["elevated"] = elevated ? "1" : "0",
        });

        return new GameLaunchResult
        {
            Started = true,
            ProcessId = process.Id,
            CommandLine = commandLine.FullCommandLine,
        };
    }

    private static void TerminateUntrackedProcess(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(2_000);
        }
        catch (Exception)
        {
            // 进程可能已自行退出；失败路径不能把它登记到 RunningGameStore。
        }
        finally
        {
            process.Dispose();
        }
    }

    private static ProcessStartInfo PlainStartInfo(string executable, string workingDirectory, GameCommandLine commandLine) =>
        new()
        {
            FileName = executable,
            Arguments = commandLine.Arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };

    private static ProcessStartInfo ElevatedStartInfo(string executable, string workingDirectory, GameCommandLine commandLine) =>
        new()
        {
            FileName = executable,
            Arguments = commandLine.Arguments,
            WorkingDirectory = workingDirectory,

            UseShellExecute = true,
            Verb = "runas",
        };

    private GameLaunchResult Failure(string appCode, Win32Exception exception, GameCommandLine commandLine)
    {
        _telemetry?.Log(
            TelemetryLevel.Error,
            $"Launch of {appCode} failed with Win32 error {exception.NativeErrorCode}.",
            exception);

        return new GameLaunchResult
        {
            Started = false,
            CommandLine = commandLine.FullCommandLine,
            Error = Text(exception.NativeErrorCode switch
            {
                ErrorFileNotFound or ErrorPathNotFound => TextKeys.NotFound,
                ErrorBadExeFormat => TextKeys.Invalid,
                ErrorAccessDenied => TextKeys.Failed,
                _ => TextKeys.Failed,
            }),
        };
    }

    private void Attach(
        string appCode,
        Process process,
        DateTimeOffset startedAt,
        string? executable,
        string? commandLine,
        bool elevated)
    {
        var tracked = new TrackedProcess
        {
            AppCode = appCode,
            Process = process,
            ProcessId = process.Id,
            StartedAt = startedAt,
            ExecutablePath = executable,
            CommandLine = commandLine,
            Elevated = elevated,
        };

        _tracked[tracked.ProcessId] = tracked;

        try
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => Complete(tracked);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {

            _tracked.TryRemove(tracked.ProcessId, out _);
            tracked.Dispose();
            return;
        }

        if (HasExited(process)) Complete(tracked);
    }

    private void Complete(TrackedProcess tracked)
    {
        if (!tracked.TryComplete()) return;

        _tracked.TryRemove(tracked.ProcessId, out _);
        tracked.Dispose();

        var stillRunning = false;
        foreach (var other in _tracked.Values)
        {
            if (!string.Equals(other.AppCode, tracked.AppCode, StringComparison.Ordinal)) continue;
            stillRunning = true;
            break;
        }

        PublishRunning();
        _store.ScheduleSave(Snapshot);

        if (stillRunning) return;

        lock (_publishLock)
        {
            if (_disposed) return;
            _exited.OnNext(tracked.AppCode);
        }

        _telemetry?.Event("launcher_game_exit", new Dictionary<string, string>
        {
            ["app_code"] = tracked.AppCode,
            ["pid"] = tracked.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
    }

    private void PublishRunning()
    {
        var next = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tracked in _tracked.Values) next.Add(tracked.AppCode);

        lock (_publishLock)
        {
            if (_disposed) return;
            if (next.SetEquals(_running.Value)) return;
            _running.OnNext(next);
        }
    }

    private IReadOnlyList<RunningGameRecord> Snapshot() =>
    [
        .. _tracked.Values.Select(t => new RunningGameRecord
        {
            AppCode = t.AppCode,
            ProcessId = t.ProcessId,
            StartedAt = t.StartedAt,
            ExecutablePath = t.ExecutablePath,
            CommandLine = t.CommandLine,
            Elevated = t.Elevated,
        })
    ];

    private static Process? TryOpenRecorded(RunningGameRecord record)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(record.ProcessId);
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }

        var startedAt = StartTimeOf(process);
        if ((startedAt - record.StartedAt).Duration() > TimeSpan.FromSeconds(2))
        {
            process.Dispose();
            return null;
        }

        return process;
    }

    private static DateTimeOffset StartTimeOf(Process process)
    {
        try
        {
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {

            return DateTimeOffset.UtcNow;
        }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static async Task<(string? Executable, string? AppCode, string? SubChannel)> ResolveTargetAsync(
        InstalledGame game, CancellationToken cancellationToken)
    {
        var recorded = !string.IsNullOrWhiteSpace(game.ExecutablePath) && DurableFile.Exists(game.ExecutablePath)
            ? Normalise(game.ExecutablePath)
            : null;

        if (recorded is not null && string.IsNullOrWhiteSpace(game.InstallPath))
            return (recorded, AppCodeOf(recorded), null);

        if (string.IsNullOrWhiteSpace(game.InstallPath)) return (null, null, null);

        var detected = await GameProbe
            .ProbeAsync(game.InstallPath, InstallOrigin.Detected, cancellationToken)
            .ConfigureAwait(false);

        var executable = recorded
            ?? (detected?.ExecutablePath is { Length: > 0 } path ? Normalise(path) : null);

        return (
            executable,
            detected?.AppCode ?? (executable is null ? null : AppCodeOf(executable)),
            detected?.Config?.SubChannel);
    }

    private static string? AppCodeOf(string executable) =>
        KnownGames.ByProductName(Path.GetFileNameWithoutExtension(executable))?.AppCode;

    private static string? Normalise(string path)
    {
        try { return LongPath.Full(path); }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }
    }

    private static bool IsForeignLauncherBinary(string executable)
    {
        var name = Path.GetFileName(executable);
        return ForeignLauncherBinaries.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private string Text(string key) => _localization?.Get(key) ?? key;

    private static class TextKeys
    {

        internal const string NotFound = "bootstrap.not_find_hg_exe";

        internal const string Invalid = "bootstrap.hg_exe_invalid";

        internal const string Failed = "bootstrap.hg_exe_run_failed";

        internal const string AlreadyRunning = "download.game_process_detected_running_whether_end_game";
    }

    public void Dispose()
    {
        lock (_publishLock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        foreach (var tracked in _tracked.Values)
        {
            _tracked.TryRemove(tracked.ProcessId, out _);

            tracked.TryComplete();
            tracked.Dispose();
        }

        _running.Dispose();
        _exited.Dispose();
    }

    private sealed class TrackedProcess : IDisposable
    {
        private int _completed;

        public required string AppCode { get; init; }
        public required Process Process { get; init; }
        public required int ProcessId { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public string? ExecutablePath { get; init; }
        public string? CommandLine { get; init; }
        public bool Elevated { get; init; }

        public bool TryComplete() => Interlocked.Exchange(ref _completed, 1) == 0;

        public void Dispose()
        {
            try { Process.Dispose(); }
            catch (InvalidOperationException) { }
        }
    }
}
