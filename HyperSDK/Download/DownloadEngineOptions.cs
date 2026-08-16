namespace HyperSDK.Download;

public enum ExistingFilePolicy
{

    SizeOnly,

    SizeAndHash,
}

public sealed class DownloadEngineOptions
{

    public int MaxConcurrentFiles { get; set; } = 20;

    public int MaxConnectionsPerServer { get; set; } = 2;

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public int MaxAttemptsPerFile { get; set; } = 3;

    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(10);

    public int MaxIoBufferBytes { get; set; } = 2 * 1024 * 1024;

    public long SpeedLimitBytesPerSecond { get; set; }

    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan SpeedWindow { get; set; } = TimeSpan.FromSeconds(5);

    public long FreeSpaceMarginBytes { get; set; } = 64L * 1024 * 1024;

    public ExistingFilePolicy ExistingFilePolicy { get; set; } = ExistingFilePolicy.SizeAndHash;

    public bool VerifyAfterDownload { get; set; } = true;

    public int MaxHashMismatchRetries { get; set; } = 1;

    public bool DeferPlacement { get; set; }

    public bool FlushToDiskOnStop { get; set; } = true;

    public bool PersistItemList { get; set; } = true;

    public string? UserAgent { get; set; }

    public Action<string>? Log { get; set; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrentFiles, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConnectionsPerServer, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttemptsPerFile, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxIoBufferBytes, 4096);
        ArgumentOutOfRangeException.ThrowIfNegative(SpeedLimitBytesPerSecond);
        ArgumentOutOfRangeException.ThrowIfNegative(FreeSpaceMarginBytes);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ProgressInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(SpeedWindow, TimeSpan.Zero);
    }

    internal DownloadEngineOptions Clone() => (DownloadEngineOptions)MemberwiseClone();
}
