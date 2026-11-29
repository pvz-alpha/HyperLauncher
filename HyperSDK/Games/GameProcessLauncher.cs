using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Install;
using HyperSDK.Orchestration;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;

namespace HyperSDK.Games;

public sealed class GameProcessLauncher : IGameProcessLauncher, IDisposable
{

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorBadExeFormat = 193;
    private const long EndfieldStartupRequiredBytes = 512L << 20;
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
    private readonly bool _writeLauncherMetadata;

    private readonly ConcurrentDictionary<int, TrackedProcess> _tracked = new();
    private readonly StateSignal<IReadOnlySet<string>> _running = new(Empty);
    private readonly Signal<string> _exited = new();
    private readonly Lock _publishLock = new();
    private readonly SemaphoreSlim _processScan = new(1);

    private bool _disposed;

    public GameProcessLauncher(
        BootstrapContext bootstrap,
        ISettingsService settings,
        GameLaunchProfile? profile = null,
        ILocalizationService? localization = null,
        ITelemetry? telemetry = null,
        IGameInjectionService? injection = null,
        bool writeLauncherMetadata = false)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(settings);

        _bootstrap = bootstrap;
        _settings = settings;
        _profile = profile ?? GameLaunchProfile.Default;
        _localization = localization;
        _telemetry = telemetry;
        _injection = injection;
        _writeLauncherMetadata = writeLauncherMetadata;
        _store = new RunningGameStore(bootstrap.DataDirectory);
    }

    public IObservable<IReadOnlySet<string>> Running => _running;

    public IObservable<string> Exited => _exited;

    public bool IsRunning(string appCode) => _running.Value.Contains(appCode);

    public GameLaunchProfile Profile => _profile;

    internal string? GamesExeDirectoryOverride { get; set; }

    internal bool DetachGamesExeChildConsole { get; set; }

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

        var known = KnownGames.ByIdentifier(game.AppCode) ?? KnownGames.ByIdentifier(appCode);
        if (known?.ProductName == "Endfield" &&
            DiskSpace.AvailableFor(game.InstallPath) is >= 0 and < EndfieldStartupRequiredBytes)
        {
            return new GameLaunchResult
            {
                Error = Text(TextKeys.StartupDiskSpace).Replace("%1", "", StringComparison.Ordinal)
                    .Replace("%2", "", StringComparison.Ordinal).Trim(),
                IsBlockedByLowDiskSpace = true,
            };
        }

        var deepProfiler = settings.DeepProfiler &&
            known?.SupportsDeepProfiler == true &&
            !string.IsNullOrWhiteSpace(_profile.DeepProfilerSwitch);
        var commandLine = GameCommandLineBuilder.Build(new GameLaunchRequest
        {
            ExecutablePath = executable,
            Language = _localization?.Language ?? _settings.Launcher.Language,
            SubChannel = detectedSubChannel ?? _bootstrap.SubChannel,
            AppCode = appCode,
            RenderMode = settings.RenderMode,
            DeepProfiler = deepProfiler,
            UserArguments = settings.LaunchArguments,
            Profile = _profile,
        });

        var workingDirectory = Path.GetDirectoryName(executable) ?? game.InstallPath;

        cancellationToken.ThrowIfCancellationRequested();
        var useGamesExe = settings.UseGamesExeLaunch && known?.SupportsGamesExeLaunch == true;
        var result = await Start(game.AppCode, executable, workingDirectory, game.InstallPath, commandLine, settings.Injection, useGamesExe, cancellationToken)
            .ConfigureAwait(false);
        if (result.Started && _writeLauncherMetadata && known?.ProductName == "Endfield")
        {
            // 元数据由实际运行的渠道决定，发行方界面切换后可能仍在启动旧渠道安装。
            var channel = GameChannel.Find(game.Channel, detectedSubChannel ?? game.SubChannel);
            var launcherAppCode = channel?.LauncherAppCode ?? _bootstrap.AppCode;
            try
            {
                await EndfieldLauncherMetadata.WriteAsync(game.InstallPath, launcherAppCode, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _telemetry?.Log(TelemetryLevel.Warning, "Could not write Endfield launcher metadata.", ex);
            }
        }

        if (deepProfiler && result.Started)
        {
            // 进程已启动，即使调用方随后取消，也要记录这次成功启动。
            await _settings.UpdateGameAsync(game.AppCode, current => current switch
            {
                { DeepProfiler: false } => current,
                { DeepProfilerLaunchCount: >= 9 } => current with { DeepProfiler = false, DeepProfilerLaunchCount = 10 },
                _ => current with { DeepProfilerLaunchCount = current.DeepProfilerLaunchCount + 1 },
            }, CancellationToken.None).ConfigureAwait(false);
        }
        return result;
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

    public async Task ScanInstalledProcessesAsync(
        IReadOnlyList<InstalledGame> installations, CancellationToken cancellationToken = default)
    {
        if (installations.Count == 0 || _disposed) return;

        await _processScan.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => Scan(installations, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _processScan.Release();
        }
    }

    private void Scan(IReadOnlyList<InstalledGame> installations, CancellationToken cancellationToken)
    {
        var roots = installations
            .SelectMany(static game => game.Installations.Count == 0
                ? [(game.AppCode, game.InstallPath)]
                : game.Installations.Select(installation => (game.AppCode, installation.InstallPath)))
            .Where(static game => !string.IsNullOrWhiteSpace(game.InstallPath))
            .Select(static game => (game.AppCode, Root: Normalise(game.InstallPath)))
            .Where(static game => game.Root is not null)
            .Select(static game => (game.AppCode, Root: Path.TrimEndingDirectorySeparator(game.Root!)))
            .Where(static game => game.Root != Path.GetPathRoot(game.Root))
            .OrderByDescending(static game => game.Root.Length)
            // 预先构造目录边界前缀，避免在每个 PID × 安装根配对中重复拼接分隔符。
            .Select(static game => (game.AppCode, Prefix: game.Root + Path.DirectorySeparatorChar))
            .ToArray();

        if (roots.Length == 0) return;
        var changed = false;
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (Win32Exception) { return; }
        try
        {
            for (var index = 0; index < processes.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed) return;
                var process = processes[index];
                if (process.Id == Environment.ProcessId || _tracked.ContainsKey(process.Id)) continue;

                var path = ProcessImage(process);
                if (path is null || IsForeignLauncherBinary(path)) continue;

                foreach (var (appCode, prefix) in roots)
                {
                    if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // 使用进程句柄追踪退出，后续扫描无需重复读取该进程的映像路径。
                    processes[index] = null!;
                    Attach(appCode, process, StartTimeOf(process), path, null, elevated: false);
                    changed = true;
                    break;
                }
            }
        }
        finally
        {
            foreach (var process in processes) process?.Dispose();
            if (changed && !_disposed)
            {
                PublishRunning();
                _store.ScheduleSave(Snapshot);
            }
        }
    }

    public async Task<bool> CloseTrackedGameAsync(string appCode, CancellationToken cancellationToken = default)
    {
        var processes = _tracked.Values.Where(process => process.AppCode == appCode).ToArray();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            foreach (var tracked in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var process = tracked.Process;
                try
                {
                    if (!HasExited(process) && tracked.ExecutablePath is { } expected &&
                        string.Equals(expected, ProcessImage(process), StringComparison.OrdinalIgnoreCase))
                        process.CloseMainWindow();
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
            foreach (var tracked in processes)
            {
                try { await tracked.Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }

        foreach (var tracked in processes)
            if (HasExited(tracked.Process)) Complete(tracked);

        return !IsRunning(appCode);
    }

    private async Task<GameLaunchResult> Start(
        string appCode,
        string executable,
        string workingDirectory,
        string? installPath,
        GameCommandLine commandLine,
        GameInjectionSettings injectionSettings,
        bool useGamesExe,
        CancellationToken cancellationToken)
    {
        Process? process;
        IDisposable? parentHost = null;
        // app.manifest 要求启动器以管理员身份运行，普通 CreateProcess 会让游戏继承该令牌，
        // 这与官方 Games.exe 的启动链一致。SDK 被单独承载时仍保留 runas 回退。
        var elevated = Environment.IsPrivilegedProcess;

        try
        {
            if (useGamesExe)
            {
                var platformProcess = GamesExeParentLauncher.ResolvePlatformProcessPath(workingDirectory, installPath);
                if (platformProcess is null)
                {
                    _telemetry?.Log(TelemetryLevel.Error, $"PlatformProcess.exe not found for {appCode} under '{workingDirectory}'.");
                    return new GameLaunchResult
                    {
                        Started = false,
                        CommandLine = commandLine.FullCommandLine,
                        Error = Text(TextKeys.NotFound),
                    };
                }

                var launcherDirectory = GamesExeDirectoryOverride ?? GamesExeParentLauncher.DefaultLauncherDirectory;
                try
                {
                    (process, parentHost) = await Task.Run(
                            () => GamesExeParentLauncher.Start(
                                platformProcess,
                                launcherDirectory,
                                executable,
                                workingDirectory,
                                commandLine,
                                DetachGamesExeChildConsole),
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Win32Exception failed)
                {
                    return Failure(appCode, failed, commandLine);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
                {
                    _telemetry?.Log(TelemetryLevel.Error, $"Games.exe launch of {appCode} failed.", ex);
                    return new GameLaunchResult
                    {
                        Started = false,
                        CommandLine = commandLine.FullCommandLine,
                        Error = Text(TextKeys.Failed),
                    };
                }
            }
            else
            {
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

            // 在任何可能终止并释放 Process 的路径之前先缓存 PID，避免 Dispose 后再读 process.Id 抛 InvalidOperationException。
            var processId = process.Id;

            // 注入在独立线程执行；Process.Start 后不能把耗时的 Win32 调用放回 Avalonia 调度线程。
            if (_injection is not null && injectionSettings is { Enabled: true, DllPaths.Count: > 0 })
            {
                GameInjectionResult injection;
                try
                {
                    injection = await Task.Run(
                            () => _injection.Inject(processId, injectionSettings),
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or IOException or Win32Exception or DllNotFoundException)
                {
                    TerminateUntrackedProcess(process);
                    _telemetry?.Log(TelemetryLevel.Error, $"DLL injection for {appCode} failed.", ex);
                    return new GameLaunchResult
                    {
                        Started = false,
                        ProcessId = processId,
                        CommandLine = commandLine.FullCommandLine,
                        Error = Text(TextKeys.Failed),
                    };
                }

                if (!injection.Succeeded || cancellationToken.IsCancellationRequested)
                {
                    TerminateUntrackedProcess(process);
                    if (!injection.Succeeded)
                    {
                        _telemetry?.Log(
                            TelemetryLevel.Error,
                            $"DLL injection for {appCode} failed (index={injection.FailedIndex}, win32={injection.Win32Error}): {injection.Error}");
                        _telemetry?.Event("launcher_game_injection_failed", new Dictionary<string, string>
                        {
                            ["app_code"] = appCode,
                            ["method"] = injectionSettings.Method.ToString(),
                            ["count"] = injectionSettings.DllPaths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["injected"] = injection.InjectedCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["error"] = (injection.Win32Error ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        });
                    }
                    return new GameLaunchResult
                    {
                        Started = false,
                        ProcessId = processId,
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
            // 将临时 Games.exe 宿主所有权移交给 TrackedProcess：游戏退出或启动器退出时再结束它。
            var hostToAttach = parentHost;
            parentHost = null;
            Attach(appCode, process, startedAt, executable, commandLine.FullCommandLine, elevated, hostToAttach);
            PublishRunning();
            _store.ScheduleSave(Snapshot);

            _telemetry?.Event("launcher_game_launch", new Dictionary<string, string>
            {
                ["app_code"] = appCode,
                ["pid"] = processId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["elevated"] = elevated ? "1" : "0",
                ["games_exe"] = useGamesExe ? "1" : "0",
            });

            return new GameLaunchResult
            {
                Started = true,
                ProcessId = processId,
                CommandLine = commandLine.FullCommandLine,
            };
        }
        finally
        {
            // 启动或注入失败尚未移交所有权时，立即终止并清理临时 Games.exe。
            parentHost?.Dispose();
        }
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
        bool elevated,
        IDisposable? parentHost = null)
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
            ParentHost = parentHost,
        };

        if (!_tracked.TryAdd(tracked.ProcessId, tracked))
        {
            tracked.Dispose();
            return;
        }

        if (_disposed)
        {
            if (_tracked.TryRemove(tracked.ProcessId, out _))
                tracked.Dispose();
            return;
        }

        try
        {
            process.Exited += (_, _) => Complete(tracked);
            process.EnableRaisingEvents = true;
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
        lock (_publishLock)
        {
            if (_disposed) return;
            var next = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tracked in _tracked.Values) next.Add(tracked.AppCode);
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
        if (record.ProcessId <= 0 || !Process.TryGetProcessById(record.ProcessId, out var process))
            return null;

        var startedAt = StartTimeOf(process);
        if ((startedAt - record.StartedAt).Duration() > TimeSpan.FromSeconds(2) ||
            record.ExecutablePath is { Length: > 0 } expected &&
            !string.Equals(ProcessImage(process), Normalise(expected), StringComparison.OrdinalIgnoreCase))
        {
            process.Dispose();
            return null;
        }

        return process;
    }

    private static unsafe string? ProcessImage(Process process)
    {
        var handle = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false,
            (uint)process.Id);
        if (handle.IsNull) return null;
        try
        {
            // 先使用 512 字符小栈缓冲覆盖常规路径，仅在超长路径时租借大缓冲，避免每次扫描在栈上分配 64 KiB。
            const int initialPath = 512;
            var stackPath = stackalloc char[initialPath];
            var count = (uint)initialPath;
            if (PInvoke.QueryFullProcessImageName(handle, 0, stackPath, &count))
                return Normalise(new string(stackPath, 0, (int)count));

            if (Marshal.GetLastPInvokeError() != (int)WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER)
                return null;

            const int maxPath = 32_768;
            var rented = ArrayPool<char>.Shared.Rent(maxPath);
            try
            {
                fixed (char* heapPath = rented)
                {
                    count = (uint)rented.Length;
                    return PInvoke.QueryFullProcessImageName(handle, 0, heapPath, &count)
                        ? Normalise(new string(heapPath, 0, (int)count))
                        : null;
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
        finally { PInvoke.CloseHandle(handle); }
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

        internal const string StartupDiskSpace = "game.game_requires_512mb_disk_space_start_do";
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
        public IDisposable? ParentHost { get; init; }

        public bool TryComplete() => Interlocked.Exchange(ref _completed, 1) == 0;

        public void Dispose()
        {
            try { Process.Dispose(); }
            catch (InvalidOperationException) { }
            ParentHost?.Dispose();
        }
    }
}
