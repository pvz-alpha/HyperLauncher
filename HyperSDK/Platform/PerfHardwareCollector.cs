using System.Runtime.InteropServices;
using HyperSDK.Abstractions;
using HyperSDK.Platform.Interop;

namespace HyperSDK.Platform;

/// <summary>
/// 单进程内置硬件采集（对照官方 GamesPerf.exe 的 CPerfCPUMgr / CPerfGPUMgr / CPerfMemMgr 逻辑）。
/// 使用 DXGI 1.6 COM vtable 枚举硬件 GPU、过滤虚拟/软件适配器、识别独显与默认/高性能首选卡，
/// 无任何额外进程且完全兼容 Native AOT。
/// </summary>
public static partial class PerfHardwareCollector
{
    private const uint VendorIdMicrosoft = 0x1414; // 5140
    private const uint VendorIdNvidia = 0x10DE;
    private const uint VendorIdAmd = 0x1002;
    private const uint VendorIdIntel = 0x8086;

    // 对应 GamesPerf.exe 0x1400E5700 的 0xF424000 (256,000,000 bytes) 独显显存阈值
    private const ulong DiscreteDedicatedMemoryThresholdBytes = 0xF424000UL;
    private const uint DxgiAdapterFlagSoftware = 2u;
    private const uint DxgiGpuPreferenceUnspecified = 0u;
    private const uint DxgiGpuPreferenceHighPerformance = 2u;

    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidDxgiFactory6 = new("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
    private static readonly Guid IidDxgiAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");

    // 对应 GamesPerf.exe 0x1400E5060 (IsVirtualAdapter) 全部 8 项虚拟适配器关键字
    private static readonly string[] VirtualAdapterKeywords =
    [
        "BASIC RENDER",
        "BASIC DISPLAY",
        "REMOTE DISPLAY ADAPTER",
        "HYPER-V",
        "VIRTUAL DISPLAY",
        "INDIRECT DISPLAY",
        "IDDDRIVER",
        "ORAY",
    ];

    public static PerfHardwareProfile Collect()
    {
        var cpuName = TryRead(HardwareProbe.CpuName) ?? "";
        var cpuClockMhz = TryRead(ReadCpuClockMhz, 0u);
        var totalMemoryMb = TryRead(static () => (ulong)Math.Max(0L, HardwareProbe.TotalPhysicalMemory()) / (1024UL * 1024UL), 0UL);
        var gpus = TryRead(EnumerateGpus, []);

        return new PerfHardwareProfile
        {
            CpuName = cpuName,
            CpuClockMhz = cpuClockMhz,
            Gpus = gpus,
            TotalMemoryMb = totalMemoryMb,
        };
    }

    /// <summary>
    /// 按官方 Games.exe 0x14041D1A0 的精确优先级从 GPU 列表选取用于降级判定的目标显卡名称：
    /// 1. Default &amp;&amp; Discrete -> 2. Default -> 3. Discrete -> 4. 首张卡。
    /// </summary>
    public static string SelectTargetGpuName(IReadOnlyList<PerfGpuAdapter>? gpus)
    {
        if (gpus is null || gpus.Count == 0) return "";

        foreach (var gpu in gpus)
        {
            if (gpu.IsDefault && gpu.IsDiscrete) return gpu.Name;
        }

        foreach (var gpu in gpus)
        {
            if (gpu.IsDefault) return gpu.Name;
        }

        foreach (var gpu in gpus)
        {
            if (gpu.IsDiscrete) return gpu.Name;
        }

        return gpus[0].Name;
    }

    /// <summary>对照 GamesPerf.exe 0x1400E5060 判断是否为虚拟/软件显示适配器。</summary>
    public static bool IsVirtualAdapter(string? name, uint vendorId = 0, bool isSoftwareFlag = false)
    {
        if (isSoftwareFlag || vendorId == VendorIdMicrosoft) return true;
        if (string.IsNullOrWhiteSpace(name)) return false;

        var upper = name.ToUpperInvariant();
        foreach (var keyword in VirtualAdapterKeywords)
        {
            if (upper.Contains(keyword, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>对照 GamesPerf.exe 0x1400E5700 判断是否为独立显卡。</summary>
    public static bool IsDiscreteAdapter(string? name, uint vendorId, ulong dedicatedVideoMemoryBytes, bool isVirtual = false)
    {
        if (isVirtual) return false;
        var upper = (name ?? "").ToUpperInvariant();

        switch (vendorId)
        {
            case VendorIdNvidia:
                return true;

            case VendorIdIntel:
            {
                if (upper.Contains("ARC", StringComparison.Ordinal)) return true;
                var isIntegratedIntel = upper.Contains("UHD", StringComparison.Ordinal) ||
                                        upper.Contains("IRIS", StringComparison.Ordinal) ||
                                        upper.Contains("HD GRAPHICS", StringComparison.Ordinal);
                return dedicatedVideoMemoryBytes >= DiscreteDedicatedMemoryThresholdBytes && !isIntegratedIntel;
            }

            case VendorIdAmd:
            {
                var isApuRadeon = (upper.Contains("RADEON GRAPHICS", StringComparison.Ordinal) ||
                                   upper.Contains("RADEON(TM) GRAPHICS", StringComparison.Ordinal)) &&
                                  !upper.Contains("RX", StringComparison.Ordinal);
                if (isApuRadeon) return false;

                var hasDiscreteBrand = upper.Contains("RX", StringComparison.Ordinal) ||
                                       upper.Contains("RADEON PRO", StringComparison.Ordinal) ||
                                       upper.Contains("FIREPRO", StringComparison.Ordinal) ||
                                       upper.Contains("INSTINCT", StringComparison.Ordinal);
                return hasDiscreteBrand || dedicatedVideoMemoryBytes >= DiscreteDedicatedMemoryThresholdBytes;
            }

            default:
                return dedicatedVideoMemoryBytes >= DiscreteDedicatedMemoryThresholdBytes;
        }
    }

    /// <summary>对照 GamesPerf.exe DedupeSameCard (0x1400E1AA0) 与 EnsureDefault (0x1400E21F0)。</summary>
    internal static IReadOnlyList<PerfGpuAdapter> FinalizeAdapters(IEnumerable<PerfGpuAdapter> raw)
    {
        var list = new List<PerfGpuAdapter>();
        foreach (var candidate in raw)
        {
            if (string.IsNullOrWhiteSpace(candidate.Name)) continue;

            var merged = false;
            for (var i = 0; i < list.Count; i++)
            {
                var existing = list[i];
                var samePci = candidate.VendorId != 0 &&
                              candidate.VendorId == existing.VendorId &&
                              candidate.DeviceId == existing.DeviceId;
                var sameName = string.Equals(candidate.Name, existing.Name, StringComparison.OrdinalIgnoreCase);
                if (!samePci || !sameName) continue;

                // 与 0x1400E1AA0 对齐：Default 优先，其次 DedicatedVideoMemory 较大者保留
                var replace = (candidate.IsDefault && !existing.IsDefault) ||
                              candidate.DedicatedVideoMemoryBytes > existing.DedicatedVideoMemoryBytes;
                if (replace)
                {
                    list[i] = candidate with
                    {
                        IsDefault = candidate.IsDefault || existing.IsDefault,
                        IsPrimaryDisplay = candidate.IsPrimaryDisplay || existing.IsPrimaryDisplay,
                        IsHighPerformance = candidate.IsHighPerformance || existing.IsHighPerformance,
                    };
                }
                else
                {
                    list[i] = existing with
                    {
                        IsDefault = existing.IsDefault || candidate.IsDefault,
                        IsPrimaryDisplay = existing.IsPrimaryDisplay || candidate.IsPrimaryDisplay,
                        IsHighPerformance = existing.IsHighPerformance || candidate.IsHighPerformance,
                    };
                }

                merged = true;
                break;
            }

            if (!merged) list.Add(candidate);
        }

        if (list.Count == 0) return list;

        // 对应 0x1400E21F0 EnsureDefault：没有 default 时回退到 primary display，再回退到首张卡
        if (!list.Any(static gpu => gpu.IsDefault))
        {
            var primaryIndex = list.FindIndex(static gpu => gpu.IsPrimaryDisplay);
            var targetIndex = primaryIndex >= 0 ? primaryIndex : 0;
            list[targetIndex] = list[targetIndex] with { IsDefault = true };
        }

        return list;
    }

    private static uint ReadCpuClockMhz()
    {
        using var key = RegKey.LocalMachine(HardwareProbe.CpuKeyPath);
        return key?.GetUInt32("~MHz") ?? 0u;
    }

    private static IReadOnlyList<PerfGpuAdapter> EnumerateGpus()
    {
        var dxgiAdapters = EnumerateByDxgi();
        if (dxgiAdapters.Count > 0) return FinalizeAdapters(dxgiAdapters);

        // DXGI 不可用时回退到注册表/GDI 探测
        var drivers = HardwareProbe.GraphicsDrivers();
        if (drivers.Count > 0)
        {
            var fallback = new List<PerfGpuAdapter>(drivers.Count);
            foreach (var driver in drivers)
            {
                var vendorId = driver.Vendor switch
                {
                    GraphicsVendor.Nvidia => VendorIdNvidia,
                    GraphicsVendor.Amd => VendorIdAmd,
                    GraphicsVendor.Intel => VendorIdIntel,
                    _ => 0u,
                };
                if (IsVirtualAdapter(driver.Name, vendorId)) continue;
                fallback.Add(new PerfGpuAdapter
                {
                    Name = driver.Name.Trim(),
                    VendorId = vendorId,
                    IsDiscrete = IsDiscreteAdapter(driver.Name, vendorId, 0),
                });
            }

            if (fallback.Count > 0) return FinalizeAdapters(fallback);
        }

        var names = HardwareProbe.GpuNames();
        var basic = new List<PerfGpuAdapter>(names.Count);
        foreach (var name in names)
        {
            if (IsVirtualAdapter(name)) continue;
            basic.Add(new PerfGpuAdapter { Name = name });
        }

        return FinalizeAdapters(basic);
    }

    private static unsafe List<PerfGpuAdapter> EnumerateByDxgi()
    {
        var results = new List<PerfGpuAdapter>(4);
        var iidFactory1 = IidDxgiFactory1;
        nint factory1 = 0;

        if (CreateDXGIFactory1(&iidFactory1, &factory1) < 0 || factory1 == 0) return results;

        nint factory6 = 0;
        try
        {
            var iidFactory6 = IidDxgiFactory6;
            _ = QueryInterface(factory1, &iidFactory6, &factory6);

            var defaultLuid = factory6 != 0 ? TryGetPreferredAdapterLuid(factory6, DxgiGpuPreferenceUnspecified) : null;
            var highPerfLuid = factory6 != 0 ? TryGetPreferredAdapterLuid(factory6, DxgiGpuPreferenceHighPerformance) : null;

            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)GetVtableSlot(factory1, 12);
            for (uint index = 0; index < 32; index++)
            {
                nint adapter = 0;
                var hr = enumAdapters1(factory1, index, &adapter);
                if (hr < 0 || adapter == 0) break;

                try
                {
                    DxgiAdapterDesc1 desc = default;
                    var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)GetVtableSlot(adapter, 10);
                    if (getDesc1(adapter, &desc) < 0) continue;

                    var name = Marshal.PtrToStringUni((nint)desc.Description)?.Trim() ?? "";
                    var isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0;
                    if (IsVirtualAdapter(name, desc.VendorId, isSoftware)) continue;

                    var luid = new AdapterLuid(desc.AdapterLuidLow, desc.AdapterLuidHigh);
                    var isPrimaryDisplay = HasPrimaryDisplayOutput(adapter);
                    var dedicated = (ulong)desc.DedicatedVideoMemory;
                    var shared = (ulong)desc.SharedSystemMemory;

                    results.Add(new PerfGpuAdapter
                    {
                        Name = name,
                        VendorId = desc.VendorId,
                        DeviceId = desc.DeviceId,
                        DedicatedVideoMemoryBytes = dedicated,
                        SharedSystemMemoryBytes = shared,
                        IsDiscrete = IsDiscreteAdapter(name, desc.VendorId, dedicated),
                        IsDefault = defaultLuid == luid,
                        IsPrimaryDisplay = isPrimaryDisplay,
                        IsHighPerformance = highPerfLuid == luid,
                    });
                }
                finally
                {
                    Release(adapter);
                }
            }
        }
        finally
        {
            if (factory6 != 0) Release(factory6);
            Release(factory1);
        }

        return results;
    }

    private static unsafe AdapterLuid? TryGetPreferredAdapterLuid(nint factory6, uint preference)
    {
        var iidAdapter1 = IidDxgiAdapter1;
        nint adapter = 0;
        // IDXGIFactory6::EnumAdapterByGpuPreference 位于 vtable slot 29 (offset 232)
        var enumByPref = (delegate* unmanaged[Stdcall]<nint, uint, uint, Guid*, nint*, int>)GetVtableSlot(factory6, 29);
        if (enumByPref(factory6, 0, preference, &iidAdapter1, &adapter) < 0 || adapter == 0) return null;

        try
        {
            DxgiAdapterDesc1 desc = default;
            var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)GetVtableSlot(adapter, 10);
            return getDesc1(adapter, &desc) >= 0 ? new AdapterLuid(desc.AdapterLuidLow, desc.AdapterLuidHigh) : null;
        }
        finally
        {
            Release(adapter);
        }
    }

    private static unsafe bool HasPrimaryDisplayOutput(nint adapter)
    {
        // IDXGIAdapter::EnumOutputs 位于 vtable slot 7
        var enumOutputs = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)GetVtableSlot(adapter, 7);
        for (uint index = 0; index < 16; index++)
        {
            nint output = 0;
            if (enumOutputs(adapter, index, &output) < 0 || output == 0) break;
            try
            {
                DxgiOutputDesc desc = default;
                // IDXGIOutput::GetDesc 位于 vtable slot 7
                var getDesc = (delegate* unmanaged[Stdcall]<nint, DxgiOutputDesc*, int>)GetVtableSlot(output, 7);
                if (getDesc(output, &desc) >= 0 &&
                    desc.AttachedToDesktop != 0 &&
                    desc.Left == 0 &&
                    desc.Top == 0)
                {
                    return true;
                }
            }
            finally
            {
                Release(output);
            }
        }

        return false;
    }

    private static unsafe nint GetVtableSlot(nint comObject, int slot) =>
        (*(nint**)comObject)[slot];

    private static unsafe int QueryInterface(nint comObject, Guid* riid, nint* ppvObject)
    {
        var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)GetVtableSlot(comObject, 0);
        return qi(comObject, riid, ppvObject);
    }

    private static unsafe void Release(nint comObject)
    {
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)GetVtableSlot(comObject, 2);
        release(comObject);
    }

    private static T TryRead<T>(Func<T> read, T fallback = default!)
    {
        try { return read(); }
        catch { return fallback; }
    }

    [LibraryImport("dxgi.dll")]
    private static unsafe partial int CreateDXGIFactory1(Guid* riid, nint* ppFactory);

    private readonly record struct AdapterLuid(uint Low, int High);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DxgiOutputDesc
    {
        public fixed char DeviceName[32];
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int AttachedToDesktop;
        public uint Rotation;
        public nint Monitor;
    }
}
