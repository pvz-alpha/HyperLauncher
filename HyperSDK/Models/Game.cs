using System.Text.Json.Serialization;

namespace HyperSDK.Models;

public sealed record Game
{
    /// <summary>跨渠道稳定的官方游戏标识。</summary>
    public string AppCode { get; init; } = "";

    /// <summary>服务端返回的渠道实例 UUID；与跨渠道 AppCode 不同。</summary>
    [JsonPropertyName("uuid")] public string? ChannelUuid { get; init; }

    public string? GameName { get; init; }

    [JsonPropertyName("game_name_string")] public string? DisplayName { get; init; }

    public GameTheme? Theme { get; init; }

    [JsonPropertyName("game_state")] public GameState? State { get; init; }

    public DownloadState? DownloadState { get; init; }

    [JsonPropertyName("pre_download")] public bool? IsPreDownload { get; init; }

    [JsonPropertyName("show_404_page")] public bool? Show404Page { get; init; }

    public bool? ServiceStopped { get; init; }

    public LauncherGameAccess? LauncherAccess { get; init; }

    public LauncherRegion AvailabilityPublisher { get; init; }

    public bool? IsGame { get; init; }
}

public enum LauncherGameAccess
{
    Released = 0,
    Bookable = 1,
    DownloadDisabled = 2,
}

public sealed record DownloadState
{
    public DownloadPhase Step { get; init; }

    public DownloadProgress? Progress { get; init; }

    public bool? FakeData { get; init; }
}

public sealed record DownloadProgress
{
    public long From { get; init; }
    public long To { get; init; }
    public long Value { get; init; }

    public double? Speed { get; init; }

    public double? RemainingTime { get; init; }

    [JsonIgnore]
    public double Ratio
    {
        get
        {
            var span = To - From;
            if (span <= 0) return 0;
            return Math.Clamp((double)Value / span, 0, 1);
        }
    }

    [JsonIgnore]
    public int Percent => (int)Math.Floor(Ratio * 100);
}

public sealed record MainButtonPresentation
{
    /// <summary>该按钮所属游戏的 AppCode。</summary>
    public string AppCode { get; init; } = "";
    public MainButtonState State { get; init; }
    public string? TextNormal { get; init; }
    public string? TextHover { get; init; }
    public string? Tooltip { get; init; }

    public string? SubTip { get; init; }
}

public sealed record PreDownloadPresentation
{
    /// <summary>该预下载按钮所属游戏的 AppCode。</summary>
    public string AppCode { get; init; } = "";
    public PreDownloadState State { get; init; }
    public string? TextNormal { get; init; }
    public string? Tooltip { get; init; }
}
