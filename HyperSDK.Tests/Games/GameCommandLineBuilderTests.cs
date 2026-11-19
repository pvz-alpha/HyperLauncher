using HyperSDK.Games;
using HyperSDK.Models;
using Xunit;

namespace HyperSDK.Tests.Games;

public sealed class GameCommandLineBuilderTests
{
    [Theory]
    [InlineData("endfield", true)]
    [InlineData("arknights", false)]
    [InlineData("popucom", false)]
    public void DefaultProfileAddsRenderModeOnlyForEndfield(string identifier, bool expectsDirectX11)
    {
        var game = Assert.IsType<KnownGame>(KnownGames.ByIdentifier(identifier));
        const string customArguments = "--hyper-test custom-value";

        var commandLine = GameCommandLineBuilder.Build(new GameLaunchRequest
        {
            ExecutablePath = $@"C:\Games\{game.ProductName}\{game.ProductName}.exe",
            AppCode = game.AppCode,
            RenderMode = RenderMode.DirectX11,
            UserArguments = customArguments,
        });

        Assert.Equal(expectsDirectX11, commandLine.Arguments.Contains("-force-d3d11", StringComparison.Ordinal));
        Assert.Contains(customArguments, commandLine.Arguments, StringComparison.Ordinal);
    }
}
