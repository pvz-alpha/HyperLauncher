using System.Text.Json.Serialization;

namespace HyperSDK.Api;

public sealed record GetKanbanRequest
{
    public required string GameAppCode { get; init; }

    public string? Uid { get; init; }

    public string? RoleId { get; init; }
}

public sealed record GetKanbanResponse
{

    public string? BizCode { get; init; }

    [JsonPropertyName("poll_interval")] public int? PollIntervalMinutes { get; init; }

    public ArkKanban? ArkKanban { get; init; }

    public BeyondKanban? BeyondKanban { get; init; }

    [JsonIgnore]
    public TimeSpan PollInterval =>
        TimeSpan.FromMinutes(PollIntervalMinutes is > 0 ? PollIntervalMinutes.Value : 5);

    [JsonIgnore]
    public bool HasDashboard => ArkKanban is not null || BeyondKanban is not null;
}

public static class KanbanBizCodes
{
    public const string Unknown = "unknown";
    public const string Arknights = "arknights_kanban";
    public const string Beyond = "beyond_kanban";
}

public sealed record ApGauge
{
    public int? Current { get; init; }
    public int? Max { get; init; }

    public long? CompleteRecoveryTime { get; init; }

    [JsonIgnore]
    public DateTimeOffset? CompleteRecoveryAt => CompleteRecoveryTime is { } t and > 0
        ? DateTimeOffset.FromUnixTimeSeconds(t)
        : null;
}

public sealed record CurMax
{
    public int? Current { get; init; }
    public int? Max { get; init; }
}

public sealed record LevelPair
{
    [JsonPropertyName("cur")] public int? Current { get; init; }
    public int? MaxLevel { get; init; }
}

public sealed record BeyondKanban
{
    public string? Uid { get; init; }
    public string? RoleId { get; init; }
    public string? Nickname { get; init; }
    public ApGauge? Ap { get; init; }

    public LevelPair? Level { get; init; }

    [JsonPropertyName("bp_level")] public LevelPair? BattlePassLevel { get; init; }

    [JsonPropertyName("daily_task_info")] public DailyTaskInfo? DailyTask { get; init; }
    [JsonPropertyName("weekly_task_info")] public WeeklyTaskInfo? WeeklyTask { get; init; }
}

public sealed record DailyTaskInfo
{
    public int? Activity { get; init; }
    public int? CompleteCount { get; init; }
}

public sealed record WeeklyTaskInfo
{
    [JsonPropertyName("cur")] public int? Current { get; init; }
    public int? Max { get; init; }
}

public sealed record ArkKanban
{
    public string? Uid { get; init; }
    public string? RoleId { get; init; }
    public string? Nickname { get; init; }

    public int? Level { get; init; }

    public ApGauge? Ap { get; init; }
    public ArkTaskInfo? TaskInfo { get; init; }
    public ArkExtendGamePlayInfo? ExtendGamePlayInfo { get; init; }
}

public sealed record ArkTaskInfo
{
    public CurMax? Daily { get; init; }
    public CurMax? Weekly { get; init; }
}

public sealed record ArkExtendGamePlayInfo
{

    public CurMax? Recruit { get; init; }

    [JsonPropertyName("campaign_info")] public CurMax? Campaign { get; init; }

    [JsonPropertyName("tower_info")] public CurMax? Tower { get; init; }

    public string? MainStageProgress { get; init; }
}

public sealed record GamePurchaseStatus
{
    [JsonPropertyName("game_type")] public int? GameType { get; init; }
    [JsonPropertyName("is_paid")] public bool? IsPaid { get; init; }
}

public sealed record GetGameAccountListResponse
{

    [JsonPropertyName("GameAccounts")] public IReadOnlyList<GameAccount>? GameAccounts { get; init; }

    [JsonIgnore] public IReadOnlyList<GameAccount> GameAccountsOrEmpty => GameAccounts ?? [];
}

public sealed record GameAccount
{
    public string? Uid { get; init; }
    public string? RoleId { get; init; }
    public string? Nickname { get; init; }

    public string? ServerName { get; init; }
}

public sealed record GetSurveyPotResponse
{

    [JsonPropertyName("updateTime")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? UpdateTime { get; init; }

    [JsonIgnore] public bool HasSurvey => UpdateTime is > 0;

    public bool IsNewerThan(long lastSeen) => UpdateTime is { } t && t > lastSeen;
}
