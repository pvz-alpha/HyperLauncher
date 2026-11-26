using System.Text;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Disposables;
using HyperSDK.Abstractions;
using HyperSDK.Download;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Platform;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

using ManifestPaths = HyperSDK.Install.PathSafety;

namespace HyperSDK.Orchestration;

public sealed record OrchestrationOptions
{

    public DownloadEngineOptions Download { get; init; } = new();

    public InstallerOptions Installer { get; init; } = new();

    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    public TimeSpan ClickDebounce { get; init; } = TimeSpan.FromMilliseconds(400);

    public HttpClient? HttpClient { get; init; }

    public bool ScheduleGameDownloads { get; init; }

    public bool KeepSystemAwakeDuringGameTasks { get; init; }
}

/// <summary>
/// 所有真实传输共享的 HTTP、并发和限速宿主；设置变化会实时调整同一总预算而不是仅影响后续任务。
/// </summary>
public sealed class DownloadHost : IDisposable
{
    private readonly bool _ownsHttp;
    private readonly Lock _liveGate = new();
    private readonly DownloadTransferBudget _transferBudget;
    private readonly SingleReplaceableDisposable _settingsSubscription = new();
    private bool _disposed;

    public DownloadHost(OrchestrationOptions? options = null)
    {
        Options = options ?? new OrchestrationOptions();
        Options.Download.Validate();
        GameQueue = Options.ScheduleGameDownloads ? new BackgroundDownloadQueue() : null;

        _ownsHttp = Options.HttpClient is null;
        Http = Options.HttpClient ?? DownloadEngine.CreateHttpClient(Options.Download);
        _transferBudget = new DownloadTransferBudget(
            Options.Download.MaxConcurrentFiles,
            Options.Download.SpeedLimitBytesPerSecond);
    }

    public OrchestrationOptions Options { get; }

    public HttpClient Http { get; }

    public long SpeedLimitBytesPerSecond
    {
        get
        {
            lock (_liveGate) return _transferBudget.SpeedLimitBytesPerSecond;
        }
        set
        {
            lock (_liveGate) _transferBudget.SpeedLimitBytesPerSecond = value;
        }
    }

    public int MaxParallelDownloads
    {
        get
        {
            lock (_liveGate) return _transferBudget.MaxParallelDownloads;
        }
        set
        {
            lock (_liveGate) _transferBudget.MaxParallelDownloads = value;
        }
    }

    internal DownloadTransferBudget TransferBudget => _transferBudget;

    internal BackgroundDownloadQueue? GameQueue { get; }

    internal IDisposable? AcquireGameTaskPowerRequest() =>
        Options.KeepSystemAwakeDuringGameTasks ? SystemSleepRequest.TryCreate() : null;

    public void BindSettings(ISettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_liveGate) ObjectDisposedException.ThrowIf(_disposed, this);

        var initialGate = new Lock();
        var observed = false;
        var subscription = settings.LauncherChanged.Subscribe(value =>
        {
            lock (initialGate)
            {
                observed = true;
                ApplySettings(value);
            }
        });

        var snapshot = settings.Launcher;
        lock (initialGate)
        {
            if (!observed) ApplySettings(snapshot);
        }

        _settingsSubscription.Create(subscription);
    }

    public void ApplySettings(LauncherSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_liveGate)
        {
            if (_disposed) return;

            var maxParallelDownloads = Math.Clamp(settings.MaxParallelDownloads, 1, 16);
            var speedLimit = Math.Max(0, settings.DownloadSpeedLimit);

            if (_transferBudget.MaxParallelDownloads != maxParallelDownloads)
                _transferBudget.MaxParallelDownloads = maxParallelDownloads;

            if (_transferBudget.SpeedLimitBytesPerSecond != speedLimit)
                _transferBudget.SpeedLimitBytesPerSecond = speedLimit;
        }
    }

    public DownloadEngine CreateEngine(Action<string>? log = null) => CreateEngine(log, verifyFiles: false);

    internal DownloadEngine CreateEngine(Action<string>? log, bool verifyFiles)
    {
        lock (_liveGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var options = Options.Download.Clone();
            options.MaxConcurrentFiles = _transferBudget.MaxParallelDownloads;
            options.SpeedLimitBytesPerSecond = _transferBudget.SpeedLimitBytesPerSecond;
            if (verifyFiles)
            {
                options.ExistingFilePolicy = ExistingFilePolicy.SizeAndHash;
                options.VerifyAfterDownload = true;
            }
            if (log is not null) options.Log = log;

            return new DownloadEngine(Http, options, _transferBudget);
        }
    }

    public EngineFileDownloader CreateFileDownloader()
    {
        lock (_liveGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var options = Options.Download.Clone();
            options.SpeedLimitBytesPerSecond = _transferBudget.SpeedLimitBytesPerSecond;

            return new EngineFileDownloader(
                Http,
                options,
                _transferBudget.MaxParallelDownloads,
                _transferBudget);
        }
    }

    public InstallerOptions CreateInstallerOptions()
    {
        lock (_liveGate)
        {
            return Options.Installer with { DownloadConcurrency = _transferBudget.MaxParallelDownloads };
        }
    }

    public void Dispose()
    {
        lock (_liveGate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _settingsSubscription.Dispose();
        if (_ownsHttp) Http.Dispose();
    }

}

internal static class TransferPlan
{
    public static IReadOnlyList<DownloadItem> Build(
        GameManifest manifest, Uri fileUrlPrefix, string installRoot, string payloadDirectory)
    {
        var items = new List<DownloadItem>(manifest.Count);

        foreach (var file in manifest.Files)
        {

            if (!ManifestPaths.TryResolve(installRoot, file.Path, out var installed, out _, out _)) continue;
            if (DurableFile.LengthOf(installed) == file.Size) continue;

            var staged = Path.Combine(payloadDirectory, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (DurableFile.LengthOf(staged) == file.Size) continue;

            items.Add(new DownloadItem
            {
                RelativePath = file.Path,
                Url = CdnUrlBuilder.Combine(fileUrlPrefix, file.Path),
                Size = file.Size,
                Md5 = file.Md5,
            });
        }

        return items;
    }

    public static string SessionIdFor(string appCode, GameVersionInfo version)
    {
        var raw = $"{appCode}-{version.Version}{(version.IsPreDownload ? "-pre" : "")}";
        Span<char> buffer = stackalloc char[raw.Length];
        var invalid = Path.GetInvalidFileNameChars();

        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            buffer[i] = Array.IndexOf(invalid, c) >= 0 ? '_' : c;
        }

        return new string(buffer);
    }
}

public enum InstallPathIssue
{
    None,
    LauncherDirectory,
    TooLong,
    ContainsOtherFiles,
    NotWritable,
}

public static class InstallLocations
{

    public const string OfficialLauncherDirectoryName = "Hypergryph Launcher";

    public static string DefaultParentRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "games"));

    public static IReadOnlyList<string> StagedDirectories(string installRoot) =>
        [InstallPaths.DefaultStagingRoot(installRoot), .. OfficialStaging.Workspaces(installRoot)];

    public static string? Resolve(
        Game game,
        IGameRegistry? registry = null,
        ISettingsService? settings = null)
    {
        ArgumentNullException.ThrowIfNull(game);

        if (registry?.Find(game.AppCode)?.InstallPath is { Length: > 0 } recorded)
            return Path.GetFullPath(recorded);

        if (settings?.GetGame(game.AppCode).InstallPath is { Length: > 0 } configured)
            return Path.GetFullPath(configured);

        return Path.GetFullPath(Path.Combine(ParentRoot(settings), FolderNameFor(game)));
    }

    public static string ParentRoot(ISettingsService? settings = null)
    {
        if (settings?.Launcher.InstallRoot is { Length: > 0 } configured) return Path.GetFullPath(configured);

        return DefaultParentRoot;
    }

    public static IReadOnlyList<string> DiscoverRoots(ISettingsService? settings = null)
    {
        var parent = ParentRoot(settings);
        if (!Directory.Exists(LongPath.Io(parent))) return [];

        try
        {
            return
            [
                .. Directory
                    .EnumerateDirectories(LongPath.Io(parent))
                    .Where(d => DurableFile.DirectoryExists(InstallPaths.TemporaryDirectory(d)))
                    .Select(LongPath.Strip),
            ];
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    public static string FolderNameFor(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);

        if (KnownGames.ByIdentifier(game.AppCode) is { } known) return known.DefaultInstallFolderName;

        var candidate = game.GameName ?? game.AppCode ?? string.Empty;
        Span<char> buffer = stackalloc char[candidate.Length];
        var invalid = Path.GetInvalidFileNameChars();

        for (var i = 0; i < candidate.Length; i++)
        {
            var c = candidate[i];
            buffer[i] = Array.IndexOf(invalid, c) >= 0 ? '_' : c;
        }

        var name = new string(buffer).Trim(' ', '.');
        return name.Length == 0 ? game.AppCode ?? string.Empty : name;
    }

    public static bool IsOfficialLauncherPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        var full = Path.GetFullPath(path);
        foreach (var segment in full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Equals(OfficialLauncherDirectoryName, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    public static InstallPathIssue CheckNewInstallPath(string root, string appCode)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var issue = CheckInstallLocation(path, appCode);
        if (issue != InstallPathIssue.None) return issue;
        if (!IsEmptyOrStagedInstall(path)) return InstallPathIssue.ContainsOtherFiles;
        return CanCreateEntries(path) ? InstallPathIssue.None : InstallPathIssue.NotWritable;
    }

    public static InstallPathIssue CheckInstallLocation(string root, string appCode)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (string.Equals(path, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase) ||
            Path.GetPathRoot(path) == path ||
            IsOfficialLauncherPath(path) && !IsOfficialGameSubdirectory(path, appCode))
            return InstallPathIssue.LauncherDirectory;

        // 官方的路径上限按标准化路径的 UTF-8 字节数计算。
        return Encoding.UTF8.GetByteCount(path) > 160 ? InstallPathIssue.TooLong : InstallPathIssue.None;
    }

    private static unsafe bool CanCreateEntries(string path)
    {
        var parent = DiskSpace.NearestExistingDirectory(path);
        if (parent is null) return false;

        // 请求目录写入权限即可检查当前用户的访问权，无需创建试探文件。
        var handle = PInvoke.CreateFile(LongPath.Io(parent),
            (uint)(FILE_ACCESS_RIGHTS.FILE_ADD_FILE | FILE_ACCESS_RIGHTS.FILE_ADD_SUBDIRECTORY),
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS, default);
        if (handle == HANDLE.INVALID_HANDLE_VALUE) return false;
        _ = PInvoke.CloseHandle(handle);
        return true;
    }

    internal static bool IsOfficialGameSubdirectory(string root, string appCode) =>
        KnownGames.ByIdentifier(appCode) is { } game &&
        Path.GetFileName(Path.TrimEndingDirectorySeparator(root)) is { } name &&
        (name.Equals(game.OfficialFolderName, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(game.DefaultInstallFolderName, StringComparison.OrdinalIgnoreCase)) &&
        string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root))), "games",
            StringComparison.OrdinalIgnoreCase);

    public static bool HasStagedWork(string? installRoot) =>
        installRoot is { Length: > 0 } && HasAnyFile(InstallPaths.DefaultStagingRoot(installRoot));

    public static bool IsEmptyOrStagedInstall(string root)
    {
        if (DurableFile.Exists(root)) return false;
        if (!DurableFile.DirectoryExists(root)) return true;
        if (!OfficialStaging.IsPlain(root, FileAttributes.Directory)) return false;
        try
        {
            return Directory.EnumerateFileSystemEntries(LongPath.Io(root)).All(static item =>
                string.Equals(Path.GetFileName(item), InstallPaths.LauncherTemporaryDirectoryName,
                    StringComparison.OrdinalIgnoreCase) && OfficialStaging.IsPlain(item, FileAttributes.Directory));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool HasAnyFile(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;

        var io = LongPath.Io(directory);
        if (!Directory.Exists(io)) return false;

        try
        {
            return Directory.EnumerateFiles(io, "*", SearchOption.AllDirectories).Any();
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static string? FindExecutable(string installRoot, Game? game = null)
    {
        var io = LongPath.Io(installRoot);
        if (!Directory.Exists(io)) return null;

        string[] candidates;
        try
        {
            candidates = Directory.GetFiles(io, "*.exe", SearchOption.TopDirectoryOnly);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        if (candidates.Length == 0) return null;

        var preferred = game?.GameName ?? game?.AppCode;
        if (preferred is { Length: > 0 })
        {
            foreach (var path in candidates)
            {
                if (Path.GetFileNameWithoutExtension(path).Equals(preferred, StringComparison.OrdinalIgnoreCase))
                    return LongPath.Strip(path);
            }
        }

        return LongPath.Strip(candidates[0]);
    }
}
