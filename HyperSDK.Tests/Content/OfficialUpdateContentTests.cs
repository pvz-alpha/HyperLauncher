using System.Net;
using System.Text;
using HyperSDK.Api;
using HyperSDK.Content;
using Xunit;

namespace HyperSDK.Tests.Content;

public sealed class OfficialUpdateContentTests
{
    [Fact]
    public async Task ResolverMapsOfficialPatchAndPreDownloadMetadata()
    {
        const string response = """
            {
              "seq": "1",
              "proxy_rsps": [{
                "kind": "get_latest_game",
                "get_latest_game_rsp": {
                  "request_version": "1.3.3",
                  "version": "1.4.4",
                  "pkg": {
                    "file_path": "https://cdn.example/1.4.4/files",
                    "total_size": "35625370310"
                  },
                  "patch": {
                    "total_size": "35625370310",
                    "patches": [{
                      "url": "https://cdn.example/patch.zip.001",
                      "md5": "11111111111111111111111111111111",
                      "package_size": "1024"
                    }],
                    "v2_patch_info_url": "https://cdn.example/patch.json",
                    "v2_patch_info_md5": "22222222222222222222222222222222",
                    "v2_patch_info_size": "2048",
                    "v2_verify_files_url": "https://cdn.example/verify_files",
                    "v2_verify_files_md5": "33333333333333333333333333333333",
                    "v2_verify_files_size": "4096",
                    "v2_verify_category_list": ["move", "patch"],
                    "cd_key": "0123456789abcdef0123456789abcdef"
                  },
                  "pre_patch": {
                    "version": "1.4.4",
                    "package_size": "1024",
                    "total_size": "35625370310",
                    "patches": [{
                      "url": "https://cdn.example/patch.zip.001",
                      "md5": "11111111111111111111111111111111",
                      "package_size": "1024"
                    }]
                  }
                }
              }]
            }
            """;
        using var http = new HttpClient(new StaticHandler(response));
        var resolver = new LiveGameContentResolver(
            http,
            options: LauncherApiOptions.Default with { MaxRetryAttempts = 0 });
        resolver.MapAppCode("endfield", "6LL0KJuqHBVz33WK");

        var latest = await resolver.GetLatestAsync("endfield");
        var preDownload = await resolver.GetPreDownloadAsync("endfield");

        var patch = Assert.IsType<HyperSDK.Install.OfficialPatchPackage>(latest?.OfficialPatch);
        Assert.Equal("1.3.3", patch.SourceVersion);
        Assert.Equal("1.4.4", patch.TargetVersion);
        Assert.Equal(35_625_370_310, patch.ExpandedSize);
        Assert.Equal("0123456789abcdef0123456789abcdef", patch.Password);
        Assert.Equal("patch.zip.001", Assert.Single(patch.Parts).FileName);
        Assert.Equal(new Uri("https://cdn.example/patch.json"), patch.PatchInfo?.Url);
        Assert.Equal(new Uri("https://cdn.example/verify_files"), patch.VerifyFiles?.Url);
        Assert.Equal(["move", "patch"], patch.VerifyCategories);

        var pre = Assert.IsType<HyperSDK.Install.OfficialPreDownloadPackage>(
            preDownload?.OfficialPreDownload);
        Assert.Equal("1.4.4", pre.TargetVersion);
        Assert.Equal("patch.zip.001", Assert.Single(pre.Parts).FileName);
        Assert.Equal(1024, preDownload?.TotalBytes);
    }

    private sealed class StaticHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
    }
}
