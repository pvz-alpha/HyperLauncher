using System.Text.Json.Serialization;

namespace HyperSDK.Models;

public sealed record Game
{

    [JsonPropertyName("uuid")] public string Uuid { get; init; } = "";

    [JsonPropertyName("app_code")] public string? AppCode { get; init; }

    [JsonPropertyName("game_name")] public string? GameName { get; init; }

    [JsonPropertyName("game_name_string")] public string? DisplayName { get; init; }

    [JsonPropertyName("theme")] public GameTheme? Theme { get; init; }

    [JsonPropertyName("game_state")] public GameState? State { get; init; }

    [JsonPropertyName("download_state")] public DownloadState? DownloadState { get; init; }

    [JsonPropertyName("pre_download")] public bool? IsPreDownload { get; init; }

    [JsonPropertyName("show_404_page")] public bool? Show404Page { get; init; }

    [JsonPropertyName("is_game")] public bool? IsGame { get; init; }
}

public sealed record DownloadState
{
    [JsonPropertyName("step")] public DownloadPhase Step { get; init; }

    [JsonPropertyName("progress")] public DownloadProgress? Progress { get; init; }

    [JsonPropertyName("fake_data")] public bool? FakeData { get; init; }
}

public sealed record DownloadProgress
{
    [JsonPropertyName("from")] public long From { get; init; }
    [JsonPropertyName("to")] public long To { get; init; }
    [JsonPropertyName("value")] public long Value { get; init; }

    [JsonPropertyName("speed")] public double? Speed { get; init; }

    [JsonPropertyName("remaining_time")] public double? RemainingTime { get; init; }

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
    [JsonPropertyName("uuid")] public string Uuid { get; init; } = "";
    [JsonPropertyName("state")] public MainButtonState State { get; init; }
    [JsonPropertyName("text_normal")] public string? TextNormal { get; init; }
    [JsonPropertyName("text_hover")] public string? TextHover { get; init; }
    [JsonPropertyName("tooltip")] public string? Tooltip { get; init; }

    [JsonPropertyName("sub_tip")] public string? SubTip { get; init; }
}

public sealed record PreDownloadPresentation
{
    [JsonPropertyName("uuid")] public string Uuid { get; init; } = "";
    [JsonPropertyName("state")] public PreDownloadState State { get; init; }
    [JsonPropertyName("text_normal")] public string? TextNormal { get; init; }
    [JsonPropertyName("tooltip")] public string? Tooltip { get; init; }
}
