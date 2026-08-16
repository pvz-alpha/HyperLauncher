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

    [JsonPropertyName("biz_code")] public string? BizCode { get; init; }

    [JsonPropertyName("poll_interval")] public int? PollIntervalMinutes { get; init; }

    [JsonPropertyName("ark_kanban")] public ArkKanban? ArkKanban { get; init; }

    [JsonPropertyName("beyond_kanban")] public BeyondKanban? BeyondKanban { get; init; }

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
    [JsonPropertyName("current")] public int? Current { get; init; }
    [JsonPropertyName("max")] public int? Max { get; init; }

    [JsonPropertyName("complete_recovery_time")] public long? CompleteRecoveryTime { get; init; }

    [JsonIgnore]
    public DateTimeOffset? CompleteRecoveryAt => CompleteRecoveryTime is { } t and > 0
        ? DateTimeOffset.FromUnixTimeSeconds(t)
        : null;
}

public sealed record CurMax
{
    [JsonPropertyName("current")] public int? Current { get; init; }
    [JsonPropertyName("max")] public int? Max { get; init; }
}

public sealed record LevelPair
{
    [JsonPropertyName("cur")] public int? Current { get; init; }
    [JsonPropertyName("max_level")] public int? MaxLevel { get; init; }
}

public sealed record BeyondKanban
{
    [JsonPropertyName("uid")] public string? Uid { get; init; }
    [JsonPropertyName("role_id")] public string? RoleId { get; init; }
    [JsonPropertyName("nickname")] public string? Nickname { get; init; }
    [JsonPropertyName("ap")] public ApGauge? Ap { get; init; }

    [JsonPropertyName("level")] public LevelPair? Level { get; init; }

    [JsonPropertyName("bp_level")] public LevelPair? BattlePassLevel { get; init; }

    [JsonPropertyName("daily_task_info")] public DailyTaskInfo? DailyTask { get; init; }
    [JsonPropertyName("weekly_task_info")] public WeeklyTaskInfo? WeeklyTask { get; init; }
}

public sealed record DailyTaskInfo
{
    [JsonPropertyName("activity")] public int? Activity { get; init; }
    [JsonPropertyName("complete_count")] public int? CompleteCount { get; init; }
}

public sealed record WeeklyTaskInfo
{
    [JsonPropertyName("cur")] public int? Current { get; init; }
    [JsonPropertyName("max")] public int? Max { get; init; }
}

public sealed record ArkKanban
{
    [JsonPropertyName("uid")] public string? Uid { get; init; }
    [JsonPropertyName("role_id")] public string? RoleId { get; init; }
    [JsonPropertyName("nickname")] public string? Nickname { get; init; }

    [JsonPropertyName("level")] public int? Level { get; init; }

    [JsonPropertyName("ap")] public ApGauge? Ap { get; init; }
    [JsonPropertyName("task_info")] public ArkTaskInfo? TaskInfo { get; init; }
    [JsonPropertyName("extend_game_play_info")] public ArkExtendGamePlayInfo? ExtendGamePlayInfo { get; init; }
}

public sealed record ArkTaskInfo
{
    [JsonPropertyName("daily")] public CurMax? Daily { get; init; }
    [JsonPropertyName("weekly")] public CurMax? Weekly { get; init; }
}

public sealed record ArkExtendGamePlayInfo
{

    [JsonPropertyName("recruit")] public CurMax? Recruit { get; init; }

    [JsonPropertyName("campaign_info")] public CurMax? Campaign { get; init; }

    [JsonPropertyName("tower_info")] public CurMax? Tower { get; init; }

    [JsonPropertyName("main_stage_progress")] public string? MainStageProgress { get; init; }
}

public sealed record GetGameAccountListResponse
{

    [JsonPropertyName("GameAccounts")] public IReadOnlyList<GameAccount>? GameAccounts { get; init; }

    [JsonIgnore] public IReadOnlyList<GameAccount> GameAccountsOrEmpty => GameAccounts ?? [];
}

public sealed record GameAccount
{
    [JsonPropertyName("uid")] public string? Uid { get; init; }
    [JsonPropertyName("role_id")] public string? RoleId { get; init; }
    [JsonPropertyName("nickname")] public string? Nickname { get; init; }

    [JsonPropertyName("server_name")] public string? ServerName { get; init; }
}

public sealed record GetSurveyPotResponse
{

    [JsonPropertyName("updateTime")] public long? UpdateTime { get; init; }

    [JsonIgnore] public bool HasSurvey => UpdateTime is > 0;

    public bool IsNewerThan(long lastSeen) => UpdateTime is { } t && t > lastSeen;
}
