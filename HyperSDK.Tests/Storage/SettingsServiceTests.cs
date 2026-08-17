using HyperSDK.Abstractions;
using HyperSDK.Storage;
using Xunit;

namespace HyperSDK.Tests.Storage;

public sealed class SettingsServiceTests
{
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
