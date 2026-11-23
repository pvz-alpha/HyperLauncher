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
                    "total_size": "35625370310",
                    "packs": [{
                      "url": "https://cdn.example/1.4.4/package.zip.001",
                      "md5": "44444444444444444444444444444444",
                      "package_size": "8192"
                    }]
                  },
                  "patch": {
                    "url": "https://cdn.example/1.4.4/regular-patch.zip",
                    "md5": "55555555555555555555555555555555",
                    "package_size": "16384",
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
                    "package_size": "768",
                    "total_size": "35625370310",
                    "patches": [{
                      "url": "https://cdn.example/pre-download.zip.001",
                      "md5": "66666666666666666666666666666666",
                      "package_size": "768"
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
        var package = Assert.Single(latest?.Packages ?? []);
        Assert.Equal("package.zip.001", package.Path);
        Assert.Equal(new Uri("https://cdn.example/1.4.4/package.zip.001"), package.Url);
        Assert.Equal(8192, package.Size);
        Assert.Equal("44444444444444444444444444444444", package.Md5);
        Assert.Equal("1.3.3", patch.SourceVersion);
        Assert.Equal("1.4.4", patch.TargetVersion);
        Assert.Equal(35_625_370_310, patch.ExpandedSize);
        Assert.Equal("0123456789abcdef0123456789abcdef", patch.Password);
        Assert.Equal("patch.zip.001", Assert.Single(patch.Parts).FileName);
        Assert.Null(patch.RegularPackage);
        Assert.Equal(new Uri("https://cdn.example/patch.json"), patch.PatchInfo?.Url);
        Assert.Equal(new Uri("https://cdn.example/verify_files"), patch.VerifyFiles?.Url);
        Assert.Equal(["move", "patch"], patch.VerifyCategories);

        var pre = Assert.IsType<HyperSDK.Install.OfficialPreDownloadPackage>(
            preDownload?.OfficialPreDownload);
        Assert.Equal("1.3.3", pre.SourceVersion);
        Assert.Equal("1.4.4", pre.TargetVersion);
        var prePart = Assert.Single(pre.Parts);
        Assert.Equal("pre-download.zip.001", prePart.FileName);
        Assert.Equal("66666666666666666666666666666666", prePart.Md5);
        Assert.Equal(768, preDownload?.TotalBytes);
    }

    [Fact]
    public async Task ResolverKeepsRegularPatchWithoutEncryptedPartsOrPassword()
    {
        const string response = """
            {
              "seq":"1",
              "proxy_rsps":[{
                "kind":"get_latest_game",
                "get_latest_game_rsp":{
                  "request_version":"1.0.0",
                  "version":"2.0.0",
                  "pkg":{"file_path":"https://cdn.example/2.0.0/files"},
                  "patch":{
                    "url":"https://cdn.example/regular-patch.zip",
                    "md5":"11111111111111111111111111111111",
                    "package_size":"1234",
                    "total_size":"5678",
                    "v2_patch_info_url":"https://cdn.example/patch.json",
                    "v2_patch_info_md5":"22222222222222222222222222222222",
                    "v2_patch_info_size":"42",
                    "v2_verify_files_url":"https://cdn.example/verify_files",
                    "v2_verify_files_md5":"33333333333333333333333333333333",
                    "v2_verify_files_size":"84"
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

        var patch = Assert.IsType<HyperSDK.Install.OfficialPatchPackage>(
            (await resolver.GetLatestAsync("endfield"))?.OfficialPatch);

        Assert.Empty(patch.Parts);
        Assert.Null(patch.Password);
        Assert.Equal(new Uri("https://cdn.example/regular-patch.zip"), patch.RegularPackage?.Url);
        Assert.True(patch.RegularPackage?.IsSizeAuthoritative);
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
