using HyperSDK.Models;

namespace HyperSDK.Api;

public sealed record LauncherApiOptions
{

    public static readonly Uri ChinaBaseAddress = new("https://launcher.hypergryph.com");

    public static readonly Uri GlobalBaseAddress = new("https://launcher.gryphline.com");

    public static readonly LauncherApiOptions Default = new();

    public Uri BaseAddress { get; init; } = ChinaBaseAddress;

    public LauncherRegion Region { get; init; } = LauncherRegion.China;

    public string Language { get; init; } = LanguageCodes.ChineseSimplified;

    public string? Channel { get; init; }

    public string? SubChannel { get; init; }

    public string DeviceId { get; init; } = "";

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public int MaxRetryAttempts { get; init; } = 2;

    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromSeconds(8);

    public TimeSpan CacheTimeToLive { get; init; } = ResponseCacheKeys.DefaultTimeToLive;

    public string? UserAgent { get; init; }

    public string EffectiveChannel => Channel ?? RegionDefaultChannel;

    public string EffectiveSubChannel => SubChannel ?? RegionDefaultChannel;

    private string RegionDefaultChannel => Region == LauncherRegion.Global ? "6" : "1";

    public static LauncherApiOptions ForRegion(LauncherRegion region) => new()
    {
        Region = region,
        BaseAddress = region == LauncherRegion.Global ? GlobalBaseAddress : ChinaBaseAddress,
        Language = region == LauncherRegion.Global ? LanguageCodes.English : LanguageCodes.ChineseSimplified,
    };

    public ProxyCommonRequest CommonRequest(string appCode)
    {
        ArgumentNullException.ThrowIfNull(appCode);

        return new ProxyCommonRequest
        {
            AppCode = appCode,
            Language = Language,
            Channel = EffectiveChannel,
            SubChannel = EffectiveSubChannel,
        };
    }

    internal void Validate()
    {
        if (!BaseAddress.IsAbsoluteUri)
            throw new ArgumentException("BaseAddress must be absolute.", nameof(BaseAddress));
        if (string.IsNullOrWhiteSpace(Language))
            throw new ArgumentException("Language must not be blank.", nameof(Language));
        if (RequestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RequestTimeout), RequestTimeout, "Must be positive.");
        if (MaxRetryAttempts < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxRetryAttempts), MaxRetryAttempts, "Must not be negative.");
        if (RetryBaseDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RetryBaseDelay), RetryBaseDelay, "Must not be negative.");
    }
}

public sealed record LauncherSession
{
    public required string Token { get; init; }

    public string? UserId { get; init; }

    public bool IsUsable => !string.IsNullOrEmpty(Token);

    public static LauncherSession? FromUserInfo(UserInfo? userInfo) =>
        string.IsNullOrEmpty(userInfo?.Token)
            ? null
            : new LauncherSession { Token = userInfo.Token, UserId = userInfo.UserId };
}
