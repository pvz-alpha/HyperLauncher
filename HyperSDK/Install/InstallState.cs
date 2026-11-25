using System.Text.Json.Serialization;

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
}
