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

    [Theory]
    [InlineData("endfield", true)]
    [InlineData("6LL0KJuqHBVz33WK", true)]
    [InlineData("arknights", false)]
    [InlineData("GzD1CpaWgmSq1wew", false)]
    [InlineData("popucom", false)]
    [InlineData("Vp2jukCCSUGztqli", false)]
    public void RenderModeCapabilityAcceptsKnownIdentifiers(string identifier, bool expected)
    {
        Assert.Equal(expected, KnownGames.SupportsRenderMode(identifier));
    }

    [Fact]
    public void ExplicitProfileAllowListOverridesDefaultCapability()
    {
        var arknights = Assert.IsType<KnownGame>(KnownGames.ByIdentifier("arknights"));
        var profile = GameLaunchProfile.Default with
        {
            RenderModeAppCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                arknights.AppCode,
            },
        };

        var commandLine = GameCommandLineBuilder.Build(new GameLaunchRequest
        {
            ExecutablePath = @"C:\Games\Arknights\Arknights.exe",
            AppCode = arknights.AppCode,
            RenderMode = RenderMode.DirectX11,
            UserArguments = "--custom-argument",
            Profile = profile,
        });

        Assert.Contains("-force-d3d11", commandLine.Arguments, StringComparison.Ordinal);
        Assert.Contains("--custom-argument", commandLine.Arguments, StringComparison.Ordinal);
    }
}
