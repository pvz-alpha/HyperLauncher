using Avalonia.Platform;
using HyperLauncher.Composition;
using HyperLauncher.Services.Notifications;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Platform;

namespace HyperLauncher.Services.Games;

public sealed class LauncherShortcutService(
    IShortcutService shortcuts, IGameCatalogService catalogue, BootstrapContext bootstrap,
    ILocalizationService localization, IToastService toasts, INativeGameIconService nativeIcons)
{
    private string AppUserModelId => ShellWindowIdentity.BuildAppUserModelId(bootstrap);

    internal async Task<bool> CreateWithFeedbackAsync(string appCode, CancellationToken cancellationToken = default)
    {
        var created = await CreateAsync(appCode, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // 对齐官方 0x1401DFD20：仅创建快捷方式成功时提示，失败不弹 Toast。
        if (created)
            toasts.Show(localization["webdata.create_game_shortcut_successful"], ToastKind.Success);
        return created;
    }

    public async Task<bool> CreateAsync(string appCode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (KnownGames.ByAppCode(appCode) is not { LegacyId: { } assetId } game ||
            WindowsLauncherLinks.ExecutablePath is not { } launcher) return false;

        var fallbackIcon = await EnsureFallbackIconAsync(assetId, cancellationToken);
        if (fallbackIcon is null) return false;

        var name = catalogue.Find(appCode)?.DisplayName;
        var effectiveIcon = nativeIcons.GetEffectiveGameIconPath(game.AppCode, fallbackIcon) ?? fallbackIcon;

        return await shortcuts.CreateDesktopShortcutAsync(
            string.IsNullOrWhiteSpace(name) ? game.DefaultInstallFolderName : name,
            launcher, $"--game={game.ProductName} --reason=4", effectiveIcon, cancellationToken);
    }

    internal async Task<IReadOnlyDictionary<string, string>> GetFallbackIconPathsAsync(
        CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in KnownGames.All)
        {
            if (game.LegacyId is not { } assetId) continue;
            var path = Path.Combine(bootstrap.DataDirectory, "Icons", $"{assetId}.ico");
            if (File.Exists(path))
            {
                map[game.AppCode] = path;
                continue;
            }

            if (await EnsureFallbackIconAsync(assetId, cancellationToken) is { } extracted)
                map[game.AppCode] = extracted;
        }

        return map;
    }

    internal async Task<ShortcutIconRefreshResult> ReconcileOwnedShortcutsAsync(
        CancellationToken cancellationToken = default)
    {
        if (WindowsLauncherLinks.ExecutablePath is not { } launcher)
            return new ShortcutIconRefreshResult(0, 0, 0);

        var fallbacks = await GetFallbackIconPathsAsync(cancellationToken);
        var effectiveIcons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in KnownGames.All)
        {
            fallbacks.TryGetValue(game.AppCode, out var fallback);
            var icon = nativeIcons.GetEffectiveGameIconPath(game.AppCode, fallback);
            if (!string.IsNullOrWhiteSpace(icon) && File.Exists(icon))
                effectiveIcons[game.AppCode] = icon;
        }

        string? primaryFallback = null;
        if (KnownGames.All.Count > 0)
            fallbacks.TryGetValue(KnownGames.All[0].AppCode, out primaryFallback);
        var appIconPath = nativeIcons.GetEffectiveAppIconPath(primaryFallback);

        return await shortcuts.RefreshOwnedGameShortcutIconsAsync(
            launcher,
            effectiveIcons,
            searchDirectories: null,
            cancellationToken: cancellationToken,
            appIconPath: appIconPath,
            appUserModelId: AppUserModelId);
    }

    internal async Task<ShortcutIconRefreshResult> RepairPinnedTaskbarShortcutsAsync(
        CancellationToken cancellationToken = default)
    {
        if (WindowsLauncherLinks.ExecutablePath is not { } launcher)
            return new ShortcutIconRefreshResult(0, 0, 0);

        var fallbacks = await GetFallbackIconPathsAsync(cancellationToken);
        string? primaryFallback = null;
        if (KnownGames.All.Count > 0)
            fallbacks.TryGetValue(KnownGames.All[0].AppCode, out primaryFallback);
        var appIconPath = nativeIcons.GetEffectiveAppIconPath(primaryFallback);

        return await shortcuts.RepairPinnedTaskbarShortcutsAsync(
            launcher,
            appIconPath: appIconPath,
            appUserModelId: AppUserModelId,
            taskbarDirectories: null,
            cancellationToken: cancellationToken);
    }

    private async Task<string?> EnsureFallbackIconAsync(string assetId, CancellationToken cancellationToken)
    {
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
                        await source.CopyToAsync(output, cancellationToken);
                    File.Move(temporary, icon, overwrite: true);
                }
                finally
                {
                    _ = DurableFile.TryDelete(temporary);
                }
            }

            return icon;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
