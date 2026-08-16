using System.Runtime.InteropServices;

namespace HyperLauncher.Views.Dialogs;

internal static partial class ReducedMotion
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    private static bool? _cached;

    public static bool IsRequestedByOs => _cached ??= Query();

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);

    private static bool Query()
    {

        var animationsEnabled = 1;
        return SystemParametersInfo(SpiGetClientAreaAnimation, 0, ref animationsEnabled, 0)
            && animationsEnabled == 0;
    }
}
