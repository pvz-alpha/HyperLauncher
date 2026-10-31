namespace HyperSDK.Api;

public sealed record LauncherImageSet
{
    public static readonly LauncherImageSet Empty = new();

    public Uri? Background { get; init; }

    public Uri? BackgroundVideo { get; init; }

    public Uri? HeroArt { get; init; }

    public Uri? HeroButton { get; init; }

    public Uri? HeroButtonHover { get; init; }

    public Uri? VideoHeroArt { get; init; }

    public Uri? VideoHeroButton { get; init; }

    public Uri? VideoHeroButtonHover { get; init; }

    public Uri? GameBackground { get; init; }

    public Uri? GameCover { get; init; }

    public IReadOnlyList<Uri> Banners { get; init; } = [];

    public IReadOnlyList<Uri> SidebarPictures { get; init; } = [];

    public IReadOnlyList<Uri> VisibleBanners => Banners.Count <= MaxVisibleBanners
        ? Banners
        : [.. Banners.Take(MaxVisibleBanners)];

    public IReadOnlyList<Uri> PreloadOrder
    {
        get
        {
            var ordered = new List<Uri>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Add(Uri? uri)
            {
                if (uri is not null && seen.Add(uri.AbsoluteUri)) ordered.Add(uri);
            }

            Add(Background);
            Add(HeroArt);
            Add(HeroButton);
            Add(HeroButtonHover);
            foreach (var banner in VisibleBanners) Add(banner);
            Add(GameBackground);
            Add(GameCover);
            foreach (var picture in SidebarPictures) Add(picture);

            return ordered;
        }
    }

    public const int MaxVisibleBanners = 8;

    public static LauncherImageSet From(MainContent? content)
    {
        if (content is null) return Empty;

        var single = content.SingleEnt?.SingleEnt;
        var videoSingle = content.SingleEnt?.VideoSingleEnt;
        var background = content.MainBackgroundImage?.MainBackgroundImage;

        return new LauncherImageSet
        {
            Background = ToUri(background?.Url),
            BackgroundVideo = ToUri(background?.VideoUrl),
            HeroArt = ToUri(single?.VersionUrl),
            HeroButton = ToUri(single?.ButtonUrl),
            HeroButtonHover = ToUri(single?.ButtonHoverUrl),
            VideoHeroArt = ToUri(videoSingle?.VersionUrl),
            VideoHeroButton = ToUri(videoSingle?.ButtonUrl),
            VideoHeroButtonHover = ToUri(videoSingle?.ButtonHoverUrl),
            GameBackground = ToUri(content.GameImage?.Background),
            GameCover = ToUri(content.GameImage?.Cover),
            Banners = Collect(content.Banners, banner => banner.Url),
            SidebarPictures = CollectSidebar(content.Sidebars),
        };
    }

    public static Uri? ToUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return null;

        return uri.Scheme is "http" or "https" ? uri : null;
    }

    private static IReadOnlyList<Uri> Collect<T>(IReadOnlyList<T> items, Func<T, string?> selector)
    {
        if (items.Count == 0) return [];

        var uris = new List<Uri>(items.Count);
        foreach (var item in items)
        {
            if (ToUri(selector(item)) is { } uri) uris.Add(uri);
        }

        return uris;
    }

    private static IReadOnlyList<Uri> CollectSidebar(IReadOnlyList<SidebarItem> items)
    {
        if (items.Count == 0) return [];

        var uris = new List<Uri>();
        foreach (var item in items)
        {
            if (ToUri(item.Pic?.Url) is { } picture) uris.Add(picture);
            foreach (var label in item.SidebarLabelsOrEmpty)
            {
                if (ToUri(label.PicUrl) is { } thumbnail) uris.Add(thumbnail);
            }
        }

        return uris;
    }
}
