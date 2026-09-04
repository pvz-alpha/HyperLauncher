using HyperSDK.Abstractions;
using HyperSDK.Games;
using Xunit;

namespace HyperSDK.Tests.Games;

public sealed class GameInjectionTests
{
    [Fact]
    public void DisabledInjectionDoesNotOpenProcess()
    {
        var result = new WindowsGameInjectionService().Inject(
            processId: 0,
            new GameInjectionSettings { Enabled = false, DllPaths = ["relative.dll"] });

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.InjectedCount);
    }

    [Fact]
    public void EmptyInjectionListDoesNotOpenProcess()
    {
        var result = new WindowsGameInjectionService().Inject(
            processId: 424242,
            new GameInjectionSettings { Enabled = true });

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.InjectedCount);
    }

    [Theory]
    [InlineData("relative.dll")]
    [InlineData("C:\\temp\\not-a-dll.txt")]
    public void InvalidDllPathIsRejectedBeforeWin32Calls(string path)
    {
        var result = new WindowsGameInjectionService().Inject(
            processId: 424242,
            new GameInjectionSettings { Enabled = true, DllPaths = [path] });

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.FailedIndex);
        Assert.Equal(87, result.Win32Error);
    }
}
