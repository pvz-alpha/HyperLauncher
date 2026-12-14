using HyperSDK.Api;

namespace HyperLauncher.ViewModels.Home;

/// <summary>右侧媒体栏的单个外部链接及其本地缓存缩略图状态。</summary>
public sealed class MediaLink : ReactiveObject
{
    private MediaLink(SidebarItem item)
    {
        Item = item;
        Media = item.Media?.Trim() ?? string.Empty;
        JumpUrl = item.JumpUrl;
    }

    public SidebarItem Item { get; }

    public string Media { get; }

    public string? JumpUrl { get; }

    public string Monogram => Media.Length <= 2 ? Media : Media[..2];

    public string? IconKey => Media.ToUpperInvariant() switch
    {
        "BILIBILI" => "IconMediaBilibili",
        "CLOUDGAME" => "IconMediaCloudGame",
        "CS" or "CS_GL" => "IconMediaCs",
        "DISCORD" => "IconMediaDiscord",
        "DOUYIN" or "TIKTOK" => "IconMediaDouyin",
        "FACEBOOK" => "IconMediaFacebook",
        "SKLAND" or "SKLAND_GL" => "IconMediaSkland",
        "SKLANDTOOL" => "IconMediaSklandTool",
        "TAPTAP" => "IconMediaTaptap",
        "WECHAT" => "IconMediaWechat",
        "WEIBO" => "IconMediaWeibo",
        "WHATSAPP" => "IconMediaWhatsApp",
        "X" => "IconMediaX",
        "XIAOHONGSHU" => "IconMediaXiaohongshu",
        "YOUTUBE" => "IconMediaYouTube",
        _ => null,
    };

    public bool HasIcon => IconKey is not null;

    public bool HasFlyout =>
        !string.IsNullOrWhiteSpace(Item.Pic?.Url) || Item.SidebarLabelsOrEmpty.Count > 0;

    public bool IsFlyoutOpen
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public static MediaLink From(SidebarItem item) => new(item);
}
