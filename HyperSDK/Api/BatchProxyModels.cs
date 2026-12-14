using System.Text.Json.Serialization;
using HyperSDK.Models;

namespace HyperSDK.Api;

public sealed record ProxyCommonRequest
{

    [JsonPropertyName("appcode")] public string AppCode { get; init; } = "";

    public string Language { get; init; } = LanguageCodes.ChineseSimplified;

    public string Channel { get; init; } = "1";

    public string SubChannel { get; init; } = "1";

    public string Platform { get; init; } = "Windows";

    public string Source { get; init; } = "launcher";

    public static ProxyCommonRequest ForRegion(LauncherRegion region, string appCode, string language)
    {
        var channel = region == LauncherRegion.Global ? "6" : "1";
        return new ProxyCommonRequest
        {
            AppCode = appCode,
            Language = language,
            Channel = channel,
            SubChannel = channel,
        };
    }
}

public static class LanguageCodes
{
    public const string ChineseSimplified = "zh-cn";
    public const string ChineseTraditional = "zh-tw";
    public const string English = "en-us";
    public const string Japanese = "ja-jp";
    public const string Korean = "ko-kr";
    public const string Russian = "ru-ru";
    public const string Spanish = "es-es";
    public const string SpanishLatam = "es-mx";
    public const string Portuguese = "pt-br";
    public const string German = "de-de";
    public const string French = "fr-fr";
    public const string Thai = "th-th";
    public const string Vietnamese = "vi-vn";
    public const string Indonesian = "id-id";
    public const string Italian = "it-it";
}

public enum ProxyKind
{
    Sidebar,
    SingleEnt,
    MainBackgroundImage,
    Banner,
    Announcement,
    UrlConfig,
    GameImage,
}

public static class ProxyKindNames
{
    public const string Sidebar = "get_sidebar";
    public const string SingleEnt = "get_single_ent";
    public const string MainBackgroundImage = "get_main_bg_image";
    public const string Banner = "get_banner";
    public const string Announcement = "get_announcement";
    public const string LatestBanner = "get_latest_banner";
    public const string LatestAnnouncement = "get_latest_announcement";
    public const string UrlConfig = "get_url_config";
    public const string GameImage = "get_game_image";
    public const string GameIcon = "get_game_icon";

    public static readonly ProxyKind[] MainPageKinds =
    [
        ProxyKind.Sidebar,
        ProxyKind.SingleEnt,
        ProxyKind.MainBackgroundImage,
        ProxyKind.Banner,
        ProxyKind.Announcement,
        ProxyKind.UrlConfig,
    ];

    public static string ToWire(ProxyKind kind) => kind switch
    {
        ProxyKind.Sidebar => Sidebar,
        ProxyKind.SingleEnt => SingleEnt,
        ProxyKind.MainBackgroundImage => MainBackgroundImage,
        ProxyKind.Banner => LatestBanner,
        ProxyKind.Announcement => LatestAnnouncement,
        ProxyKind.UrlConfig => UrlConfig,
        ProxyKind.GameImage => GameImage,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

public sealed record BatchProxyRequest
{
    [JsonPropertyName("proxy_reqs")] public IReadOnlyList<ProxyRequest>? ProxyRequests { get; init; }

    public static BatchProxyRequest For(ProxyCommonRequest common, IEnumerable<ProxyKind> kinds)
    {
        ArgumentNullException.ThrowIfNull(common);
        ArgumentNullException.ThrowIfNull(kinds);

        var reqs = new List<ProxyRequest>();
        foreach (var kind in kinds) reqs.Add(ProxyRequest.For(common, kind));
        return new BatchProxyRequest { ProxyRequests = reqs };
    }
}

public sealed record ProxyRequest
{
    public string? Kind { get; init; }

    [JsonPropertyName("get_sidebar_req")] public ProxyCommonRequest? SidebarRequest { get; init; }
    [JsonPropertyName("get_single_ent_req")] public ProxyCommonRequest? SingleEntRequest { get; init; }
    [JsonPropertyName("get_main_bg_image_req")] public ProxyCommonRequest? MainBackgroundImageRequest { get; init; }
    [JsonPropertyName("get_banner_req")] public ProxyCommonRequest? BannerRequest { get; init; }
    [JsonPropertyName("get_announcement_req")] public ProxyCommonRequest? AnnouncementRequest { get; init; }
    [JsonPropertyName("get_url_config_req")] public ProxyCommonRequest? UrlConfigRequest { get; init; }
    [JsonPropertyName("get_game_image_req")] public ProxyCommonRequest? GameImageRequest { get; init; }
    [JsonPropertyName("get_game_icon_req")] public GetGameIconRequest? GameIconRequest { get; init; }

    public static ProxyRequest For(ProxyCommonRequest common, ProxyKind kind) => kind switch
    {
        ProxyKind.Sidebar => new ProxyRequest { Kind = ProxyKindNames.Sidebar, SidebarRequest = common },
        ProxyKind.SingleEnt => new ProxyRequest { Kind = ProxyKindNames.SingleEnt, SingleEntRequest = common },
        ProxyKind.MainBackgroundImage => new ProxyRequest { Kind = ProxyKindNames.MainBackgroundImage, MainBackgroundImageRequest = common },
        ProxyKind.Banner => new ProxyRequest { Kind = ProxyKindNames.LatestBanner, BannerRequest = common },
        ProxyKind.Announcement => new ProxyRequest { Kind = ProxyKindNames.LatestAnnouncement, AnnouncementRequest = common },
        ProxyKind.UrlConfig => new ProxyRequest { Kind = ProxyKindNames.UrlConfig, UrlConfigRequest = common },
        ProxyKind.GameImage => new ProxyRequest { Kind = ProxyKindNames.GameImage, GameImageRequest = common },
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

public sealed record BatchProxyResponse
{
    [JsonPropertyName("proxy_rsps")] public IReadOnlyList<ProxyResponse>? ProxyResponses { get; init; }

    [JsonIgnore]
    public IReadOnlyList<ProxyResponse> ProxyResponsesOrEmpty => ProxyResponses ?? [];

    public ProxyResponse? Find(ProxyKind kind)
    {
        if (Find(ProxyKindNames.ToWire(kind)) is { } response) return response;
        // 主页缓存中可能还有 0.2.15 的原始响应。
        return kind switch
        {
            ProxyKind.Banner => Find(ProxyKindNames.Banner),
            ProxyKind.Announcement => Find(ProxyKindNames.Announcement),
            _ => null,
        };
    }

    internal ProxyResponse? Find(string wire)
    {
        foreach (var rsp in ProxyResponsesOrEmpty)
        {
            if (string.Equals(rsp.Kind, wire, StringComparison.Ordinal)) return rsp;
        }

        return null;
    }
}

public sealed record ProxyResponse
{
    public string? Kind { get; init; }

    [JsonPropertyName("get_sidebar_rsp")] public GetSidebarResponse? Sidebar { get; init; }
    [JsonPropertyName("get_single_ent_rsp")] public GetSingleEntResponse? SingleEnt { get; init; }
    [JsonPropertyName("get_main_bg_image_rsp")] public GetMainBackgroundImageResponse? MainBackgroundImage { get; init; }
    [JsonPropertyName("get_banner_rsp")] public GetBannerResponse? Banner { get; init; }
    [JsonPropertyName("get_announcement_rsp")] public GetAnnouncementResponse? Announcement { get; init; }
    [JsonPropertyName("get_latest_banner_rsp")] public GetBannerResponse? LatestBanner { get; init; }
    [JsonPropertyName("get_latest_announcement_rsp")] public GetAnnouncementResponse? LatestAnnouncement { get; init; }
    [JsonPropertyName("get_url_config_rsp")] public GetUrlConfigResponse? UrlConfig { get; init; }
    [JsonPropertyName("get_game_image_rsp")] public GetGameImageResponse? GameImage { get; init; }
    [JsonPropertyName("get_game_icon_rsp")] public GetGameIconResponse? GameIcon { get; init; }
}

public sealed record GetGameIconRequest(IReadOnlyDictionary<string, GameIconRequestParams> Params);

public sealed record GameIconRequestParams(
    [property: JsonPropertyName("appcode")] string AppCode,
    string Language, string Channel, string SubChannel, string Platform);

public sealed record GetGameIconResponse(IReadOnlyDictionary<string, GameIconEntry>? Result);

public sealed record GameIconEntry(string? WebIcon);
