using System.Text.Json.Serialization;

namespace HyperSDK.Samples;

[JsonConverter(typeof(JsonStringEnumConverter<SampleChannel>))]
public enum SampleChannel
{
    Unknown = 0,
    Official,
    Bilibili,
}

public sealed record SampleGameInfo
{
    public required string GameId { get; init; }
    public required string DisplayName { get; init; }
    public SampleChannel Channel { get; init; }
    public long PackageSizeBytes { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SampleFullPackage), "full")]
[JsonDerivedType(typeof(SampleDeltaPackage), "delta")]
public abstract record SamplePackage
{
    public required string Url { get; init; }
}

public sealed record SampleFullPackage : SamplePackage
{
    public long TotalBytes { get; init; }
}

public sealed record SampleDeltaPackage : SamplePackage
{
    public required string FromVersion { get; init; }
}

public sealed record SampleIpResponse
{
    public string? Ip { get; init; }
}
