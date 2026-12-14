using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Platform.Interop;
using Windows.Win32;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HyperSDK.Platform;

internal enum ShortcutLocationKind
{
    PublicDesktop = 0,
    CommonPrograms = 1,
    Desktop = 2,
    Programs = 3,
    TaskbarPinned = 4,
    TaskbarImplicit = 5,
}

internal readonly record struct ShortcutScanRoot(string Directory, int MaxDepth, ShortcutLocationKind Kind);

public sealed partial class ShortcutService : IShortcutService
{
    private const string LinkExtension = ".lnk";
    private const string UrlExtension = ".url";
    private const string GameArgPrefix = "--game=";
    private const string GooglePlayGamesScheme = "googleplaygames://launch/";

    private readonly ITelemetry? _telemetry;
    private readonly Func<string?> _userDesktopProvider;
    private readonly Func<string?> _commonDesktopProvider;
    private readonly Lock _writeGate = new();

    public ShortcutService(ITelemetry? telemetry = null)
        : this(telemetry, null, null)
    {
    }

    internal ShortcutService(
        ITelemetry? telemetry,
        Func<string?>? userDesktopProvider,
        Func<string?>? commonDesktopProvider = null)
    {
        _telemetry = telemetry;
        _userDesktopProvider = userDesktopProvider ?? (() => UserDesktop);
        _commonDesktopProvider = commonDesktopProvider ?? (() => CommonDesktop);
    }

    public async Task<bool> CreateDesktopShortcutAsync(
        string name,
        string targetPath,
        string? arguments = null,
        string? iconPath = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(targetPath)) return false;

            var desktop = _userDesktopProvider();
            var fileName = SanitiseFileName(name);
            if (desktop is null || fileName.Length == 0) return false;

            var target = Path.GetFullPath(targetPath);
            var workingDirectory = SafeDirectoryName(target);
            var commonDesktop = _commonDesktopProvider();

            var linkPath = await StaComThread.RunAsync(() =>
            {
                lock (_writeGate)
                {
                    var path = FindLinkPath(desktop, commonDesktop, fileName, target, arguments);
                    return WriteAndVerify(path, target, arguments, iconPath, workingDirectory, name) ? path : null;
                }
            }, cancellationToken)
                .ConfigureAwait(false);

            if (linkPath is not null)
            {
                if (string.Equals(desktop, UserDesktop, StringComparison.OrdinalIgnoreCase))
                    NotifyShell(linkPath);
                _telemetry?.Event(TelemetryEvents.AddDesktopShortcutClick, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["result"] = "ok",
                    ["path"] = linkPath,
                });
            }
            else
            {
                _telemetry?.Log(TelemetryLevel.Warning, $"Desktop shortcut '{name}' was not created.");
            }

            return linkPath is not null;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Error, "Desktop shortcut creation failed.", ex);
            return false;
        }
    }

    public Task<ShortcutIconRefreshResult> RefreshOwnedGameShortcutIconsAsync(
        string launcherExecutablePath,
        IReadOnlyDictionary<string, string> iconPathsByAppCode,
        IReadOnlyList<string>? searchDirectories = null,
        CancellationToken cancellationToken = default,
        string? appIconPath = null,
        string? appUserModelId = null)
    {
        IReadOnlyList<ShortcutScanRoot>? roots = null;
        if (searchDirectories is not null)
        {
            var explicitRoots = new List<ShortcutScanRoot>(searchDirectories.Count);
            foreach (var directory in searchDirectories)
            {
                if (!string.IsNullOrWhiteSpace(directory) && TryNormalizePath(directory, out var full))
                    explicitRoots.Add(new ShortcutScanRoot(full, MaxDepth: 0, ShortcutLocationKind.Desktop));
            }
            roots = explicitRoots;
        }

        return RefreshShortcutsInRootsAsync(
            launcherExecutablePath,
            iconPathsByAppCode,
            roots,
            notifyShell: searchDirectories is null,
            appIconPath,
            appUserModelId,
            cancellationToken);
    }

    internal async Task<ShortcutIconRefreshResult> RefreshShortcutsInRootsAsync(
        string launcherExecutablePath,
        IReadOnlyDictionary<string, string> iconPathsByAppCode,
        IReadOnlyList<ShortcutScanRoot>? explicitRoots,
        bool notifyShell,
        string? appIconPath = null,
        string? appUserModelId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(launcherExecutablePath))
            return new ShortcutIconRefreshResult(0, 0, 0);

        var expectedTarget = Path.GetFullPath(launcherExecutablePath);
        var resolvedAppIcon = !string.IsNullOrWhiteSpace(appIconPath) && File.Exists(appIconPath)
            ? Path.GetFullPath(appIconPath)
            : null;
        var normalizedAumid = string.IsNullOrWhiteSpace(appUserModelId) ? null : appUserModelId.Trim();
        var roots = explicitRoots ?? ResolveOfficialScanRoots();
        if (roots.Count == 0)
            return new ShortcutIconRefreshResult(0, 0, 0);

        try
        {
            var (result, updatedIconPaths) = await StaComThread.RunAsync(() =>
            {
                var matched = 0;
                var updated = 0;
                var failed = 0;
                var changedIconPaths = new List<string>();
                var seenLnk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenUrl = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                lock (_writeGate)
                {
                    foreach (var root in roots)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        foreach (var linkPath in EnumerateSafeFiles(root.Directory, LinkExtension, root.MaxDepth, seenLnk, cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (ReadShortcutSnapshot(linkPath) is not { } link) continue;

                            if (!TryNormalizePath(link.Target, out var storedTarget))
                                continue;

                            var isExactLauncher = string.Equals(storedTarget, expectedTarget, StringComparison.OrdinalIgnoreCase);
                            var isTaskbar = root.Kind is ShortcutLocationKind.TaskbarPinned or ShortcutLocationKind.TaskbarImplicit;
                            var isVersionedLauncher = isTaskbar && IsVersionSubdirLauncherExe(storedTarget, expectedTarget);
                            if (!isExactLauncher && !isVersionedLauncher)
                                continue;

                            // 对应 0x14009F060：跳过已绑定其他启动器 AUMID 的快捷方式（skip foreign AUMID）。
                            if (normalizedAumid is not null &&
                                !string.IsNullOrEmpty(link.AppUserModelId) &&
                                !string.Equals(link.AppUserModelId, normalizedAumid, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var hasGame = TryExtractOwnedGameAppCode(link.Arguments, out var appCode);

                            // 对应 0x14009F850 _ExpectIconFor：
                            // 非任务栏且含 --game= 时使用对应游戏图标（缺失时回退 launcherExe）；
                            // 任务栏快捷方式及无 --game= 的启动器自身快捷方式使用应用图标（缺失时回退 launcherExe）。
                            string expectedIcon;
                            if (!isTaskbar && hasGame)
                            {
                                expectedIcon = iconPathsByAppCode.TryGetValue(appCode, out var rawIconPath) &&
                                               !string.IsNullOrWhiteSpace(rawIconPath) &&
                                               File.Exists(rawIconPath)
                                    ? Path.GetFullPath(rawIconPath)
                                    : expectedTarget;
                            }
                            else
                            {
                                expectedIcon = resolvedAppIcon ?? expectedTarget;
                            }

                            matched++;

                            var storedIconNormalized = TryNormalizePath(link.Icon, out var iconNorm) ? iconNorm : link.Icon;
                            var needsIconUpdate =
                                !string.Equals(storedIconNormalized, expectedIcon, StringComparison.OrdinalIgnoreCase) ||
                                link.IconIndex != 0;

                            // 对应 0x1400A2390 / 0x1400A0E90：仅对非桌面、非 ImplicitAppShortcuts 且目标精确匹配当前启动器的 .lnk 补写空 AUMID。
                            var needsAumidBackfill =
                                normalizedAumid is not null &&
                                root.Kind is not (ShortcutLocationKind.Desktop or ShortcutLocationKind.PublicDesktop or ShortcutLocationKind.TaskbarImplicit) &&
                                isExactLauncher &&
                                string.IsNullOrEmpty(link.AppUserModelId);

                            if (!needsIconUpdate && !needsAumidBackfill)
                                continue;

                            if (UpdateShortcutInPlace(
                                linkPath,
                                expectedSnapshot: link,
                                newTarget: null,
                                newWorkingDirectory: null,
                                newIconPath: needsIconUpdate ? expectedIcon : null,
                                newIconIndex: 0,
                                newAppUserModelId: needsAumidBackfill ? normalizedAumid : null))
                            {
                                if (needsIconUpdate)
                                {
                                    updated++;
                                    changedIconPaths.Add(linkPath);
                                }
                            }
                            else if (needsIconUpdate)
                            {
                                failed++;
                            }
                        }

                        // 对应 0x140102200 / 0x1401096A0：同步扫描 .url（Google Play Games [InternetShortcut]）。
                        foreach (var urlPath in EnumerateSafeFiles(root.Directory, UrlExtension, root.MaxDepth, seenUrl, cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var outcome = TryUpdateInternetShortcutIcon(urlPath, iconPathsByAppCode);
                            if (outcome == InternetShortcutUpdateOutcome.NotMatched) continue;
                            matched++;
                            if (outcome == InternetShortcutUpdateOutcome.Updated)
                            {
                                updated++;
                                changedIconPaths.Add(urlPath);
                            }
                            else if (outcome == InternetShortcutUpdateOutcome.Failed)
                            {
                                failed++;
                            }
                        }
                    }
                }

                return (new ShortcutIconRefreshResult(matched, updated, failed), changedIconPaths);
            }, cancellationToken).ConfigureAwait(false);

            if (notifyShell && updatedIconPaths.Count > 0)
                NotifyShellIconUpdates(updatedIconPaths);

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Warning, "Owned shortcut icon refresh failed.", ex);
            return new ShortcutIconRefreshResult(0, 0, 1);
        }
    }

    /// <summary>
    /// 对应官方 CAppTaskAssist::run（0x1401B45B0）-> UpdatePinnedTaskbarShortcut（0x14009DE90）：
    /// 扫描任务栏固定目录，修复指向当前启动器（或旧版本目录 / 相同 AUMID）的快捷方式目标、工作目录、缺失图标与空 AUMID。
    /// </summary>
    public async Task<ShortcutIconRefreshResult> RepairPinnedTaskbarShortcutsAsync(
        string launcherExecutablePath,
        string? appIconPath = null,
        string? appUserModelId = null,
        IReadOnlyList<string>? taskbarDirectories = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(launcherExecutablePath))
            return new ShortcutIconRefreshResult(0, 0, 0);

        var expectedTarget = Path.GetFullPath(launcherExecutablePath);
        var expectedWorkingDir = EnsureTrailingBackslash(SafeDirectoryName(expectedTarget));
        var resolvedAppIcon = !string.IsNullOrWhiteSpace(appIconPath) && File.Exists(appIconPath)
            ? Path.GetFullPath(appIconPath)
            : expectedTarget;
        var normalizedAumid = string.IsNullOrWhiteSpace(appUserModelId) ? null : appUserModelId.Trim();
        var notifyShell = taskbarDirectories is null;

        var dirs = new List<string>();
        if (taskbarDirectories is not null)
        {
            foreach (var d in taskbarDirectories)
            {
                if (!string.IsNullOrWhiteSpace(d) && TryNormalizePath(d, out var full))
                    dirs.Add(full);
            }
        }
        else if (UserPinnedTaskbarDirectory is { } pinned)
        {
            dirs.Add(pinned);
        }

        if (dirs.Count == 0)
            return new ShortcutIconRefreshResult(0, 0, 0);

        try
        {
            var (result, updatedPaths) = await StaComThread.RunAsync(() =>
            {
                var matched = 0;
                var updated = 0;
                var failed = 0;
                var changedPaths = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                lock (_writeGate)
                {
                    foreach (var dir in dirs)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        foreach (var linkPath in EnumerateSafeFiles(dir, LinkExtension, maxDepth: 0, seen, cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (ReadShortcutSnapshot(linkPath) is not { } link) continue;

                            var hasAumidMatch = normalizedAumid is not null &&
                                                !string.IsNullOrEmpty(link.AppUserModelId) &&
                                                string.Equals(link.AppUserModelId, normalizedAumid, StringComparison.OrdinalIgnoreCase);
                            var hasForeignAumid = normalizedAumid is not null &&
                                                  !string.IsNullOrEmpty(link.AppUserModelId) &&
                                                  !hasAumidMatch;
                            if (hasForeignAumid)
                                continue;

                            var hasTarget = TryNormalizePath(link.Target, out var storedTarget);
                            var isTargetMatch = hasTarget &&
                                                (string.Equals(storedTarget, expectedTarget, StringComparison.OrdinalIgnoreCase) ||
                                                 IsVersionSubdirLauncherExe(storedTarget, expectedTarget));

                            if (!hasAumidMatch && !isTargetMatch)
                                continue;

                            matched++;

                            var needsTarget = !hasTarget || !string.Equals(storedTarget, expectedTarget, StringComparison.OrdinalIgnoreCase);
                            var needsWorkingDir = expectedWorkingDir is not null &&
                                                  !string.Equals(EnsureTrailingBackslash(link.WorkingDirectory), expectedWorkingDir, StringComparison.OrdinalIgnoreCase);
                            var needsIcon = !ExpandedIconExists(link.Icon);
                            var needsAumid = normalizedAumid is not null && string.IsNullOrEmpty(link.AppUserModelId);

                            if (!needsTarget && !needsWorkingDir && !needsIcon && !needsAumid)
                                continue;

                            if (UpdateShortcutInPlace(
                                linkPath,
                                expectedSnapshot: link,
                                newTarget: needsTarget ? expectedTarget : null,
                                newWorkingDirectory: needsWorkingDir ? expectedWorkingDir : null,
                                newIconPath: needsIcon ? resolvedAppIcon : null,
                                newIconIndex: 0,
                                newAppUserModelId: needsAumid ? normalizedAumid : null))
                            {
                                updated++;
                                if (needsIcon || needsTarget)
                                    changedPaths.Add(linkPath);
                            }
                            else
                            {
                                failed++;
                            }
                        }
                    }
                }

                return (new ShortcutIconRefreshResult(matched, updated, failed), changedPaths);
            }, cancellationToken).ConfigureAwait(false);

            if (notifyShell && updatedPaths.Count > 0)
                NotifyShellIconUpdates(updatedPaths);

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Warning, "Pinned taskbar shortcut repair failed.", ex);
            return new ShortcutIconRefreshResult(0, 0, 1);
        }
    }

    private static string FindLinkPath(string desktop, string? commonDesktop, string fileName, string target, string? arguments)
    {
        // 同名的官方快捷方式可能来自用户桌面或公共桌面。只更新本启动器创建的入口。
        for (var number = 1; ; number++)
        {
            var name = number == 1 ? fileName + LinkExtension : FormattableString.Invariant($"{fileName} ({number}){LinkExtension}");
            var path = Path.Combine(desktop, name);
            if (Path.Exists(path))
            {
                if (ReadShortcutSnapshot(path) is { } link && LinkMatches(link.Target, link.Arguments, target, arguments))
                    return path;
                continue;
            }

            if (commonDesktop is null || !Path.Exists(Path.Combine(commonDesktop, name))) return path;
        }
    }

    public bool DesktopShortcutExists(string name)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            foreach (var desktop in new[] { _userDesktopProvider(), _commonDesktopProvider() })
            {
                var path = BuildLinkPath(desktop, name);
                if (path is not null && File.Exists(path)) return true;
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static async Task<string?> ResolveDesktopShortcutAsync(string name, CancellationToken cancellationToken = default)
    {
        try
        {
            var linkPath = BuildLinkPath(UserDesktop, name);
            if (linkPath is null || !File.Exists(linkPath))
            {
                linkPath = BuildLinkPath(CommonDesktop, name);
                if (linkPath is null || !File.Exists(linkPath)) return null;
            }

            var path = linkPath;
            return await StaComThread.RunAsync(() => ReadTarget(path), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool DeleteDesktopShortcut(string name)
    {
        try
        {
            var linkPath = BuildLinkPath(UserDesktop, name);
            if (linkPath is null || !File.Exists(linkPath)) return false;

            File.Delete(linkPath);
            NotifyShell(linkPath, deleted: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static Task<bool> SetShortcutAppUserModelIdAsync(
        string linkPath, string? appUserModelId, CancellationToken cancellationToken = default) =>
        StaComThread.RunAsync(() =>
        {
            var hr = ShellLinkNative.TryCreateShellLink(out var instance);
            if (hr < 0 || instance is null) return false;
            try
            {
                var persist = (IPersistFile)instance;
                persist.Load(linkPath, ShellLinkNative.StgmReadWrite);
                var store = (IPropertyStore)instance;
                ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelId, appUserModelId);
                store.Commit();
                persist.Save(linkPath, 1);
                return true;
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException)
            {
                return false;
            }
            finally
            {
                ShellLinkNative.Release(instance);
            }
        }, cancellationToken);

    private static bool WriteAndVerify(
        string linkPath,
        string target,
        string? arguments,
        string? iconPath,
        string? workingDirectory,
        string description)
    {
        if (!Write(linkPath, target, arguments, iconPath, workingDirectory, description)) return false;

        var (icon, index) = SplitIconLocation(iconPath);
        return ReadShortcutSnapshot(linkPath) is { } link && LinkMatches(link.Target, link.Arguments, target, arguments)
            && (icon is null || (string.Equals(link.Icon, icon, StringComparison.OrdinalIgnoreCase) && link.IconIndex == index));
    }

    private static bool LinkMatches(string storedTarget, string storedArguments, string target, string? arguments) =>
        string.Equals(storedTarget, target, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(storedArguments, arguments ?? "", StringComparison.Ordinal);

    private static bool Write(
        string linkPath,
        string target,
        string? arguments,
        string? iconPath,
        string? workingDirectory,
        string description)
    {
        var hr = ShellLinkNative.TryCreateShellLink(out var instance);
        if (hr < 0 || instance is null) return false;

        try
        {
            var link = (IShellLinkW)instance;

            link.SetPath(target);
            if (!string.IsNullOrEmpty(arguments)) link.SetArguments(arguments);
            if (!string.IsNullOrEmpty(workingDirectory)) link.SetWorkingDirectory(workingDirectory);

            var (icon, index) = SplitIconLocation(iconPath);
            if (icon is not null) link.SetIconLocation(icon, index);

            link.SetDescription(Clamp(description, ShellLinkNative.InfoTipSize - 1));
            link.SetShowCmd((int)SHOW_WINDOW_CMD.SW_SHOWNORMAL);

            var persist = (IPersistFile)instance;
            persist.Save(linkPath, 1);
            return true;
        }
        catch (COMException)
        {
            return false;
        }
        catch (InvalidCastException)
        {
            return false;
        }
        finally
        {
            ShellLinkNative.Release(instance);
        }
    }

    /// <summary>
    /// 对应 0x1400A0FC0 / 0x1401092B0：以 STGM_READWRITE 重新打开已有 .lnk，
    /// 写入前复核 Target / Arguments / AUMID 防止 TOCTOU 竞态覆盖外部修改。
    /// </summary>
    private static bool UpdateShortcutInPlace(
        string linkPath,
        ShortcutSnapshot expectedSnapshot,
        string? newTarget,
        string? newWorkingDirectory,
        string? newIconPath,
        int newIconIndex,
        string? newAppUserModelId)
    {
        var hr = ShellLinkNative.TryCreateShellLink(out var instance);
        if (hr < 0 || instance is null) return false;

        try
        {
            var persist = (IPersistFile)instance;
            persist.Load(linkPath, ShellLinkNative.StgmReadWrite);

            var current = ReadLoadedShortcut(instance);
            if (current is null || !MatchesToctouIdentity(current, expectedSnapshot))
                return false;

            var link = (IShellLinkW)instance;
            if (newTarget is not null)
                link.SetPath(newTarget);
            if (newWorkingDirectory is not null)
                link.SetWorkingDirectory(newWorkingDirectory);
            if (newIconPath is not null)
                link.SetIconLocation(newIconPath, newIconIndex);

            if (newAppUserModelId is not null && instance is IPropertyStore store)
            {
                ShellLinkNative.WriteStringProperty(store, ShellLinkNative.PkeyAppUserModelId, newAppUserModelId);
                store.Commit();
            }

            persist.Save(linkPath, 1);
            return true;
        }
        catch (COMException)
        {
            return false;
        }
        catch (InvalidCastException)
        {
            return false;
        }
        finally
        {
            ShellLinkNative.Release(instance);
        }
    }

    private static bool MatchesToctouIdentity(ShortcutSnapshot current, ShortcutSnapshot expected) =>
        string.Equals(current.Target, expected.Target, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(current.Arguments, expected.Arguments, StringComparison.Ordinal) &&
        string.Equals(current.AppUserModelId, expected.AppUserModelId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 对应官方 0x14009D800：按 Windows CommandLineToArgvW 规则切分参数，
    /// 取首个精确匹配前缀 "--game="（区分大小写）的参数值，允许同时存在其他参数。
    /// </summary>
    internal static bool TryExtractOwnedGameAppCode(string? arguments, out string appCode)
    {
        appCode = "";
        if (string.IsNullOrWhiteSpace(arguments)) return false;

        foreach (var token in TokenizeWindowsCommandLine(arguments))
        {
            if (!token.StartsWith(GameArgPrefix, StringComparison.Ordinal))
                continue;

            var value = token[GameArgPrefix.Length..];
            if (value.Length == 0) return false;

            var game = KnownGames.ByIdentifier(value);
            if (game is null) return false;

            appCode = game.AppCode;
            return true;
        }

        return false;
    }

    /// <summary>与 Windows CommandLineToArgvW 规则一致的参数分词器。</summary>
    internal static List<string> TokenizeWindowsCommandLine(string commandLine)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var i = 0;

        while (i < commandLine.Length)
        {
            while (i < commandLine.Length && char.IsWhiteSpace(commandLine[i])) i++;
            if (i >= commandLine.Length) break;

            current.Clear();
            inQuotes = false;

            while (i < commandLine.Length)
            {
                var ch = commandLine[i];
                if (!inQuotes && char.IsWhiteSpace(ch))
                    break;

                if (ch == '\\')
                {
                    var backslashes = 0;
                    while (i < commandLine.Length && commandLine[i] == '\\')
                    {
                        backslashes++;
                        i++;
                    }

                    if (i < commandLine.Length && commandLine[i] == '"')
                    {
                        current.Append('\\', backslashes / 2);
                        if ((backslashes & 1) == 1)
                        {
                            current.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = !inQuotes;
                            i++;
                        }
                    }
                    else
                    {
                        current.Append('\\', backslashes);
                    }

                    continue;
                }

                if (ch == '"')
                {
                    if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                    {
                        current.Append('"');
                        i += 2;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                        i++;
                    }
                    continue;
                }

                current.Append(ch);
                i++;
            }

            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private enum InternetShortcutUpdateOutcome
    {
        NotMatched,
        AlreadyUpToDate,
        Updated,
        Failed,
    }

    /// <summary>对应官方 0x1401096A0..0x140109A10：解析并更新 Google Play Games .url 的 [InternetShortcut] 图标。</summary>
    private static InternetShortcutUpdateOutcome TryUpdateInternetShortcutIcon(
        string urlPath,
        IReadOnlyDictionary<string, string> iconPathsByAppCode)
    {
        if (iconPathsByAppCode.Count == 0) return InternetShortcutUpdateOutcome.NotMatched;

        string[] lines;
        try
        {
            lines = File.ReadAllLines(urlPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return InternetShortcutUpdateOutcome.NotMatched;
        }

        string? url = null;
        string? existingIconFile = null;
        string? existingIconIndex = null;
        var inSection = false;
        var sectionStartLine = -1;
        var sectionEndLine = lines.Length;
        var iconFileLine = -1;
        var iconIndexLine = -1;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (inSection)
                {
                    sectionEndLine = i;
                    break;
                }

                if (trimmed.Equals("[InternetShortcut]", StringComparison.OrdinalIgnoreCase))
                {
                    inSection = true;
                    sectionStartLine = i;
                }
                continue;
            }

            if (!inSection) continue;

            var eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;

            var key = trimmed[..eq].Trim();
            var value = trimmed[(eq + 1)..].Trim();
            if (key.Equals("URL", StringComparison.OrdinalIgnoreCase))
                url = value;
            else if (key.Equals("IconFile", StringComparison.OrdinalIgnoreCase))
            {
                existingIconFile = value;
                iconFileLine = i;
            }
            else if (key.Equals("IconIndex", StringComparison.OrdinalIgnoreCase))
            {
                existingIconIndex = value;
                iconIndexLine = i;
            }
        }

        if (sectionStartLine < 0 || string.IsNullOrWhiteSpace(url) ||
            !url.StartsWith(GooglePlayGamesScheme, StringComparison.OrdinalIgnoreCase))
        {
            return InternetShortcutUpdateOutcome.NotMatched;
        }

        string? matchedAppCode = null;
        foreach (var game in KnownGames.All)
        {
            if (url.Contains(game.ProductName, StringComparison.OrdinalIgnoreCase) ||
                url.Contains(game.AppCode, StringComparison.OrdinalIgnoreCase) ||
                (game.GlobalAppCode is { } globalCode && url.Contains(globalCode, StringComparison.OrdinalIgnoreCase)))
            {
                matchedAppCode = game.AppCode;
                break;
            }
        }

        if (matchedAppCode is null ||
            !iconPathsByAppCode.TryGetValue(matchedAppCode, out var rawIcon) ||
            string.IsNullOrWhiteSpace(rawIcon) ||
            !File.Exists(rawIcon))
        {
            return InternetShortcutUpdateOutcome.NotMatched;
        }

        var expectedIcon = Path.GetFullPath(rawIcon);
        var currentIconNorm = TryNormalizePath(existingIconFile ?? "", out var norm) ? norm : existingIconFile;
        if (string.Equals(currentIconNorm, expectedIcon, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existingIconIndex, "0", StringComparison.Ordinal))
        {
            return InternetShortcutUpdateOutcome.AlreadyUpToDate;
        }

        var updatedLines = new List<string>(lines);
        if (iconFileLine >= 0)
            updatedLines[iconFileLine] = $"IconFile={expectedIcon}";
        else
        {
            updatedLines.Insert(sectionEndLine, $"IconFile={expectedIcon}");
            sectionEndLine++;
        }

        if (iconIndexLine >= 0)
            updatedLines[iconIndexLine] = "IconIndex=0";
        else
            updatedLines.Insert(sectionEndLine, "IconIndex=0");

        try
        {
            File.WriteAllLines(urlPath, updatedLines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return InternetShortcutUpdateOutcome.Updated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return InternetShortcutUpdateOutcome.Failed;
        }
    }

    private List<ShortcutScanRoot> ResolveOfficialScanRoots()
    {
        // 对应官方 CShellShortcutFinder（0x140101160）的 6 个根目录与精确递归深度。
        var roots = new List<ShortcutScanRoot>(6);

        void Add(string? directory, int maxDepth, ShortcutLocationKind kind)
        {
            if (string.IsNullOrWhiteSpace(directory) || !TryNormalizePath(directory, out var full))
                return;
            roots.Add(new ShortcutScanRoot(full, maxDepth, kind));
        }

        Add(UserPinnedTaskbarDirectory, maxDepth: 0, ShortcutLocationKind.TaskbarPinned);
        Add(UserPinnedImplicitShortcutsDirectory, maxDepth: 1, ShortcutLocationKind.TaskbarImplicit);
        Add(_commonDesktopProvider(), maxDepth: 0, ShortcutLocationKind.PublicDesktop);
        Add(CommonPrograms, maxDepth: 1, ShortcutLocationKind.CommonPrograms);
        Add(_userDesktopProvider(), maxDepth: 0, ShortcutLocationKind.Desktop);
        Add(UserPrograms, maxDepth: 2, ShortcutLocationKind.Programs);
        return roots;
    }

    /// <summary>对应 0x140100900：按深度上限扫描目录，跳过任何重解析点（符号链接/联接点），并按小写规范路径去重。</summary>
    private static IEnumerable<string> EnumerateSafeFiles(
        string rootDirectory,
        string extension,
        int maxDepth,
        HashSet<string> seenPaths,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            yield break;

        if (IsReparsePoint(rootDirectory))
            yield break;

        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDirectory, 0));

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (dir, depth) = queue.Dequeue();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*" + extension, SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(file)) continue;
                if (!TryNormalizePath(file, out var full)) continue;
                if (!seenPaths.Add(full)) continue;
                yield return full;
            }

            if (depth >= maxDepth) continue;

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                if (IsReparsePoint(subDir)) continue;
                queue.Enqueue((subDir, depth + 1));
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>对应 0x14009F060：匹配任务栏中 &lt;launcherDir&gt;\&lt;数字版本号&gt;\&lt;exeName&gt; 形式的可执行文件路径。</summary>
    internal static bool IsVersionSubdirLauncherExe(string candidatePath, string expectedLauncherExe)
    {
        var expectedName = Path.GetFileName(expectedLauncherExe);
        var candidateName = Path.GetFileName(candidatePath);
        if (!string.Equals(candidateName, expectedName, StringComparison.OrdinalIgnoreCase))
            return false;

        var expectedDir = SafeDirectoryName(expectedLauncherExe);
        var candidateDir = SafeDirectoryName(candidatePath);
        if (expectedDir is null || candidateDir is null) return false;

        var parentDir = SafeDirectoryName(candidateDir);
        if (parentDir is null || !string.Equals(parentDir, expectedDir, StringComparison.OrdinalIgnoreCase))
            return false;

        var versionFolder = Path.GetFileName(candidateDir);
        return !string.IsNullOrEmpty(versionFolder) && VersionDirectoryRegex().IsMatch(versionFolder);
    }

    private static bool ExpandedIconExists(string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return false;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(iconPath.Trim());
            return expanded.Length > 0 && File.Exists(expanded);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? EnsureTrailingBackslash(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        return directory.EndsWith('\\') ? directory : directory + "\\";
    }

    private static bool TryNormalizePath(string path, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            normalized = Path.GetFullPath(path);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal sealed record ShortcutSnapshot(
        string Target,
        string Arguments,
        string Icon,
        int IconIndex,
        string WorkingDirectory,
        string Description,
        string AppUserModelId = "");

    internal static Task<ShortcutSnapshot?> ReadShortcutAsync(string linkPath, CancellationToken cancellationToken = default) =>
        StaComThread.RunAsync(() => ReadShortcutSnapshot(linkPath), cancellationToken);

    private static ShortcutSnapshot? ReadShortcutSnapshot(string linkPath)
    {
        var hr = ShellLinkNative.TryCreateShellLink(out var instance);
        if (hr < 0 || instance is null) return null;

        try
        {
            ((IPersistFile)instance).Load(linkPath, ShellLinkNative.StgmRead);
            return ReadLoadedShortcut(instance);
        }
        catch (COMException)
        {
            return null;
        }
        catch (InvalidCastException)
        {
            return null;
        }
        finally
        {
            ShellLinkNative.Release(instance);
        }
    }

    private static unsafe ShortcutSnapshot? ReadLoadedShortcut(object instance)
    {
        var link = (IShellLinkW)instance;
        var buffer = stackalloc char[ShellLinkNative.MaxPath];
        var findData = stackalloc byte[ShellLinkNative.Win32FindDataSize];
        buffer[0] = '\0';
        link.GetPath(buffer, ShellLinkNative.MaxPath, findData, ShellLinkNative.SlgpRawPath);
        var target = new string(buffer);
        if (target.Length == 0) return null;

        const int maxArguments = 4096;
        var arguments = stackalloc char[maxArguments];
        arguments[0] = '\0';
        link.GetArguments(arguments, maxArguments);

        buffer[0] = '\0';
        var iconIndex = 0;
        link.GetIconLocation(buffer, ShellLinkNative.MaxPath, &iconIndex);
        var icon = new string(buffer);

        buffer[0] = '\0';
        link.GetWorkingDirectory(buffer, ShellLinkNative.MaxPath);
        var workingDir = new string(buffer);

        var descBuffer = stackalloc char[ShellLinkNative.InfoTipSize];
        descBuffer[0] = '\0';
        link.GetDescription(descBuffer, ShellLinkNative.InfoTipSize);

        var aumid = instance is IPropertyStore store
            ? ShellLinkNative.ReadStringProperty(store, ShellLinkNative.PkeyAppUserModelId)
            : "";

        return new ShortcutSnapshot(target, new string(arguments), icon, iconIndex, workingDir, new string(descBuffer), aumid);
    }

    private static string? ReadTarget(string linkPath) => ReadShortcutSnapshot(linkPath)?.Target;

    private static unsafe void NotifyShell(string linkPath, bool deleted = false)
    {
        fixed (char* p = linkPath)
        {
            PInvoke.SHChangeNotify(
                deleted ? SHCNE_ID.SHCNE_DELETE : SHCNE_ID.SHCNE_CREATE,
                SHCNF_FLAGS.SHCNF_PATHW | SHCNF_FLAGS.SHCNF_FLUSH,
                p,
                null);
        }
    }

    /// <summary>
    /// 对应 CShellIconUpdater::_NotifyUpdatedItems（0x1400A1D90）+ RefreshSystemIcons（0x1400A2270）：
    /// 先逐项通知去重后的 SHCNE_UPDATEITEM，再触发一次 SHCNE_ASSOCCHANGED 刷新 Explorer 图标缓存。
    /// </summary>
    private static unsafe void NotifyShellIconUpdates(IReadOnlyList<string> updatedPaths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in updatedPaths)
        {
            if (!seen.Add(path)) continue;
            fixed (char* p = path)
            {
                PInvoke.SHChangeNotify(
                    SHCNE_ID.SHCNE_UPDATEITEM,
                    SHCNF_FLAGS.SHCNF_PATHW | SHCNF_FLAGS.SHCNF_FLUSH,
                    p,
                    null);
            }
        }

        PInvoke.SHChangeNotify(
            SHCNE_ID.SHCNE_ASSOCCHANGED,
            SHCNF_FLAGS.SHCNF_IDLIST | SHCNF_FLAGS.SHCNF_FLUSH,
            null,
            null);
    }

    private static string? UserDesktop =>
        GetKnownFolder(PInvoke.FOLDERID_Desktop)
        ?? NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));

    private static string? CommonDesktop =>
        GetKnownFolder(PInvoke.FOLDERID_PublicDesktop)
        ?? NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));

    private static string? UserPrograms =>
        GetKnownFolder(PInvoke.FOLDERID_Programs)
        ?? NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.Programs));

    private static string? CommonPrograms =>
        GetKnownFolder(PInvoke.FOLDERID_CommonPrograms)
        ?? NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));

    private static string? UserPinnedRoot
    {
        get
        {
            var appData = NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            return appData is null
                ? null
                : Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned");
        }
    }

    private static string? UserPinnedTaskbarDirectory =>
        UserPinnedRoot is { } root ? Path.Combine(root, "TaskBar") : null;

    private static string? UserPinnedImplicitShortcutsDirectory =>
        UserPinnedRoot is { } root ? Path.Combine(root, "ImplicitAppShortcuts") : null;

    private static unsafe string? GetKnownFolder(in Guid folderId)
    {
        var result = PInvoke.SHGetKnownFolderPath(in folderId, 0, default, out var path);
        try
        {
            return result.Value >= 0 && path.Value is not null ? path.ToString() : null;
        }
        finally
        {
            PInvoke.CoTaskMemFree(path.Value);
        }
    }

    private static string? BuildLinkPath(string? desktop, string name)
    {
        if (string.IsNullOrEmpty(desktop)) return null;

        var fileName = SanitiseFileName(name);
        return fileName.Length == 0 ? null : Path.Combine(desktop, fileName + LinkExtension);
    }

    private static string SanitiseFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        Span<char> buffer = stackalloc char[Math.Min(name.Length, 120)];
        var written = 0;

        foreach (var c in name)
        {
            if (written == buffer.Length) break;
            if (char.IsControl(c) || invalid.Contains(c)) continue;
            buffer[written++] = c;
        }

        return new string(buffer[..written]).Trim().TrimEnd('.');
    }

    private static (string? Path, int Index) SplitIconLocation(string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return (null, 0);

        var comma = iconPath.LastIndexOf(',');
        if (comma > 0 && int.TryParse(iconPath.AsSpan(comma + 1), out var index))
        {
            return (iconPath[..comma], index);
        }

        return (iconPath, 0);
    }

    private static string? SafeDirectoryName(string path)
    {
        try
        {
            return NullIfEmpty(Path.GetDirectoryName(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Clamp(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionDirectoryRegex();
}
