using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

/// <summary>由游戏更新清单确认的渠道请求上下文。</summary>
public sealed record GameChannel
{
    public required string Id { get; init; }

    public required string Channel { get; init; }

    public required string SubChannel { get; init; }

    public required string LauncherAppCode { get; init; }

    public string LauncherSubChannel { get; init; } = "1";

    public string? DisplayNameKey { get; init; }

    public static GameChannel Official { get; } = CreateKnown(
        "official", "1", "1", "abYeZZ16BPluCFyT", "gamesetting.channel.official");

    public static GameChannel Bilibili { get; } = CreateKnown(
        "bilibili", "2", "2", "Ae1Pa3Oi2PRHpLAP", "gamesetting.channel.bilibili");

    private static IReadOnlyList<GameChannel> Known => [Official, Bilibili];

    public static IReadOnlyList<GameChannel> Supported => Known;

    public static GameChannel? Find(string? channel, string? subChannel) =>
        string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(subChannel)
            ? null
            : Known.FirstOrDefault(candidate =>
                string.Equals(candidate.Channel, channel.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.SubChannel, subChannel.Trim(), StringComparison.OrdinalIgnoreCase));

    public static GameChannel Create(
        string channel,
        string subChannel,
        string launcherAppCode,
        string? launcherSubChannel = null) =>
        CreateValue(channel, subChannel, launcherAppCode, launcherSubChannel);

    public static GameChannel CreateDetected(string? channel, string? subChannel) =>
        Find(channel, subChannel) ?? CreateValue(
            channel ?? "", subChannel ?? "", Official.LauncherAppCode,
            Official.LauncherSubChannel);

    public override string ToString() => Id;

    private static GameChannel CreateKnown(
        string id,
        string channel,
        string subChannel,
        string launcherAppCode,
        string displayNameKey) => new()
    {
        Id = id,
        Channel = channel,
        SubChannel = subChannel,
        LauncherAppCode = launcherAppCode,
        LauncherSubChannel = subChannel,
        DisplayNameKey = displayNameKey,
    };

    private static GameChannel CreateValue(
        string channel,
        string subChannel,
        string launcherAppCode,
        string? launcherSubChannel)
    {
        var normalChannel = channel.Trim();
        var normalSubChannel = subChannel.Trim();
        var known = Find(normalChannel, normalSubChannel);
        if (known is not null && string.Equals(
                known.LauncherAppCode, launcherAppCode, StringComparison.OrdinalIgnoreCase))
            return known;

        return new GameChannel
        {
            Id = $"channel:{normalChannel}/sub:{normalSubChannel}/launcher:{launcherAppCode.Trim()}",
            Channel = normalChannel,
            SubChannel = normalSubChannel,
            LauncherAppCode = launcherAppCode.Trim(),
            LauncherSubChannel = string.IsNullOrWhiteSpace(launcherSubChannel)
                ? Official.LauncherSubChannel
                : launcherSubChannel.Trim(),
        };
    }
}

public sealed record ChannelSwitchPlan
{
    public required string AppCode { get; init; }

    public required string InstallRoot { get; init; }

    public required GameChannel Current { get; init; }

    public required GameChannel Target { get; init; }

    public required GameVersionInfo CurrentVersion { get; init; }

    public required GameVersionInfo TargetVersion { get; init; }

    public required GameManifest CurrentManifest { get; init; }

    public required GameManifest TargetManifest { get; init; }

    public required Install.UpdatePlan Update { get; init; }

    public IReadOnlyList<ChannelSwitchDifference> Differences { get; init; } = [];

    public bool IsNoOp => Update.IsNoOp;
}

/// <summary>渠道清单之间的单文件差异，不包含未变化的文件。</summary>
public sealed record ChannelSwitchDifference
{
    public required string Path { get; init; }

    public required FileAction Action { get; init; }

    public required string Reason { get; init; }

    public long Size { get; init; }

    public long TransferSize { get; init; }

    public long? CurrentSize { get; init; }

    public string? CurrentMd5 { get; init; }

    public string? TargetMd5 { get; init; }
}

public enum ChannelSwitchStage
{
    Detecting,
    Verifying,
    Downloading,
    Replacing,
    Paused,
}

public sealed record ChannelSwitchProgress
{
    public required string AppCode { get; init; }

    public required ChannelSwitchStage Stage { get; init; }

    public required DownloadState State { get; init; }
}

public sealed class ChannelSwitchException : InstallException
{
    public ChannelSwitchException(string message) : base(message) { }

    public ChannelSwitchException(string message, Exception innerException)
        : base(message, innerException) { }
}
