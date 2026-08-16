using System.Globalization;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Platform.Interop;

namespace HyperSDK.Platform;

public sealed class MicrocodeService : IMicrocodeService
{

    public const uint FixedRevision = 0x12B;

    private static readonly uint[] CoveredModels = [0xB7, 0xBF];

    private const string MarkerFileName = "microcode-notice.marker";

    private readonly ITelemetry? _telemetry;
    private readonly string? _markerPath;

    private Task<MicrocodeInfo?>? _cached;

    public MicrocodeService(BootstrapContext? context = null, ITelemetry? telemetry = null)
    {
        _telemetry = telemetry;
        _markerPath = BuildMarkerPath(context);
    }

    public Uri AdvisoryUri { get; } = new(
        "https://community.intel.com/t5/Mobile-and-Desktop-Processors/" +
        "July-2024-Update-on-Instability-Reports-on-Intel-Core-13th-and/m-p/1617113#M74792");

    public Task<MicrocodeInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        var existing = Volatile.Read(ref _cached);
        if (existing is not null) return existing;

        Task<MicrocodeInfo?> fresh;
        try
        {
            fresh = Task.FromResult(Check());
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Warning, "Microcode check failed; treating as unaffected.", ex);
            fresh = Task.FromResult<MicrocodeInfo?>(null);
        }

        return Interlocked.CompareExchange(ref _cached, fresh, null) ?? fresh;
    }

    public static string Describe()
    {
        try
        {
            if (!CpuId.IsSupported) return "cpuid unavailable";

            var vendor = CpuId.Vendor() ?? "?";
            var signature = CpuId.Signature();
            if (signature is null) return $"vendor={vendor} signature=?";

            var (family, model, stepping) = CpuId.Decode(signature.Value);
            var covered = IsIntel(vendor) && IsCoveredModel(family, model);
            var revision = covered ? HardwareProbe.MicrocodeRevision() : null;
            var affected = covered && (revision is null || revision < FixedRevision);

            return string.Create(
                CultureInfo.InvariantCulture,
                $"vendor={vendor} signature=0x{signature.Value:X8} family={family} model=0x{model:X2} stepping={stepping} covered={covered} revision={(revision is null ? "?" : HardwareProbe.FormatRevision(revision.Value))} fixed={HardwareProbe.FormatRevision(FixedRevision)} affected={affected}");
        }
        catch (Exception ex)
        {
            return "probe failed: " + ex.GetType().Name;
        }
    }

    private MicrocodeInfo? Check()
    {
        if (!CpuId.IsSupported) return null;
        if (!IsIntel(CpuId.Vendor())) return null;

        var signature = CpuId.Signature();
        if (signature is null) return null;

        var (family, model, _) = CpuId.Decode(signature.Value);
        if (!IsCoveredModel(family, model)) return null;

        var revision = HardwareProbe.MicrocodeRevision();

        if (revision is >= FixedRevision)
        {
            _telemetry?.Event(TelemetryEvents.MicrocodeVersionDetect, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["detect_info"] = Describe(),
                ["result"] = "patched",
            });
            return null;
        }

        var first = MarkAndReportFirstCheck();

        var info = new MicrocodeInfo
        {
            CpuName = HardwareProbe.CpuName(),
            BaseboardName = HardwareProbe.BaseboardName(),
            MicrocodeVersion = revision is null ? null : HardwareProbe.FormatRevision(revision.Value),
            BiosReleaseDate = HardwareProbe.BiosReleaseDate(),
            FirstCheck = first,
        };

        _telemetry?.Event(TelemetryEvents.MicrocodeVersionDetect, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["detect_info"] = Describe(),
            ["result"] = revision is null ? "unknown_revision" : "below_fixed",
            ["first_check"] = first ? "true" : "false",
        });

        return info;
    }

    private static bool IsIntel(string? vendor) =>
        string.Equals(vendor, CpuId.IntelVendor, StringComparison.Ordinal);

    private static bool IsCoveredModel(uint family, uint model) =>
        family == 6 && Array.IndexOf(CoveredModels, model) >= 0;

    private bool MarkAndReportFirstCheck()
    {
        if (_markerPath is null) return true;

        try
        {
            if (File.Exists(_markerPath)) return false;

            var directory = Path.GetDirectoryName(_markerPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            File.WriteAllText(_markerPath, DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            return true;
        }
        catch (Exception)
        {

            return true;
        }
    }

    private static string? BuildMarkerPath(BootstrapContext? context)
    {
        try
        {
            var root = context is null || string.IsNullOrWhiteSpace(context.DataDirectory)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "HyperLauncher")
                : context.DataDirectory;

            return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, MarkerFileName);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
