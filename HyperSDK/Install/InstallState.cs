using System.Text.Json.Serialization;
using HyperSDK.Models;

namespace HyperSDK.Install;

[JsonConverter(typeof(JsonStringEnumConverter<InstallOperation>))]
public enum InstallOperation
{
    [JsonStringEnumMemberName("install")] Install,
    [JsonStringEnumMemberName("update")] Update,
    [JsonStringEnumMemberName("verify")] Verify,
    [JsonStringEnumMemberName("repair")] Repair,
    [JsonStringEnumMemberName("uninstall")] Uninstall,
}

[JsonConverter(typeof(JsonStringEnumConverter<InstallStatus>))]
public enum InstallStatus
{
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("cancelled")] Cancelled,

    [JsonStringEnumMemberName("rolled_back")] RolledBack,
}

public sealed record InstallStateDocument
{

    [JsonPropertyName("schema")] public int Schema { get; init; } = CurrentSchema;

    public const int CurrentSchema = 1;

    [JsonPropertyName("appcode")] public string? AppCode { get; init; }

    [JsonPropertyName("install_root")] public string? InstallRoot { get; init; }

    [JsonPropertyName("version")] public string? Version { get; init; }

    [JsonPropertyName("branch")] public string? Branch { get; init; }

    [JsonPropertyName("installed_at")] public DateTimeOffset? InstalledAt { get; init; }

    [JsonPropertyName("file_count")] public int FileCount { get; init; }

    [JsonPropertyName("total_size")] public long TotalSize { get; init; }

    [JsonPropertyName("pending")] public PendingOperation? Pending { get; init; }

    [JsonPropertyName("last_result")] public OperationOutcome? LastResult { get; init; }

    [JsonIgnore] public bool IsInstalled => Version is { Length: > 0 };

    [JsonIgnore] public bool WasInterrupted => Pending is not null;
}

public sealed record PendingOperation
{
    [JsonPropertyName("operation")] public InstallOperation Operation { get; init; }

    [JsonPropertyName("target_version")] public string? TargetVersion { get; init; }

    [JsonPropertyName("from_version")] public string? FromVersion { get; init; }

    [JsonPropertyName("phase")] public DownloadPhase Phase { get; init; }

    [JsonPropertyName("started_at")] public DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("process_id")] public int ProcessId { get; init; }

    [JsonPropertyName("staging_dir")] public string? StagingDirectory { get; init; }

    [JsonPropertyName("owns_root")] public bool OwnsRoot { get; init; }

    [JsonPropertyName("journalled")] public bool Journalled { get; init; }
}

public sealed record OperationOutcome
{
    [JsonPropertyName("operation")] public InstallOperation Operation { get; init; }
    [JsonPropertyName("status")] public InstallStatus Status { get; init; }
    [JsonPropertyName("at")] public DateTimeOffset At { get; init; }
    [JsonPropertyName("version")] public string? Version { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<JournalOp>))]
public enum JournalOp
{

    [JsonStringEnumMemberName("place")] Place,

    [JsonStringEnumMemberName("replace")] Replace,

    [JsonStringEnumMemberName("remove")] Remove,

    [JsonStringEnumMemberName("mkdir")] Mkdir,
}

public sealed record JournalRecord
{
    [JsonPropertyName("op")] public JournalOp Op { get; init; }

    [JsonPropertyName("path")] public string Path { get; init; } = "";

    [JsonPropertyName("backup")] public string? Backup { get; init; }
}
