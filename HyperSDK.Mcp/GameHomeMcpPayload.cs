using System.Collections.Frozen;
using System.Text.Json.Serialization;
using HyperSDK.Abstractions;
using HyperSDK.Api;

namespace HyperSDK.Mcp;

/// <summary>主页内容的只读 MCP 载荷，显式映射展示层级并清洗公开链接中的登录凭据参数。</summary>
internal sealed record McpGameHomeContent(
    string AppCode,
    string Publisher,
    string Language,
    bool FromCache,
    McpHomeWallpapers? Wallpapers,
    McpHomeCarousel? Carousel,
    McpMediaSidebarItem[]? MediaSidebar,
    McpVersionHotspots? VersionHotspots,
    McpAnnouncementTabSummary[]? AnnouncementTabs,
    McpHomeLinks? Links,
    McpCatalogueArtwork? CatalogueArtwork)
{
    // 仅剔除登录与会话凭据参数，保留 auth_key 等 CDN 签名和普通查询参数。
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CredentialKeys =
        ((string[])
        [
            "token",
            "hg_token",
            "gl_token",
            "x_session_code",
            "access_token",
            "id_token",
            "session_token",
            "refresh_token",
            "auth_token",
            "session_code",
            "oauth_token",
            "grant_code",
        ]).ToFrozenSet(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();

    public static McpGameHomeContent From(ContentUpdate update)
    {
        var content = update.Content;
        return new(
            update.AppCode?.Trim() ?? string.Empty,
            McpPublisher.Name(update.Publisher),
            update.Language?.Trim() ?? string.Empty,
            content?.FromCache ?? false,
            MapWallpapers(content?.MainBackgroundImage?.MainBackgroundImage),
            MapCarousel(content?.Banner),
            MapMediaSidebar(content?.Sidebar),
            MapVersionHotspots(content?.SingleEnt),
            MapAnnouncementTabs(content?.Announcement),
            MapLinks(content?.UrlConfig),
            MapCatalogueArtwork(content?.GameImage));
    }

    private static McpHomeWallpapers? MapWallpapers(MainBackgroundImage? background)
    {
        if (background is null) return null;

        var staticImageUrl = SanitizeUrl(background.Url);
        var dynamicVideoUrl = SanitizeUrl(background.VideoUrl);
        return staticImageUrl is null && dynamicVideoUrl is null
            ? null
            : new(staticImageUrl, dynamicVideoUrl);
    }

    private static McpHomeCarousel? MapCarousel(GetBannerResponse? banner)
    {
        if (banner is null) return null;

        var dataVersion = NonEmpty(banner.DataVersion);
        McpCarouselBanner[] banners =
        [
            .. banner.BannersOrEmpty
                .Select(MapBanner)
                .OfType<McpCarouselBanner>(),
        ];
        return dataVersion is null && banners.Length == 0
            ? null
            : new(dataVersion, banners);
    }

    private static McpCarouselBanner? MapBanner(Banner? item)
    {
        if (item is null) return null;
        var id = NonEmpty(item.Id);
        var imageUrl = SanitizeUrl(item.Url);
        var jumpUrl = SanitizeUrl(item.JumpUrl);
        return id is null && imageUrl is null && jumpUrl is null
            ? null
            : new(id, imageUrl, jumpUrl, item.NeedToken is true);
    }

    private static McpMediaSidebarItem[]? MapMediaSidebar(GetSidebarResponse? sidebar)
    {
        if (sidebar?.Sidebars is not { Count: > 0 } sidebars) return null;

        McpMediaSidebarItem[] items =
        [
            .. sidebars
                .Select(MapSidebarItem)
                .OfType<McpMediaSidebarItem>(),
        ];
        return items.Length == 0 ? null : items;
    }

    private static McpMediaSidebarItem? MapSidebarItem(SidebarItem? item)
    {
        if (item is null) return null;
        var media = NonEmpty(item.Media);
        var displayType = NonEmpty(item.DisplayType);
        var jumpUrl = SanitizeUrl(item.JumpUrl);
        var picture = MapSidebarPicture(item.Pic);
        var labels = MapSidebarLabels(item.SidebarLabels);

        return media is null && displayType is null && jumpUrl is null && picture is null && labels is null
            ? null
            : new(media, displayType, jumpUrl, item.NeedToken is true, picture, labels);
    }

    private static McpSidebarPicture? MapSidebarPicture(SidebarPicture? picture)
    {
        if (picture is null) return null;

        var url = SanitizeUrl(picture.Url);
        var description = NonEmpty(picture.Description);
        return url is null && description is null ? null : new(url, description);
    }

    private static McpSidebarLabel[]? MapSidebarLabels(IReadOnlyList<SidebarLabel>? source)
    {
        if (source is not { Count: > 0 }) return null;

        McpSidebarLabel[] labels =
        [
            .. source
                .Select(static label =>
                {
                    if (label is null) return null;
                    var text = NonEmpty(label.Content);
                    var jumpUrl = SanitizeUrl(label.JumpUrl);
                    var pictureUrl = SanitizeUrl(label.PicUrl);
                    return text is null && jumpUrl is null && pictureUrl is null
                        ? null
                        : new McpSidebarLabel(text, jumpUrl, pictureUrl, label.NeedToken is true);
                })
                .OfType<McpSidebarLabel>(),
        ];
        return labels.Length == 0 ? null : labels;
    }

    private static McpVersionHotspots? MapVersionHotspots(GetSingleEntResponse? singleEnt)
    {
        if (singleEnt is null) return null;

        // 静态与动态热点层彼此独立，动态层为空时直接省略，不得回退到静态层。
        var staticHotspot = MapHotspot(singleEnt.SingleEnt);
        var dynamicHotspot = MapHotspot(singleEnt.VideoSingleEnt);
        return staticHotspot is null && dynamicHotspot is null
            ? null
            : new(staticHotspot, dynamicHotspot);
    }

    private static McpVersionHotspot? MapHotspot(SingleEnt? hotspot)
    {
        if (hotspot is null) return null;

        var logoUrl = SanitizeUrl(hotspot.VersionUrl);
        var buttonUrl = SanitizeUrl(hotspot.ButtonUrl);
        var buttonHoverUrl = SanitizeUrl(hotspot.ButtonHoverUrl);
        var jumpUrl = SanitizeUrl(hotspot.JumpUrl);
        return logoUrl is null && buttonUrl is null && buttonHoverUrl is null && jumpUrl is null
            ? null
            : new(logoUrl, buttonUrl, buttonHoverUrl, jumpUrl, hotspot.NeedToken is true);
    }

    private static McpAnnouncementTabSummary[]? MapAnnouncementTabs(GetAnnouncementResponse? announcement)
    {
        if (announcement?.Tabs is not { Count: > 0 } tabs) return null;

        McpAnnouncementTabSummary[] summaries =
        [
            .. tabs
                .Select(static tab =>
                {
                    if (tab is null) return null;
                    var tabId = NonEmpty(tab.TabId);
                    var title = NonEmpty(tab.TabName);
                    var itemCount = tab.AnnouncementsOrEmpty.Count;
                    return tabId is null && title is null && itemCount == 0
                        ? null
                        : new McpAnnouncementTabSummary(tabId, title, itemCount);
                })
                .OfType<McpAnnouncementTabSummary>(),
        ];
        return summaries.Length == 0 ? null : summaries;
    }

    private static McpHomeLinks? MapLinks(GetUrlConfigResponse? links)
    {
        if (links is null) return null;

        var surveyUrl = SanitizeUrl(links.SurveyUrl);
        var paymentUrl = SanitizeUrl(links.PaymentUrl);
        return surveyUrl is null && paymentUrl is null ? null : new(surveyUrl, paymentUrl);
    }

    private static McpCatalogueArtwork? MapCatalogueArtwork(GetGameImageResponse? image)
    {
        if (image is null) return null;

        var backgroundUrl = SanitizeUrl(image.Background);
        var coverUrl = SanitizeUrl(image.Cover);
        return backgroundUrl is null && coverUrl is null ? null : new(backgroundUrl, coverUrl);
    }

    private static string? NonEmpty(string? value) =>
        value?.Trim() is { Length: > 0 } trimmed ? trimmed : null;

    private static string? SanitizeUrl(string? rawUrl)
    {
        var trimmed = NonEmpty(rawUrl);
        if (trimmed is null || ContainsControlChar(trimmed)) return null;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0)
        {
            return null;
        }

        // 同时拒绝像 https://@host 这类空 userinfo 形式；未移除凭据时保留原始字符串以保护 CDN 签名。
        var original = uri.OriginalString;
        var schemeSeparator = original.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator < 0) return null;

        var authorityRest = original.AsSpan(schemeSeparator + 3);
        var authorityEnd = authorityRest.IndexOfAny('/', '?', '#');
        var authority = authorityEnd >= 0 ? authorityRest[..authorityEnd] : authorityRest;
        if (authority.Contains('@')) return null;

        var hashIndex = original.IndexOf('#');
        var beforeHash = hashIndex >= 0 ? original.AsSpan(0, hashIndex) : original.AsSpan();
        var queryStart = beforeHash.IndexOf('?');
        var query = queryStart >= 0 ? WithoutCredentials(beforeHash[(queryStart + 1)..]) : null;
        var fragment = hashIndex >= 0 ? SanitizeFragment(original.AsSpan(hashIndex + 1)) : null;
        if (query is null && fragment is null) return original;

        var prefix = query switch
        {
            null => beforeHash.ToString(),
            "" => beforeHash[..queryStart].ToString(),
            _ => string.Concat(beforeHash[..(queryStart + 1)], query),
        };
        return fragment switch
        {
            null when hashIndex >= 0 => string.Concat(prefix, original.AsSpan(hashIndex)),
            null or "" => prefix,
            _ => $"{prefix}#{fragment}",
        };
    }

    private static string? SanitizeFragment(ReadOnlySpan<char> fragment)
    {
        // OAuth 回跳和内嵌页面可能将会话参数放在井号后。
        var question = fragment.IndexOf('?');
        if (question < 0) return WithoutCredentials(fragment);
        return WithoutCredentials(fragment[(question + 1)..]) switch
        {
            null => null,
            "" => fragment[..question].ToString(),
            { } rest => string.Concat(fragment[..(question + 1)], rest),
        };
    }

    private static string? WithoutCredentials(ReadOnlySpan<char> parameters)
    {
        List<string>? kept = null;
        foreach (var range in parameters.Split('&'))
        {
            var segment = parameters[range];
            if (IsCredentialSegment(segment))
            {
                kept ??= [.. parameters[..range.Start.Value].ToString().Split('&', StringSplitOptions.RemoveEmptyEntries)];
            }
            else if (kept is not null && !segment.IsEmpty)
            {
                kept.Add(segment.ToString());
            }
        }
        return kept is null ? null : string.Join('&', kept);
    }

    private static bool IsCredentialSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty) return false;

        var equals = segment.IndexOf('=');
        var rawKey = (equals >= 0 ? segment[..equals] : segment).Trim();
        if (rawKey.IsEmpty) return false;

        if (!rawKey.Contains('%')) return CredentialKeys.Contains(rawKey);

        // 对百分号编码的键名解码复检，防止编码绕过凭据过滤。
        var decoded = Uri.UnescapeDataString(rawKey.ToString()).Trim();
        return CredentialKeys.Contains(decoded.AsSpan());
    }

    private static bool ContainsControlChar(ReadOnlySpan<char> text)
    {
        foreach (var ch in text)
        {
            if (char.IsControl(ch)) return true;
        }
        return false;
    }
}

internal sealed record McpHomeWallpapers(string? StaticImageUrl, string? DynamicVideoUrl);

internal sealed record McpHomeCarousel(string? DataVersion, McpCarouselBanner[] Banners);

internal sealed record McpCarouselBanner(string? Id, string? ImageUrl, string? JumpUrl, bool RequiresSignIn);

internal sealed record McpMediaSidebarItem(
    string? Media,
    string? DisplayType,
    string? JumpUrl,
    bool RequiresSignIn,
    McpSidebarPicture? Picture,
    McpSidebarLabel[]? Labels);

internal sealed record McpSidebarPicture(string? Url, string? Description);

internal sealed record McpSidebarLabel(
    string? Text,
    string? JumpUrl,
    string? PictureUrl,
    bool RequiresSignIn);

internal sealed record McpVersionHotspots(McpVersionHotspot? Static, McpVersionHotspot? Dynamic);

internal sealed record McpVersionHotspot(
    string? LogoUrl,
    string? ButtonUrl,
    string? ButtonHoverUrl,
    string? JumpUrl,
    bool RequiresSignIn);

internal sealed record McpAnnouncementTabSummary(string? TabId, string? Title, int ItemCount);

internal sealed record McpHomeLinks(string? SurveyUrl, string? PaymentUrl);

internal sealed record McpCatalogueArtwork(string? BackgroundUrl, string? CoverUrl);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpGameHomeContent))]
internal sealed partial class GameHomeMcpJsonContext : JsonSerializerContext;
