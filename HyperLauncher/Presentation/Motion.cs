using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HyperLauncher.Presentation;

public static class Motion
{
    private static readonly Lazy<bool> OsPrefersReduced = new(QueryOperatingSystem);

    public static bool IsReducedByOs => OsPrefersReduced.Value;

    public static bool IsReduced(bool fromSettings) => fromSettings || OsPrefersReduced.Value;

    private static unsafe bool QueryOperatingSystem()
    {
        if (!OperatingSystem.IsWindows()) return false;

        BOOL animationsEnabled = true;
        return PInvoke.SystemParametersInfo(SYSTEM_PARAMETERS_INFO_ACTION.SPI_GETCLIENTAREAANIMATION,
            0, &animationsEnabled, 0) && !animationsEnabled;
    }
}
