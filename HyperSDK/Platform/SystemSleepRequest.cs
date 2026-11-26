using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Power;
using Windows.Win32.System.Threading;

namespace HyperSDK.Platform;

internal sealed class SystemSleepRequest : IDisposable
{
    private const POWER_REQUEST_TYPE RequestType = POWER_REQUEST_TYPE.PowerRequestSystemRequired;
    private nint _handle;

    private SystemSleepRequest(nint handle) => _handle = handle;

    public static unsafe SystemSleepRequest? TryCreate()
    {
        if (!OperatingSystem.IsWindows()) return null;

        fixed (char* reason = "HyperLauncher")
        {
            var context = new REASON_CONTEXT
            {
                Version = PInvoke.POWER_REQUEST_CONTEXT_VERSION,
                Flags = POWER_REQUEST_CONTEXT_FLAGS.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
            };
            context.Reason.SimpleReasonString = reason;
            var handle = PInvoke.PowerCreateRequest(context);
            if (handle.IsNull || handle == HANDLE.INVALID_HANDLE_VALUE) return null;
            if (PInvoke.PowerSetRequest(handle, RequestType)) return new SystemSleepRequest((nint)handle.Value);

            PInvoke.CloseHandle(handle);
            return null;
        }
    }

    public unsafe void Dispose()
    {
        var raw = Interlocked.Exchange(ref _handle, 0);
        if (raw == 0) return;
        var handle = new HANDLE((void*)raw);
        PInvoke.PowerClearRequest(handle, RequestType);
        PInvoke.CloseHandle(handle);
    }
}
