using HyperSDK.Install;
using HyperSDK.Models;
using Xunit;

namespace HyperSDK.Tests.Install;

public sealed class UpdateEstimateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hl-estimate-" + Guid.NewGuid().ToString("N"));

    public UpdateEstimateTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static OfficialPatchPackage Package(string? password = "key") => new()
    {
        SourceVersion = "1.4.4",
        TargetVersion = "1.5.3",
        Parts =
        [
            new OfficialArchivePart { Url = new Uri("https://cdn.example/p.001"), FileName = "p.001", Size = 1000 },
            new OfficialArchivePart { Url = new Uri("https://cdn.example/p.002"), FileName = "p.002", Size = 500 },
        ],
        RegularPackage = new OfficialRemoteFile { Url = new Uri("https://cdn.example/patch.zip"), Size = 4000 },
        ExpandedSize = 2000,
        Password = password,
    };

    private string PreDownloadRoot()
    {
        var staging = Path.Combine(_root, "predownload");
        var payload = InstallPaths.PayloadDirectory(staging);
        Directory.CreateDirectory(payload);
        File.WriteAllBytes(Path.Combine(payload, "p.001"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(payload, "p.002"), new byte[500]);
        return staging;
    }

    private UpdateEstimate Estimate(OfficialPatchPackage package, string? preDownload, string? source = "1.4.4") =>
        GameInstaller.EstimateOfficialUpdate(
            "app", package, _root, Path.Combine(_root, "staging"), preDownload, source, "1.5.3", probedRegularSize: null);

    [Fact]
    public void CompletePreDownloadReportsCachedPatch()
    {
        var estimate = Estimate(Package(), PreDownloadRoot());

        Assert.True(estimate.HasPatchInfo);
        Assert.Equal(1500, estimate.PatchBytes);
        Assert.Equal(1500, estimate.PreDownloadedBytes);
        // 分卷已在本地，所需空间只含解压结果和余量，不再计入分卷下载量。
        Assert.True(estimate.RequiredBytes >= 2000);
        Assert.True(estimate.RequiredBytes < 2000 + 1500 + 64L * 1024 * 1024 + 100);
    }

    [Fact]
    public void IncompletePreDownloadFallsBackToRegularZip()
    {
        var staging = PreDownloadRoot();
        File.Delete(Path.Combine(InstallPaths.PayloadDirectory(staging), "p.002"));

        var estimate = Estimate(Package(), staging);

        // 安装器不会复用不完整的分卷，因此不能显示“其中已预下载”。
        Assert.Equal(4000, estimate.PatchBytes);
        Assert.Equal(0, estimate.PreDownloadedBytes);
    }

    [Fact]
    public void PreDownloadForAnotherSourceVersionIsIgnored()
    {
        var estimate = Estimate(Package(), PreDownloadRoot(), source: "1.3.3");

        Assert.Equal(4000, estimate.PatchBytes);
        Assert.Equal(0, estimate.PreDownloadedBytes);
    }

    [Fact]
    public void MissingCdKeyCannotReusePreDownload()
    {
        var estimate = Estimate(Package(password: null), PreDownloadRoot());

        Assert.Equal(0, estimate.PreDownloadedBytes);
    }

    [Fact]
    public void ManifestUpdateHasNoPatchInfo()
    {
        var estimate = GameInstaller.EstimateManifestUpdate("app", "2.0", _root, Path.Combine(_root, "staging"), 1234);

        Assert.False(estimate.HasPatchInfo);
        Assert.Equal(1234, estimate.PatchBytes);
        Assert.True(estimate.IsAvailableKnown);
    }
}
