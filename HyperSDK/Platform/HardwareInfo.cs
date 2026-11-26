using System.Globalization;
using HyperSDK.Abstractions;

namespace HyperSDK.Platform;

public sealed class HardwareInfo(ITelemetry? telemetry = null) : IHardwareInfo
{

    public static IReadOnlyList<GraphicsDriver> GetGraphicsDrivers() => HardwareProbe.GraphicsDrivers();

    private const string GpuSeparator = " / ";

    private static readonly string[] ByteUnits = ["B", "KiB", "MiB", "GiB", "TiB"];

    private readonly ITelemetry? _telemetry = telemetry;
    private readonly Lock _gate = new();

    private Task<HardwareSnapshot>? _cached;

    public Task<HardwareSnapshot> GetAsync(CancellationToken cancellationToken = default)
    {
        var existing = Volatile.Read(ref _cached);
        if (existing is not null) return existing;

        lock (_gate)
        {
            return _cached ??= Task.Run(
                () =>
                {
                    var snapshot = Collect();
                    Report(snapshot);
                    return snapshot;
                },
                CancellationToken.None);
        }
    }

    public static HardwareSnapshot Collect()
    {
        var revision = Try(HardwareProbe.MicrocodeRevision);

        return new HardwareSnapshot
        {
            CpuName = Try(HardwareProbe.CpuName),
            BaseboardName = Try(HardwareProbe.BaseboardName),
            BiosVersion = Try(HardwareProbe.BiosVersion),
            BiosReleaseDate = Try(HardwareProbe.BiosReleaseDate),
            MicrocodeVersion = revision is null ? null : HardwareProbe.FormatRevision(revision.Value),
            TotalPhysicalMemory = Try(HardwareProbe.TotalPhysicalMemory, 0L),
            GpuName = JoinGpus(),
            OsVersion = Try(HardwareProbe.OsVersion),
        };
    }

    public static string Describe(HardwareSnapshot snapshot) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"cpu={Or(snapshot.CpuName)} board={Or(snapshot.BaseboardName)} bios={Or(snapshot.BiosVersion)} biosDate={Or(snapshot.BiosReleaseDate)} microcode={Or(snapshot.MicrocodeVersion)} ram={FormatBytes(snapshot.TotalPhysicalMemory)} gpu={Or(snapshot.GpuName)} os={Or(snapshot.OsVersion)}");

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "unknown";

        double value = bytes;
        var unit = 0;

        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {ByteUnits[unit]}");
    }

    private void Report(HardwareSnapshot snapshot) =>
        _telemetry?.Event(TelemetryEvents.DeviceInfoCollect, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cpu_name"] = Or(snapshot.CpuName),
            ["baseboard_name"] = Or(snapshot.BaseboardName),
            ["bios_version"] = Or(snapshot.BiosVersion),
            ["bios_release_date"] = Or(snapshot.BiosReleaseDate),
            ["microcode_ver"] = Or(snapshot.MicrocodeVersion),
            ["memory"] = FormatBytes(snapshot.TotalPhysicalMemory),
            ["gpu_name"] = Or(snapshot.GpuName),
            ["os_version"] = Or(snapshot.OsVersion),
        });

    private static string? JoinGpus()
    {
        var names = Try(HardwareProbe.GpuNames);
        if (names is null || names.Count == 0) return null;

        return names.Count == 1 ? names[0] : string.Join(GpuSeparator, names);
    }

    private static string Or(string? value) => string.IsNullOrEmpty(value) ? "unknown" : value;

    private static T? Try<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static T Try<T>(Func<T> read, T fallback) where T : struct
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private static uint? Try(Func<uint?> read)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return null;
        }
    }
}

public enum GraphicsVendor { Nvidia, Amd, Intel }

public sealed record GraphicsDriver(GraphicsVendor Vendor, string Name, string DeviceId, Version Version, DateOnly? ReleaseDate)
{
    public Version? NvidiaRelease => Vendor == GraphicsVendor.Nvidia ? ToNvidiaRelease(Version) : null;

    public static Version? ToNvidiaRelease(Version driver)
    {
        if (driver.Build < 0 || driver.Revision is < 0 or > 9999) return null;
        var number = (driver.Build % 10) * 10000 + driver.Revision;
        return new Version(number / 100, number % 100);
    }
}
