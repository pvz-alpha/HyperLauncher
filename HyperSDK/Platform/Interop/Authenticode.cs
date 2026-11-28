using Windows.Win32;
using Windows.Win32.Security.WinTrust;

namespace HyperSDK.Platform.Interop;

internal static class Authenticode
{
    public static unsafe bool HasTrustedPublisher(string path, string publisher)
    {
        if (!OperatingSystem.IsWindows()) return false;

        fixed (char* filePath = path)
        {
            var file = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)sizeof(WINTRUST_FILE_INFO),
                pcwszFilePath = filePath,
            };
            var trust = new WINTRUST_DATA
            {
                cbStruct = (uint)sizeof(WINTRUST_DATA),
                dwUIChoice = WINTRUST_DATA_UICHOICE.WTD_UI_NONE,
                dwUnionChoice = WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_FILE,
                dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_VERIFY,
                pFile = &file,
            };
            var policy = PInvoke.WINTRUST_ACTION_GENERIC_VERIFY_V2;
            try
            {
                if (PInvoke.WinVerifyTrust(default, &policy, &trust) != 0) return false;
                var provider = PInvoke.WTHelperProvDataFromStateData(trust.hWVTStateData);
                if (provider is null) return false;
                var signer = PInvoke.WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                if (signer is null || signer->csCertChain == 0 || signer->pasCertChain is null ||
                    signer->pasCertChain->pCert is null) return false;

                Span<char> name = stackalloc char[256];
                var length = PInvoke.CertGetNameString(in *signer->pasCertChain->pCert,
                    PInvoke.CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, null, name);
                return length is > 1 and < 256 && name[..((int)length - 1)].Equals(publisher, StringComparison.Ordinal);
            }
            finally
            {
                trust.dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_CLOSE;
                _ = PInvoke.WinVerifyTrust(default, &policy, &trust);
            }
        }
    }
}
