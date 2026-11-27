using System.Text.Json.Serialization;

namespace HyperSDK.Models;

public sealed record MicrocodeInfo
{
    public string? CpuName { get; init; }

    public string? BaseboardName { get; init; }

    [JsonPropertyName("microcode_ver")] public string? MicrocodeVersion { get; init; }

    public string? BiosReleaseDate { get; init; }

    public bool FirstCheck { get; init; }
}
