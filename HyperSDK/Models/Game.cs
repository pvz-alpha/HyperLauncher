using System.Text.Json.Serialization;

namespace HyperSDK.Models;

public sealed record Game
{

    public string Uuid { get; init; } = "";

    public string? AppCode { get; init; }

    public string? GameName { get; init; }

    [JsonPropertyName("game_name_string")] public string? DisplayName { get; init; }

    public GameTheme? Theme { get; init; }

    [JsonPropertyName("game_state")] public GameState? State { get; init; }

    public DownloadState? DownloadState { get; init; }

    [JsonPropertyName("pre_download")] public bool? IsPreDownload { get; init; }

    [JsonPropertyName("show_404_page")] public bool? Show404Page { get; init; }

    public bool? IsGame { get; init; }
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
    public string Uuid { get; init; } = "";
    public MainButtonState State { get; init; }
    public string? TextNormal { get; init; }
    public string? TextHover { get; init; }
    public string? Tooltip { get; init; }

    public string? SubTip { get; init; }
}

public sealed record PreDownloadPresentation
{
    public string Uuid { get; init; } = "";
    public PreDownloadState State { get; init; }
    public string? TextNormal { get; init; }
    public string? Tooltip { get; init; }
}
