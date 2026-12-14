using System.Net;
using System.Text.Json;
using HyperSDK.Api;
using Xunit;

namespace HyperSDK.Tests.Content;

public sealed class LauncherWebContentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HomeContentReadsOldCacheAndNewNewsResponses(bool latest)
    {
        var prefix = latest ? "get_latest_" : "get_";
        var response = $$$"""
            {"proxy_rsps":[
              {"kind":"{{{prefix}}}banner","{{{prefix}}}banner_rsp":{"banners":[{"id":"1001"}]}},
              {"kind":"{{{prefix}}}announcement","{{{prefix}}}announcement_rsp":{"tabs":[{"tab_id":"notice"}]}}
            ]}
            """;
        var content = MainContent.From(JsonSerializer.Deserialize(response, ApiJsonContext.Default.BatchProxyResponse));

        Assert.Equal("1001", Assert.Single(content.Banners).Id);
        Assert.Equal("notice", Assert.Single(content.AnnouncementTabs).TabId);
    }

    [Fact]
    public void NewsRequestUsesLatestKindsWithExistingRequestFields()
    {
        var request = BatchProxyRequest.For(new ProxyCommonRequest { AppCode = "test-game" },
            [ProxyKind.Banner, ProxyKind.Announcement]);
        using var body = JsonDocument.Parse(JsonSerializer.Serialize(request, ApiJsonContext.Default.BatchProxyRequest));
        var news = body.RootElement.GetProperty("proxy_reqs");

        Assert.Equal("get_latest_banner", news[0].GetProperty("kind").GetString());
        Assert.Equal("test-game", news[0].GetProperty("get_banner_req").GetProperty("appcode").GetString());
        Assert.Equal("get_latest_announcement", news[1].GetProperty("kind").GetString());
        Assert.Equal("test-game", news[1].GetProperty("get_announcement_req").GetProperty("appcode").GetString());
    }

    [Fact]
    public async Task GameIconBatchUsesContextAndKeepsCacheWhenRefreshHasNoResult()
    {
        using var handler = new IconHandler();
        using var http = new HttpClient(handler);
        var api = new LauncherApiClient(http, new LauncherApiOptions { Channel = "1", SubChannel = "611" });

        var icons = await api.GetGameIconsAsync(["b", "a"], "zh-cn", CacheMode.Refresh);
        Assert.Equal("https://cdn.example/a.png", icons?["a"].WebIcon);
        Assert.Null(icons?["b"].WebIcon);

        var cached = await api.GetGameIconsAsync(["a", "b"], "zh-cn", CacheMode.Refresh);
        Assert.Equal(icons?["a"], cached?["a"]);
        Assert.Equal(2, handler.CallCount);
        Assert.Null(await api.GetGameIconsAsync(["a", "b"], "en-us", CacheMode.CacheOnly));
        Assert.Equal(2, handler.CallCount);
    }

    private sealed class IconHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var batch = body.RootElement.GetProperty("proxy_reqs")[0];
            Assert.Equal("get_game_icon", batch.GetProperty("kind").GetString());
            var parameters = batch.GetProperty("get_game_icon_req").GetProperty("params");
            Assert.Equal("b", parameters.GetProperty("b").GetProperty("appcode").GetString());
            Assert.Equal("zh-cn", parameters.GetProperty("a").GetProperty("language").GetString());
            Assert.Equal("611", parameters.GetProperty("a").GetProperty("sub_channel").GetString());
            Assert.Equal("Windows", parameters.GetProperty("a").GetProperty("platform").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(++CallCount == 1
                    ? """
                      {"proxy_rsps":[{"kind":"get_game_icon","get_game_icon_rsp":{"result":{
                        "a":{"web_icon":"https://cdn.example/a.png"},"b":{}
                      }}}]}
                      """
                    : """{"proxy_rsps":[{"kind":"get_game_icon"}]}"""),
            };
        }
    }
}
