using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Games;

namespace HyperLauncher.Services;

public sealed class LauncherShortcutService(IShortcutService shortcuts, IGameRegistry registry)
{
    public Task<bool> CreateAsync(string name, string appCode)
    {
        if (KnownGames.ByAppCode(appCode) is not { } game) return Task.FromResult(false);

        if (WindowsLauncherLinks.ExecutablePath is not { } path) return Task.FromResult(false);

        // 快捷方式只定位游戏页，真正启动时读取当前游戏设置。
        var icon = registry.Find(appCode)?.ExecutablePath;
        return shortcuts.CreateDesktopShortcutAsync(name, path, $"--game={game.ProductName} --reason=4",
            File.Exists(icon) ? icon : null);
    }
}
