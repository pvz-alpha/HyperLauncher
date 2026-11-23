using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;

namespace HyperSDK.Install;

internal static class StorageMedia
{
    internal static unsafe bool IsSolidState(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var root = DiskSpace.VolumeOf(path);
        if (root is not [_, ':', '\\']) return false;

        var volume = OpenDevice($@"\\.\{root[..2]}");
        if (volume == HANDLE.INVALID_HANDLE_VALUE) return false;
        var number = default(STORAGE_DEVICE_NUMBER);
        try
        {
            if (Query(volume, PInvoke.IOCTL_STORAGE_GET_DEVICE_NUMBER, null, 0, &number, sizeof(STORAGE_DEVICE_NUMBER)) <
                sizeof(STORAGE_DEVICE_NUMBER) || number.DeviceType != (uint)FILE_DEVICE_TYPE.FILE_DEVICE_DISK)
                return false;
        }
        finally
        {
            _ = PInvoke.CloseHandle(volume);
        }

        var physical = OpenDevice($@"\\.\PhysicalDrive{number.DeviceNumber}");
        if (physical == HANDLE.INVALID_HANDLE_VALUE) return false;

        try
        {
            var property = new STORAGE_PROPERTY_QUERY { PropertyId = STORAGE_PROPERTY_ID.StorageDeviceProperty };
            const int bufferSize = 1024;
            byte* buffer = stackalloc byte[bufferSize];
            var count = Query(physical, PInvoke.IOCTL_STORAGE_QUERY_PROPERTY, &property, sizeof(STORAGE_PROPERTY_QUERY),
                buffer, bufferSize);
            var descriptor = count >= sizeof(STORAGE_DEVICE_DESCRIPTOR) ? (STORAGE_DEVICE_DESCRIPTOR*)buffer : null;
            if (descriptor is not null && descriptor->BusType == STORAGE_BUS_TYPE.BusTypeNvme) return true;

            property.PropertyId = STORAGE_PROPERTY_ID.StorageDeviceSeekPenaltyProperty;
            var seek = default(DEVICE_SEEK_PENALTY_DESCRIPTOR);
            if (Query(physical, PInvoke.IOCTL_STORAGE_QUERY_PROPERTY, &property, sizeof(STORAGE_PROPERTY_QUERY),
                    &seek, sizeof(DEVICE_SEEK_PENALTY_DESCRIPTOR)) >= sizeof(DEVICE_SEEK_PENALTY_DESCRIPTOR) &&
                seek.IncursSeekPenalty == 0)
                return true;

            return descriptor is not null && descriptor->BusType == STORAGE_BUS_TYPE.BusTypeUsb &&
                   descriptor->ProductIdOffset > 0 && descriptor->ProductIdOffset < count &&
                   IsKnownUsbSsd(new ReadOnlySpan<byte>(buffer, count)[(int)descriptor->ProductIdOffset..]);
        }
        finally
        {
            _ = PInvoke.CloseHandle(physical);
        }
    }

    private static bool IsKnownUsbSsd(ReadOnlySpan<byte> productId)
    {
        var end = productId.IndexOf((byte)0);
        if (end >= 0) productId = productId[..end];
        var product = System.Text.Encoding.ASCII.GetString(productId);
        return product.Contains("ESD310", StringComparison.OrdinalIgnoreCase) ||
               product.Contains("ESD380", StringComparison.OrdinalIgnoreCase) ||
               product.Contains("PORTABLE SSD", StringComparison.OrdinalIgnoreCase);
    }

    private static unsafe HANDLE OpenDevice(string name) =>
        PInvoke.CreateFile(name, 0,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, 0, default);

    private static unsafe int Query(
        HANDLE device, uint control, void* input, int inputLength, void* output, int outputLength)
    {
        uint count;
        return PInvoke.DeviceIoControl(device, control, input, (uint)inputLength,
            output, (uint)outputLength, &count, null) ? (int)count : 0;
    }
}
