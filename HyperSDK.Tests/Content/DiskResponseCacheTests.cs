using HyperSDK.Content;
using Xunit;

namespace HyperSDK.Tests.Content;

public sealed class DiskResponseCacheTests
{
    [Fact]
    public async Task MeasureAndClearIncludePersistedResponses()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "HyperLauncher.Tests",
            Guid.NewGuid().ToString("N"));

        try
        {
            var cache = new DiskResponseCache(root);
            await cache.SetAsync("main_test", "{\"value\":1}", TimeSpan.FromDays(1));

            Assert.True(await cache.MeasureAsync() > 0);

            await cache.ClearAsync();
            Assert.Equal(0, await cache.MeasureAsync());
        }
        finally
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
