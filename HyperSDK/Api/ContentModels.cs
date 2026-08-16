using System.Text.Json.Serialization;

namespace HyperSDK.Api;

public sealed record GetSidebarResponse
{
    [JsonPropertyName("sidebars")] public IReadOnlyList<SidebarItem>? Sidebars { get; init; }

    [JsonIgnore] public IReadOnlyList<SidebarItem> SidebarsOrEmpty => Sidebars ?? [];
}

public sealed record SidebarItem
{

    [JsonPropertyName("media")] public string? Media { get; init; }

    [JsonPropertyName("display_type")] public string? DisplayType { get; init; }

    [JsonPropertyName("jump_url")] public string? JumpUrl { get; init; }

    [JsonPropertyName("need_token")]
    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? NeedToken { get; init; }

    [JsonPropertyName("pic")] public SidebarPicture? Pic { get; init; }

    [JsonPropertyName("sidebar_labels")] public IReadOnlyList<SidebarLabel>? SidebarLabels { get; init; }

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
    [JsonPropertyName("url")] public string? Url { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
}

public sealed record SidebarLabel
{

    [JsonPropertyName("content")] public string? Content { get; init; }

    [JsonPropertyName("jump_url")] public string? JumpUrl { get; init; }

    [JsonPropertyName("pic_url")] public string? PicUrl { get; init; }
}

public sealed record GetBannerResponse
{

    [JsonPropertyName("data_version")] public string? DataVersion { get; init; }

    [JsonPropertyName("banners")] public IReadOnlyList<Banner>? Banners { get; init; }

    [JsonIgnore] public IReadOnlyList<Banner> BannersOrEmpty => Banners ?? [];
}

public sealed record Banner
{

    [JsonPropertyName("id")] public string? Id { get; init; }

    [JsonPropertyName("url")] public string? Url { get; init; }

    [JsonPropertyName("jump_url")] public string? JumpUrl { get; init; }

    [JsonPropertyName("need_token")]
    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? NeedToken { get; init; }
}

public sealed record GetAnnouncementResponse
{
    [JsonPropertyName("tabs")] public IReadOnlyList<AnnouncementTab>? Tabs { get; init; }

    [JsonIgnore] public IReadOnlyList<AnnouncementTab> TabsOrEmpty => Tabs ?? [];
}

public sealed record AnnouncementTab
{
    [JsonPropertyName("tab_id")] public string? TabId { get; init; }

    [JsonPropertyName("tabName")] public string? TabName { get; init; }

    [JsonPropertyName("announcements")] public IReadOnlyList<Announcement>? Announcements { get; init; }

    [JsonIgnore] public IReadOnlyList<Announcement> AnnouncementsOrEmpty => Announcements ?? [];
}

public sealed record Announcement
{

    [JsonPropertyName("content")] public string? Content { get; init; }

    [JsonPropertyName("jump_url")] public string? JumpUrl { get; init; }

    [JsonPropertyName("start_ts")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? StartTimestamp { get; init; }

    [JsonPropertyName("need_token")]
    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? NeedToken { get; init; }

    [JsonPropertyName("pin")]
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

    [JsonPropertyName("url")] public string? Url { get; init; }

    [JsonPropertyName("video_url")] public string? VideoUrl { get; init; }
}

public sealed record GetSingleEntResponse
{
    [JsonPropertyName("single_ent")] public SingleEnt? SingleEnt { get; init; }
}

public sealed record SingleEnt
{

    [JsonPropertyName("version_url")] public string? VersionUrl { get; init; }

    [JsonPropertyName("button_url")] public string? ButtonUrl { get; init; }

    [JsonPropertyName("button_hover_url")] public string? ButtonHoverUrl { get; init; }

    [JsonPropertyName("jump_url")] public string? JumpUrl { get; init; }

    [JsonPropertyName("need_token")]
    [JsonConverter(typeof(LenientBooleanConverter))]
    public bool? NeedToken { get; init; }

    [JsonIgnore]
    public bool HasContent => !string.IsNullOrEmpty(VersionUrl) || !string.IsNullOrEmpty(ButtonUrl);
}

public sealed record GetUrlConfigResponse
{

    [JsonPropertyName("survey_url")] public string? SurveyUrl { get; init; }

    [JsonPropertyName("payment_url")] public string? PaymentUrl { get; init; }
}

public sealed record GetGameImageResponse
{

    [JsonPropertyName("bg")] public string? Background { get; init; }

    [JsonPropertyName("cover")] public string? Cover { get; init; }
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

        return new MainContent
        {
            Sidebar = response.Find(ProxyKind.Sidebar)?.Sidebar,
            SingleEnt = response.Find(ProxyKind.SingleEnt)?.SingleEnt,
            MainBackgroundImage = response.Find(ProxyKind.MainBackgroundImage)?.MainBackgroundImage,
            Banner = response.Find(ProxyKind.Banner)?.Banner,
            Announcement = response.Find(ProxyKind.Announcement)?.Announcement,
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
