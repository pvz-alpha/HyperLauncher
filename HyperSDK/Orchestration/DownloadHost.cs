using HyperSDK.Abstractions;
using HyperSDK.Download;
using HyperSDK.Install;
using HyperSDK.Models;

using ManifestPaths = HyperSDK.Install.PathSafety;

namespace HyperSDK.Orchestration;

public sealed record OrchestrationOptions
{

    public DownloadEngineOptions Download { get; init; } = new();

    public InstallerOptions Installer { get; init; } = new();

    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    public TimeSpan ClickDebounce { get; init; } = TimeSpan.FromMilliseconds(400);

    public HttpClient? HttpClient { get; init; }
}

public sealed class DownloadHost : IDisposable
{
    private readonly bool _ownsHttp;
    private long _speedLimit;
    private bool _disposed;

    public DownloadHost(OrchestrationOptions? options = null)
    {
        Options = options ?? new OrchestrationOptions();
        Options.Download.Validate();

        _ownsHttp = Options.HttpClient is null;
        Http = Options.HttpClient ?? DownloadEngine.CreateHttpClient(Options.Download);
        _speedLimit = Options.Download.SpeedLimitBytesPerSecond;
    }

    public OrchestrationOptions Options { get; }

    public HttpClient Http { get; }

    public long SpeedLimitBytesPerSecond
    {
        get => Interlocked.Read(ref _speedLimit);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Interlocked.Exchange(ref _speedLimit, value);
        }
    }

    public DownloadEngine CreateEngine(Action<string>? log = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var options = Options.Download.Clone();
        options.SpeedLimitBytesPerSecond = SpeedLimitBytesPerSecond;
        if (log is not null) options.Log = log;

        return new DownloadEngine(Http, options);
    }

    public EngineFileDownloader CreateFileDownloader(string sessionDirectory)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var options = Options.Download.Clone();
        options.SpeedLimitBytesPerSecond = SpeedLimitBytesPerSecond;

        return new EngineFileDownloader(
            Http, sessionDirectory, options, Math.Max(1, Options.Installer.DownloadConcurrency));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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

    public static string SessionIdFor(string uuid, GameVersionInfo version)
    {
        var raw = $"{uuid}-{version.Version}{(version.IsPreDownload ? "-pre" : "")}";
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

public static class InstallLocations
{

    public const string OfficialLauncherDirectoryName = "Hypergryph Launcher";

    public const string PreDownloadDirectoryName = "predownload";

    public const string TransfersDirectoryName = "transfers";

    public static string PreDownloadStagingRoot(string installRoot) =>
        Path.Combine(InstallPaths.StateDirectory(installRoot), PreDownloadDirectoryName);

    public static string TransfersDirectory(string installRoot) =>
        Path.Combine(InstallPaths.StateDirectory(installRoot), TransfersDirectoryName);

    public static IReadOnlyList<string> StagedDirectories(string installRoot) =>
    [
        InstallPaths.DefaultStagingRoot(installRoot),
        PreDownloadStagingRoot(installRoot),
        TransfersDirectory(installRoot),
    ];

    public static string? Resolve(
        Game game,
        IGameRegistry? registry = null,
        ISettingsService? settings = null,
        BootstrapContext? bootstrap = null)
    {
        ArgumentNullException.ThrowIfNull(game);

        if (registry?.Find(game.Uuid)?.InstallPath is { Length: > 0 } recorded)
            return Path.GetFullPath(recorded);

        if (settings?.GetGame(game.Uuid).InstallPath is { Length: > 0 } configured)
            return Path.GetFullPath(configured);

        var root = ParentRoot(settings, bootstrap);
        return root is null ? null : Path.GetFullPath(Path.Combine(root, FolderNameFor(game)));
    }

    public static string? ParentRoot(ISettingsService? settings = null, BootstrapContext? bootstrap = null)
    {
        if (settings?.Launcher.InstallRoot is { Length: > 0 } configured) return Path.GetFullPath(configured);

        return bootstrap?.DataDirectory is { Length: > 0 } dir
            ? Path.Combine(Path.GetFullPath(dir), "Games")
            : null;
    }

    public static IReadOnlyList<string> DiscoverRoots(
        ISettingsService? settings = null, BootstrapContext? bootstrap = null)
    {
        var parent = ParentRoot(settings, bootstrap);
        if (parent is null || !Directory.Exists(LongPath.Io(parent))) return [];

        try
        {
            return
            [
                .. Directory
                    .EnumerateDirectories(LongPath.Io(parent))
                    .Where(d => Directory.Exists(Path.Combine(d, InstallPaths.StateDirectoryName)))
                    .Select(LongPath.Strip),
            ];
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    public static string FolderNameFor(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);

        var candidate = game.GameName ?? game.AppCode ?? game.Uuid;
        Span<char> buffer = stackalloc char[candidate.Length];
        var invalid = Path.GetInvalidFileNameChars();

        for (var i = 0; i < candidate.Length; i++)
        {
            var c = candidate[i];
            buffer[i] = Array.IndexOf(invalid, c) >= 0 ? '_' : c;
        }

        var name = new string(buffer).Trim(' ', '.');
        return name.Length == 0 ? game.Uuid : name;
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

    public static bool HasStagedWork(string? installRoot) =>
        installRoot is { Length: > 0 } &&
        HasAnyFile(InstallPaths.PayloadDirectory(InstallPaths.DefaultStagingRoot(installRoot)));

    public static bool HasStagedPreDownload(string? installRoot) =>
        installRoot is { Length: > 0 } &&
        HasAnyFile(InstallPaths.PayloadDirectory(PreDownloadStagingRoot(installRoot)));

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
