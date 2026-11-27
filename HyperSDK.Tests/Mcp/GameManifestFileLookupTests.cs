using HyperSDK.Install;
using HyperSDK.Mcp;
using Xunit;

namespace HyperSDK.Tests.Mcp;

public sealed class GameManifestFileLookupTests
{
    private static GameManifest CreateManifest(params string[] paths) =>
        new([.. paths.Select(static (path, index) => new ManifestFile
        {
            Path = path,
            Size = 1024 + index,
            Md5 = new string('a', 32),
            Section = ManifestSection.Move,
        })], []);

    [Fact]
    public void SearchFindsGameAssemblyByBareFilenameAndRanksExactMatchesFirst()
    {
        var manifest = CreateManifest(
            "Endfield_Data/Plugins/x86_64/GameAssemblyHelper.dll",
            "Endfield Game/GameAssembly.dll",
            "GameAssembly.dll.bak");

        var (total, truncated, matches) = GameManifestFileLookup.Search(manifest, "GameAssembly.dll", 20);

        Assert.Equal(2, total);
        Assert.False(truncated);
        Assert.Equal("Endfield Game/GameAssembly.dll", matches[0].Path);
        Assert.Equal("GameAssembly.dll", matches[0].FileName);
        Assert.Equal("GameAssembly.dll.bak", matches[1].Path);
    }

    [Fact]
    public void ResolveForDownloadResolvesUniqueNestedFilename()
    {
        var manifest = CreateManifest(
            "Endfield_Data/Managed/UnityEngine.dll",
            "Endfield Game/GameAssembly.dll");

        var result = GameManifestFileLookup.ResolveForDownload(manifest, "GameAssembly.dll");

        var found = Assert.IsType<ManifestFileResolution.Found>(result);
        Assert.Equal("Endfield Game/GameAssembly.dll", found.File.Path);
    }

    [Fact]
    public void ResolveForDownloadReturnsAmbiguousWhenMultipleDirectoriesShareFilename()
    {
        var manifest = CreateManifest(
            "DirA/GameAssembly.dll",
            "Sub/DirB/GameAssembly.dll");

        var result = GameManifestFileLookup.ResolveForDownload(manifest, "GameAssembly.dll");

        var ambiguous = Assert.IsType<ManifestFileResolution.Ambiguous>(result);
        Assert.Equal(2, ambiguous.TotalMatches);
        Assert.False(ambiguous.Truncated);
        Assert.Equal(["DirA/GameAssembly.dll", "Sub/DirB/GameAssembly.dll"],
            ambiguous.Matches.Select(static m => m.Path));
    }

}
