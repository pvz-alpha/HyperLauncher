using HyperSDK.Abstractions;
using HyperSDK.Localization;
using HyperSDK.Storage;
using Xunit;

namespace HyperSDK.Tests.Storage;

public sealed class SettingsServiceTests
{
    [Fact]
    public async Task DynamicBackgroundEnabledDefaultsTrueAndPersistsIndependentlyFromDynamicWallpaper()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            using (var service = new SettingsService(new BootstrapContext { DataDirectory = root }))
            {
                Assert.Equal(DynamicBackgroundStartupState.Default, service.Launcher.DynamicBackgroundStartupState);
                Assert.True(service.Launcher.DynamicBackgroundEnabled);
                Assert.True(service.Launcher.DynamicWallpaper);

                await service.UpdateLauncherAsync(settings => settings with { DynamicBackgroundEnabled = false });
                await service.FlushAsync();
            }

            var persistedJson = await File.ReadAllTextAsync(StoragePaths.SettingsFile(root));
            Assert.Contains("\"dynamic_bg_startup_state\": 3", persistedJson);
            Assert.DoesNotContain("dynamic_background_enabled", persistedJson);

            using (var reloaded = new SettingsService(new BootstrapContext { DataDirectory = root }))
            {
                await reloaded.LoadAsync();
                Assert.Equal(DynamicBackgroundStartupState.Closed, reloaded.Launcher.DynamicBackgroundStartupState);
                Assert.False(reloaded.Launcher.DynamicBackgroundEnabled);
                Assert.True(reloaded.Launcher.DynamicWallpaper);

                await reloaded.UpdateLauncherAsync(settings => settings with { DynamicWallpaper = false });
                await reloaded.UpdateLauncherAsync(settings => settings with { DynamicBackgroundEnabled = true });
                await reloaded.FlushAsync();
            }

            using var restored = new SettingsService(new BootstrapContext { DataDirectory = root });
            await restored.LoadAsync();
            Assert.Equal(DynamicBackgroundStartupState.Opened, restored.Launcher.DynamicBackgroundStartupState);
            Assert.True(restored.Launcher.DynamicBackgroundEnabled);
            Assert.False(restored.Launcher.DynamicWallpaper);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task LegacySettingsWithoutDynamicBackgroundEnabledDefaultsToTrue()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var path = StoragePaths.SettingsFile(root);
            await File.WriteAllTextAsync(path, """
                {
                  "schema_version": 1,
                  "launcher": {
                    "language": "zh-CN",
                    "dynamic_wallpaper": false
                  },
                  "games": {}
                }
                """);

            using var service = new SettingsService(new BootstrapContext { DataDirectory = root });
            await service.LoadAsync();

            Assert.Equal(DynamicBackgroundStartupState.Default, service.Launcher.DynamicBackgroundStartupState);
            Assert.True(service.Launcher.DynamicBackgroundEnabled);
            Assert.False(service.Launcher.DynamicWallpaper);

            await File.WriteAllTextAsync(path, """
                {
                  "schema_version": 1,
                  "launcher": {
                    "dynamic_bg_startup_state": 99
                  },
                  "games": {}
                }
                """);
            using var invalidStateService = new SettingsService(new BootstrapContext { DataDirectory = root });
            await invalidStateService.LoadAsync();
            Assert.Equal(DynamicBackgroundStartupState.Default, invalidStateService.Launcher.DynamicBackgroundStartupState);
            Assert.True(invalidStateService.Launcher.DynamicBackgroundEnabled);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void PageDisplaySettingsKeysExistInPrimaryAndFallbackLocales()
    {
        using var zhCn = new LocalizationService("zh-CN");
        Assert.Equal("启动器设置", zhCn["settings.common_setting"]);
        Assert.Equal("页面展示", zhCn["settings.page_display"]);
        Assert.Equal("关于", zhCn["settings.launcher_info"]);
        Assert.Equal("背景设置", zhCn["settings.page_display.background_setting"]);
        Assert.Equal("启动动态背景", zhCn["settings.page_display.dynamic_background"]);
        Assert.Equal("开启后展示动态背景，若设备出现卡顿可关闭。", zhCn["settings.page_display.dynamic_background_hint"]);

        foreach (var locale in new[] { "en-US", "zh-TW", "ja-JP", "ko-KR" })
        {
            using var service = new LocalizationService(locale);
            foreach (var key in new[]
            {
                "settings.page_display",
                "settings.page_display.background_setting",
                "settings.page_display.dynamic_background",
                "settings.page_display.dynamic_background_hint",
            })
            {
                Assert.True(service.Contains(key), $"{locale} missing {key}");
                Assert.NotEqual(key, service[key]);
            }
        }
    }

    [Fact]
    public async Task InjectionSettingsRoundTripPerGameAppCode()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var firstPath = Path.Combine(root, "first.dll");
            var secondPath = Path.Combine(root, "second.dll");
            using (var service = new SettingsService(new BootstrapContext { DataDirectory = root }))
            {
                await service.UpdateGameAsync("game-a", settings => settings with
                {
                    Injection = new GameInjectionSettings
                    {
                        Enabled = true,
                        Method = InjectionMethod.ThreadContext,
                        DllPaths = [firstPath, secondPath],
                    },
                });
                await service.UpdateGameAsync("game-b", settings => settings with
                {
                    Injection = new GameInjectionSettings
                    {
                        Enabled = false,
                        Method = InjectionMethod.RemoteThread,
                        DllPaths = [secondPath],
                    },
                });
                await service.FlushAsync();
            }

            using var reloaded = new SettingsService(new BootstrapContext { DataDirectory = root });
            await reloaded.LoadAsync();

            var first = reloaded.GetGame("game-a");
            var second = reloaded.GetGame("game-b");
            Assert.True(first.Injection.Enabled);
            Assert.Equal(InjectionMethod.ThreadContext, first.Injection.Method);
            Assert.Equal([firstPath, secondPath], first.Injection.DllPaths);
            Assert.False(second.Injection.Enabled);
            Assert.Equal(InjectionMethod.RemoteThread, second.Injection.Method);
            Assert.Equal([secondPath], second.Injection.DllPaths);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task ExplicitFlushPropagatesWriteFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        var blockedDirectory = Path.Combine(root, "blocked");

        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(blockedDirectory, "not a directory");

        try
        {
            using var service = new SettingsService(new BootstrapContext
            {
                DataDirectory = blockedDirectory,
            });

            await service.UpdateLauncherAsync(settings => settings with { RunAtLogin = true });

            await Assert.ThrowsAsync<IOException>(() => service.FlushAsync());
            Assert.True(service.Launcher.RunAtLogin);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
