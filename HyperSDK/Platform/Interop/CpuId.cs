using System.Runtime.Intrinsics.X86;
using System.Text;

namespace HyperSDK.Platform.Interop;

internal static class CpuId
{
    internal const string IntelVendor = "GenuineIntel";
    internal const string AmdVendor = "AuthenticAMD";

    internal static bool IsSupported => X86Base.IsSupported;

    internal static string? Vendor()
    {
        if (!X86Base.IsSupported) return null;

        var (_, ebx, ecx, edx) = X86Base.CpuId(0, 0);

        Span<byte> bytes = stackalloc byte[12];
        Write(bytes[..4], ebx);
        Write(bytes[4..8], edx);
        Write(bytes[8..], ecx);

        return Encoding.ASCII.GetString(bytes);
    }

    internal static uint? Signature()
    {
        if (!X86Base.IsSupported) return null;

        var (eax, _, _, _) = X86Base.CpuId(1, 0);
        return (uint)eax;
    }

    internal static (uint Family, uint Model, uint Stepping) Decode(uint signature)
    {
        var baseFamily = (signature >> 8) & 0xF;
        var baseModel = (signature >> 4) & 0xF;
        var stepping = signature & 0xF;

        var extendedFamily = (signature >> 20) & 0xFF;
        var extendedModel = (signature >> 16) & 0xF;

        var family = baseFamily == 0xF ? baseFamily + extendedFamily : baseFamily;
        var model = baseFamily is 0x6 or 0xF ? baseModel + (extendedModel << 4) : baseModel;

        return (family, model, stepping);
    }

    internal static string? BrandString()
    {
        if (!X86Base.IsSupported) return null;

        var (maxExtended, _, _, _) = X86Base.CpuId(unchecked((int)0x8000_0000), 0);
        if ((uint)maxExtended < 0x8000_0004) return null;

        Span<byte> bytes = stackalloc byte[48];
        for (var leaf = 0; leaf < 3; leaf++)
        {
            var (eax, ebx, ecx, edx) = X86Base.CpuId(unchecked((int)(0x8000_0002 + leaf)), 0);
            var slice = bytes.Slice(leaf * 16, 16);
            Write(slice[..4], eax);
            Write(slice[4..8], ebx);
            Write(slice[8..12], ecx);
            Write(slice[12..], edx);
        }

        var end = bytes.IndexOf((byte)0);
        if (end >= 0) bytes = bytes[..end];

        return bytes.IsEmpty ? null : Encoding.ASCII.GetString(bytes).Trim();
    }

    private static void Write(Span<byte> destination, int register)
    {
        destination[0] = (byte)register;
        destination[1] = (byte)(register >> 8);
        destination[2] = (byte)(register >> 16);
        destination[3] = (byte)(register >> 24);
    }
}
