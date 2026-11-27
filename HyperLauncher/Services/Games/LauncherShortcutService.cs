using Avalonia.Platform;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;

namespace HyperLauncher.Services.Games;

public sealed class LauncherShortcutService(
    IShortcutService shortcuts, IGameCatalogService catalogue, BootstrapContext bootstrap)
{
    public async Task<bool> CreateAsync(string appCode)
    {
        if (KnownGames.ByAppCode(appCode) is not { LegacyId: { } assetId } game ||
            WindowsLauncherLinks.ExecutablePath is not { } launcher) return false;

        var icon = Path.Combine(bootstrap.DataDirectory, "Icons", $"{assetId}.ico");
        try
        {
            // Shell 需要可长期读取的 ICO 文件，首次下载时游戏可执行文件还不存在。
            if (!File.Exists(icon))
            {
                using var source = AssetLoader.Open(new Uri($"avares://HyperLauncher/Assets/Games/{assetId}/shortcut.ico"));
                Directory.CreateDirectory(Path.GetDirectoryName(icon)!);
                var temporary = $"{icon}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, useAsync: true))
                        await source.CopyToAsync(output);
                    File.Move(temporary, icon, overwrite: true);
                }
                finally
                {
                    _ = DurableFile.TryDelete(temporary);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var name = catalogue.Find(appCode)?.DisplayName;
        return await shortcuts.CreateDesktopShortcutAsync(
            string.IsNullOrWhiteSpace(name) ? game.DefaultInstallFolderName : name,
            launcher, $"--game={game.ProductName} --reason=4", icon);
    }
}
