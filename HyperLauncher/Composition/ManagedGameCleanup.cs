using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Orchestration;
using HyperSDK.Storage;

namespace HyperLauncher.Composition;

internal static class ManagedGameCleanup
{
    public static async Task<bool> RemoveAsync(BootstrapContext bootstrap)
    {
        using var settings = new SettingsService(bootstrap);
        await settings.LoadAsync().ConfigureAwait(false);
        using var processes = new GameProcessLauncher(bootstrap, settings);
        var installer = new GameInstaller(new LocalFileDownloader(), null);
        var success = true;

        foreach (var known in KnownGames.All)
        {
            var root = Path.Combine(InstallLocations.DefaultParentRoot, known.DefaultInstallFolderName);
            var games = settings.GetGame(known.AppCode);
            if (games.InstallPath is null || games.InstalledVersion is null ||
                !string.Equals(Path.GetFullPath(games.InstallPath), root, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(root) || InstallLocations.IsOfficialLauncherPath(root)) continue;

            try
            {
                var isPlainPath = true;
                for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
                {
                    if ((directory.Attributes & FileAttributes.ReparsePoint) == 0) continue;
                    isPlainPath = false;
                    break;
                }
                if (!isPlainPath || !PathSafety.TryResolve(root, GameConfigReader.FileName, out _, out _, out _) ||
                    !PathSafety.TryResolve(root, InstallPaths.InstalledManifestFileName, out _, out _, out _))
                {
                    success = false;
                    continue;
                }

                var config = await GameConfigReader.TryReadAsync(root).ConfigureAwait(false);
                if (config?.Version != games.InstalledVersion || KnownGames.ByAppCode(config.AppCode)?.AppCode != known.AppCode)
                {
                    success = false;
                    continue;
                }
                await processes.ScanInstalledProcessesAsync([new InstalledGame
                {
                    AppCode = known.AppCode, InstallPath = root, Version = config.Version,
                    ExecutablePath = PathSafety.TryResolve(root, config.Entry, out var entry, out _, out _) ? entry : null,
                }]).ConfigureAwait(false);
                if (processes.IsRunning(known.AppCode))
                {
                    success = false;
                    continue;
                }

                await installer.UninstallAsync(new UninstallRequest
                    { InstallRoot = root, RequireInstalledManifest = true, RunGameUninstallComponent = true })
                    .ConfigureAwait(false);
                if (File.Exists(Path.Combine(root, GameConfigReader.FileName)))
                {
                    success = false;
                    continue;
                }
                await settings.UpdateGameAsync(known.AppCode, value => value with { InstallPath = null, InstalledVersion = null })
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InstallException or IOException or UnauthorizedAccessException)
            {
                success = false;
            }
        }
        await settings.FlushAsync().ConfigureAwait(false);
        return success;
    }
}
