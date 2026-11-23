using System.Text.Json;
using HyperSDK.Api;
using Xunit;

namespace HyperSDK.Tests.Content;

public sealed class SingleEntContentTests
{
    // 结构取自 2026-10 终末地生产响应：有视频背景，video_single_ent 字段齐全但全部为空。
    private const string EndfieldResponse = """
        {
          "proxy_rsps": [
            {
              "kind": "get_single_ent",
              "get_single_ent_rsp": {
                "single_ent": {
                  "version_url": "https://cdn.example/version.png",
                  "jump_url": "https://endfield.example/news/1",
                  "button_url": "https://cdn.example/button.png",
                  "button_hover_url": "https://cdn.example/button-hover.png",
                  "need_token": false
                },
                "video_single_ent": {
                  "version_url": "",
                  "version_md5": "",
                  "jump_url": "",
                  "button_url": "",
                  "button_md5": "",
                  "button_hover_url": "",
                  "button_hover_md5": "",
                  "need_token": false
                }
              }
            },
            {
              "kind": "get_main_bg_image",
              "get_main_bg_image_rsp": {
                "main_bg_image": {
                  "url": "https://cdn.example/bg.png",
                  "video_url": "https://cdn.example/bg.mp4"
                }
              }
            }
          ]
        }
        """;

    [Fact]
    public void StaticAndVideoHotspotsAreParsedSeparately()
    {
        var content = Parse(EndfieldResponse);

        Assert.True(content.SingleEnt?.SingleEnt?.HasContent);
        Assert.NotNull(content.SingleEnt?.VideoSingleEnt);
        Assert.False(content.SingleEnt!.VideoSingleEnt!.HasContent);

        var images = content.Images;
        Assert.NotNull(images.BackgroundVideo);
        Assert.Equal("https://cdn.example/version.png", images.HeroArt?.AbsoluteUri);
        Assert.Null(images.VideoHeroArt);
        Assert.Null(images.VideoHeroButton);
        Assert.Null(images.VideoHeroButtonHover);
    }

    private static MainContent Parse(string json) =>
        MainContent.From(JsonSerializer.Deserialize(json, ApiJsonContext.Default.BatchProxyResponse));
}
