using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Localization;
using HyperSDK.Mcp;
using HyperSDK.Storage;
using Xunit;

namespace HyperSDK.Tests.Mcp;

public sealed class SettingsMcpToolsTests
{
    [Fact]
    public async Task LauncherPatchUpdatesDynamicBackgroundEnabledIndependentlyFromDynamicWallpaper()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            using var settings = new SettingsService(new BootstrapContext { DataDirectory = root });
            using var localization = new LocalizationService("zh-CN");
            var tools = new SettingsMcpTools(settings, localization, null!, null!);

            var initial = tools.ReadLauncher(settings.Launcher);
            Assert.True(initial.DynamicBackgroundEnabled);
            Assert.True(initial.DynamicWallpaper);

            var disableGlobal = new SettingsMcpTools.LauncherPatch();
            Assert.True(disableGlobal.TryRead("dynamic_background_enabled", ParseJson("false"), localization));
            Assert.True(await tools.UpdateLauncherAsync(disableGlobal, CancellationToken.None));

            var afterDisable = tools.ReadLauncher(settings.Launcher);
            Assert.False(afterDisable.DynamicBackgroundEnabled);
            Assert.True(afterDisable.DynamicWallpaper);

            var switchPreference = new SettingsMcpTools.LauncherPatch();
            Assert.True(switchPreference.TryRead("dynamic_wallpaper", ParseJson("false"), localization));
            Assert.True(await tools.UpdateLauncherAsync(switchPreference, CancellationToken.None));

            var reenableGlobal = new SettingsMcpTools.LauncherPatch();
            Assert.True(reenableGlobal.TryRead("dynamic_background_enabled", ParseJson("true"), localization));
            Assert.True(await tools.UpdateLauncherAsync(reenableGlobal, CancellationToken.None));

            var restored = tools.ReadLauncher(settings.Launcher);
            Assert.True(restored.DynamicBackgroundEnabled);
            Assert.False(restored.DynamicWallpaper);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
