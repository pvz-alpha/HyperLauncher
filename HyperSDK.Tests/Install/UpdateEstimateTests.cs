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

    private static OfficialPatchPackage Package() => new()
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
        Password = "key",
    };

    private string PreDownloadRoot()
    {
        var preload = Directory.CreateDirectory(Path.Combine(_root, "preload")).FullName;
        File.WriteAllBytes(Path.Combine(preload, "p.001.tmp"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(preload, "p.002.tmp"), new byte[500]);
        return preload;
    }

    private UpdateEstimate Estimate(OfficialPatchPackage package, string? preDownload) =>
        GameInstaller.EstimateOfficialUpdate(
            "app", package, _root, Path.Combine(_root, "staging"), probedRegularSize: null, officialPreload: preDownload);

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
    public void IncompletePreDownloadDoesNotCountAsAReadyPackage()
    {
        var staging = PreDownloadRoot();
        File.Delete(Path.Combine(staging, "p.002.tmp"));

        var estimate = Estimate(Package(), staging);

        Assert.Equal(1500, estimate.PatchBytes);
        Assert.Equal(0, estimate.PreDownloadedBytes);
    }
}
