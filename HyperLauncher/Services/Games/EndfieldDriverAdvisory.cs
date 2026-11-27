using System.Globalization;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Platform;

namespace HyperLauncher.Services.Games;

public sealed class EndfieldDriverAdvisory(
    ISettingsService settings, ILocalizationService localization, IDialogService dialogs, LauncherHardwareRulesClient client)
{
    private DateTimeOffset _refreshAfter;
    private NvidiaDriverWarningRules? _nvidia;
    private LauncherGpuRules? _gpu;

    public async Task<bool> CanLaunchAsync(string appCode)
    {
        if (!KnownGames.SupportsRenderMode(appCode)) return true;
        var drivers = HardwareInfo.GetGraphicsDrivers();
        if (drivers.Count == 0) return true;

        var now = DateTimeOffset.UtcNow;
        if (now >= _refreshAfter)
        {
            var nvidia = client.GetNvidiaWarningsAsync();
            var gpu = client.GetGpuRulesAsync();
            await Task.WhenAll(nvidia, gpu);
            _nvidia = await nvidia ?? _nvidia;
            _gpu = await gpu ?? _gpu;
            _refreshAfter = now.AddMinutes(5);
        }

        var preferences = settings.GetGame(appCode);
        if (_gpu is { } gpuRules)
        {
            foreach (var driver in drivers)
            {
                var rule = driver.Vendor switch
                {
                    GraphicsVendor.Nvidia => gpuRules.Nvidia,
                    GraphicsVendor.Amd => gpuRules.Amd,
                    GraphicsVendor.Intel => gpuRules.Intel,
                    _ => null,
                };
                if (rule is not { SuggestedVersion: { Length: > 0 } suggested } || !IsAffected(driver, rule))
                    continue;

                // 官方先消费通用驱动检测结果，该分支不再显示 NVIDIA 特殊版本提醒。
                return preferences.GpuDriverWarningSnoozedUntil > now ||
                       await ShowDriverWarningAsync(appCode, driver, suggested, gpuRules.SilenceDays, now);
            }
        }

        if (preferences is { RenderMode: RenderMode.Vulkan } && !(preferences.NvidiaDriverWarningSnoozedUntil > now) &&
            _nvidia is { Enabled: true, VersionList: { } list } rules)
        {
            var versions = list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(static value => Version.TryParse(value, out var version) ? version : null).ToHashSet();
            var release = drivers.Select(static driver => driver.NvidiaRelease)
                .FirstOrDefault(version => version is not null && versions.Contains(version));
            if (release is not null)
                await ShowNvidiaWarningAsync(appCode, release, rules.SilenceDays, now);
        }

        return true;
    }

    private async Task ShowNvidiaWarningAsync(string appCode, Version release, int days, DateTimeOffset now)
    {
        var silence = SilenceOption(days);
        var message = localization["game.driver_version_currently_installed_device_may_cause"]
            .Replace("%1", "", StringComparison.Ordinal)
            .Replace("%2", release.ToString(), StringComparison.Ordinal)
            .Replace("%3", "", StringComparison.Ordinal)
            .Replace("<br>", "\n", StringComparison.Ordinal);
        var launchWithDx11 = await dialogs.ConfirmAsync(new ConfirmRequest(localization["modal.system_prompt"], message,
            localization["game.launch_directx_11"].Replace("%1", "", StringComparison.Ordinal)
                .Replace("%2", "", StringComparison.Ordinal), localization["game.skip_continue"], Detail: silence));
        if (launchWithDx11 || silence?.Selected == true)
            await settings.UpdateGameAsync(appCode, value => value with
            {
                RenderMode = launchWithDx11 ? RenderMode.DirectX11 : value.RenderMode,
                NvidiaDriverWarningSnoozedUntil = silence?.Selected == true ? now.AddDays(days) : value.NvidiaDriverWarningSnoozedUntil,
            });
    }

    private async Task<bool> ShowDriverWarningAsync(string appCode, GraphicsDriver driver, string suggested, int days, DateTimeOffset now)
    {
        if (days > 30) days = 7;
        var silence = SilenceOption(days);
        var message = localization["gpu.device_installed_driver_version_may_some_known"]
            .Replace("%1", driver.Name, StringComparison.Ordinal)
            .Replace("%2", (driver.NvidiaRelease ?? driver.Version).ToString(), StringComparison.Ordinal)
            .Replace("%3", suggested, StringComparison.Ordinal);
        var openDownload = await dialogs.ConfirmAsync(new ConfirmRequest(localization["modal.system_prompt"], message,
            localization["game.update_gpu_driver"], localization["game.skip_continue"], Detail: silence));
        if (silence?.Selected == true)
            await settings.UpdateGameAsync(appCode, value => value with { GpuDriverWarningSnoozedUntil = now.AddDays(days) });
        if (!openDownload) return true;

        var link = driver.Vendor switch
        {
            GraphicsVendor.Nvidia => "gpu.nv_gpu_driver_home_url",
            GraphicsVendor.Amd => "gpu.amd_gpu_driver_home_url",
            _ => "gpu.inter_gpu_driver_home_url",
        };
        SafeLink.Open(localization[link]);
        return false;
    }

    private ChoiceConfirmDetail? SilenceOption(int days) => days is > 0 and <= 365
        ? new(localization["gpu.do_not_remind_again_within_days"].Replace("%1",
            days.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        : null;

    private static bool IsAffected(GraphicsDriver driver, GpuVendorRules rules)
    {
        if (rules.AllowList?.Contains(driver.Name, StringComparer.OrdinalIgnoreCase) == true ||
            rules.AllowList?.Contains(driver.DeviceId, StringComparer.OrdinalIgnoreCase) == true) return false;

        if (DateOnly.TryParseExact(rules.MinimumReleaseDate, "yyyy.MM.dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var minimumRelease))
        {
            if (driver.ReleaseDate is null) return false;
            if (driver.ReleaseDate < minimumRelease) return true;
        }

        return rules.AffectedVersions?.Any(range =>
            Version.TryParse(range.Minimum, out var min) && Version.TryParse(range.Maximum, out var max) &&
            SortVersion(driver.Version, driver.Vendor) is { } installed &&
            installed >= SortVersion(min, driver.Vendor) && installed <= SortVersion(max, driver.Vendor)) == true;
    }

    private static Version? SortVersion(Version driver, GraphicsVendor vendor) => vendor switch
    {
        GraphicsVendor.Nvidia => GraphicsDriver.ToNvidiaRelease(driver),
        GraphicsVendor.Intel when driver.Build >= 0 && driver.Revision >= 0 => new Version(driver.Build, driver.Revision),
        GraphicsVendor.Intel => null,
        _ => driver,
    };
}
