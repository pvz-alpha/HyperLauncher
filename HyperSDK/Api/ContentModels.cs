using System.Text.Json.Serialization;

namespace HyperSDK.Api;

public sealed record GetSidebarResponse
{
    public IReadOnlyList<SidebarItem>? Sidebars { get; init; }

    [JsonIgnore] public IReadOnlyList<SidebarItem> SidebarsOrEmpty => Sidebars ?? [];
}

public sealed record SidebarItem
{

    public string? Media { get; init; }

    public string? DisplayType { get; init; }

    public string? JumpUrl { get; init; }

    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? NeedToken { get; init; }

    public SidebarPicture? Pic { get; init; }

    public IReadOnlyList<SidebarLabel>? SidebarLabels { get; init; }

    [JsonIgnore] public IReadOnlyList<SidebarLabel> SidebarLabelsOrEmpty => SidebarLabels ?? [];
}

public static class SidebarDisplayTypes
{
    public const string Reserve = "DisplayType_RESERVE";
    public const string List = "DisplayType_LIST";
    public const string Grid = "DisplayType_GRID";
    public const string Default = "DisplayType_DEFAULT";
}

public sealed record SidebarPicture
{
    public string? Url { get; init; }
    public string? Description { get; init; }
}

public sealed record SidebarLabel
{

    public string? Content { get; init; }

    public string? JumpUrl { get; init; }

    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? NeedToken { get; init; }

    public string? PicUrl { get; init; }
}

public sealed record GetBannerResponse
{

    public string? DataVersion { get; init; }

    public IReadOnlyList<Banner>? Banners { get; init; }

    [JsonIgnore] public IReadOnlyList<Banner> BannersOrEmpty => Banners ?? [];
}

public sealed record Banner
{

    public string? Id { get; init; }

    public string? Url { get; init; }

    public string? JumpUrl { get; init; }

    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? NeedToken { get; init; }
}

public sealed record GetAnnouncementResponse
{
    public IReadOnlyList<AnnouncementTab>? Tabs { get; init; }

    [JsonIgnore] public IReadOnlyList<AnnouncementTab> TabsOrEmpty => Tabs ?? [];
}

public sealed record AnnouncementTab
{
    public string? TabId { get; init; }

    [JsonPropertyName("tabName")] public string? TabName { get; init; }

    public IReadOnlyList<Announcement>? Announcements { get; init; }

    [JsonIgnore] public IReadOnlyList<Announcement> AnnouncementsOrEmpty => Announcements ?? [];
}

public sealed record Announcement
{

    public string? Content { get; init; }

    public string? JumpUrl { get; init; }

    [JsonPropertyName("start_ts")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? StartTimestamp { get; init; }

    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? NeedToken { get; init; }

    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? Pin { get; init; }

    [JsonIgnore]
    public DateTimeOffset? StartsAt => StartTimestamp is { } ts
        ? DateTimeOffset.FromUnixTimeMilliseconds(ts)
        : null;
}

public sealed record GetMainBackgroundImageResponse
{
    [JsonPropertyName("main_bg_image")] public MainBackgroundImage? MainBackgroundImage { get; init; }
}

public sealed record MainBackgroundImage
{

    public string? Url { get; init; }

    public string? VideoUrl { get; init; }
}

public sealed record GetSingleEntResponse
{
    /// <summary>静态壁纸下显示的热点。</summary>
    public SingleEnt? SingleEnt { get; init; }

    /// <summary>
    /// 动态壁纸播放时显示的热点；官方 Web 0.2.15 起与 <see cref="SingleEnt"/> 分开下发，
    /// 字段全空时动态壁纸下不显示热点，不能回退到静态热点。
    /// </summary>
    public SingleEnt? VideoSingleEnt { get; init; }
}

public sealed record SingleEnt
{

    public string? VersionUrl { get; init; }

    public string? ButtonUrl { get; init; }

    public string? ButtonHoverUrl { get; init; }

    public string? JumpUrl { get; init; }

    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? NeedToken { get; init; }

    [JsonIgnore]
    public bool HasContent => !string.IsNullOrEmpty(VersionUrl) || !string.IsNullOrEmpty(ButtonUrl);
}

public sealed record GetUrlConfigResponse
{

    public string? SurveyUrl { get; init; }

    public string? PaymentUrl { get; init; }
}

public sealed record GetGameImageResponse
{
    [JsonPropertyName("appcode")] public string? AppCode { get; init; }
    [JsonPropertyName("bg")] public string? Background { get; init; }

    public string? Cover { get; init; }
}

public sealed record MainContent
{
    public static readonly MainContent Empty = new();

    public GetSidebarResponse? Sidebar { get; init; }
    public GetSingleEntResponse? SingleEnt { get; init; }
    public GetMainBackgroundImageResponse? MainBackgroundImage { get; init; }
    public GetBannerResponse? Banner { get; init; }
    public GetAnnouncementResponse? Announcement { get; init; }
    public GetUrlConfigResponse? UrlConfig { get; init; }
    public GetGameImageResponse? GameImage { get; init; }

    public bool FromCache { get; init; }

    public IReadOnlyList<SidebarItem> Sidebars => Sidebar?.SidebarsOrEmpty ?? [];
    public IReadOnlyList<Banner> Banners => Banner?.BannersOrEmpty ?? [];
    public IReadOnlyList<AnnouncementTab> AnnouncementTabs => Announcement?.TabsOrEmpty ?? [];

    public LauncherImageSet Images => LauncherImageSet.From(this);

    public static MainContent From(BatchProxyResponse? response, bool fromCache = false)
    {
        if (response is null) return Empty with { FromCache = fromCache };

        var banner = response.Find(ProxyKind.Banner);
        var announcement = response.Find(ProxyKind.Announcement);
        return new MainContent
        {
            Sidebar = response.Find(ProxyKind.Sidebar)?.Sidebar,
            SingleEnt = response.Find(ProxyKind.SingleEnt)?.SingleEnt,
            MainBackgroundImage = response.Find(ProxyKind.MainBackgroundImage)?.MainBackgroundImage,
            Banner = banner?.LatestBanner ?? banner?.Banner,
            Announcement = announcement?.LatestAnnouncement ?? announcement?.Announcement,
            UrlConfig = response.Find(ProxyKind.UrlConfig)?.UrlConfig,
            GameImage = response.Find(ProxyKind.GameImage)?.GameImage,
            FromCache = fromCache,
        };
    }
}

public sealed record GameImageEntry
{
    public required string AppCode { get; init; }
    public GetGameImageResponse? Image { get; init; }

    public Uri? BackgroundUri => LauncherImageSet.ToUri(Image?.Background);
    public Uri? CoverUri => LauncherImageSet.ToUri(Image?.Cover);
}
