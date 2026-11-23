using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Windows.Win32;
using Windows.Win32.System.Com;

namespace HyperSDK.Platform.Interop;

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("000214F9-0000-0000-C000-000000000046")]
internal unsafe partial interface IShellLinkW
{
    void GetPath(char* pszFile, int cch, byte* pfd, uint fFlags);   
    void GetIDList(nint* ppidl);                                    
    void SetIDList(nint pidl);                                      
    void GetDescription(char* pszName, int cch);                    
    void SetDescription(string pszName);                            
    void GetWorkingDirectory(char* pszDir, int cch);                
    void SetWorkingDirectory(string pszDir);                        
    void GetArguments(char* pszArgs, int cch);                      
    void SetArguments(string pszArgs);                              
    void GetHotkey(ushort* pwHotkey);                               
    void SetHotkey(ushort wHotkey);                                 
    void GetShowCmd(int* piShowCmd);                                
    void SetShowCmd(int iShowCmd);                                  
    void GetIconLocation(char* pszIconPath, int cch, int* piIcon);  
    void SetIconLocation(string pszIconPath, int iIcon);            
    void SetRelativePath(string pszPathRel, uint dwReserved);       
    void Resolve(nint hwnd, uint fFlags);                           
    void SetPath(string pszFile);                                   
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("0000010B-0000-0000-C000-000000000046")]
internal unsafe partial interface IPersistFile
{
    void GetClassID(Guid* pClassID);                    
    [PreserveSig] int IsDirty();                        
    void Load(string pszFileName, uint dwMode);         
    void Save(string? pszFileName, int fRemember);      
    void SaveCompleted(string? pszFileName);            
    void GetCurFile(nint* ppszFileName);                
}

internal static class ShellLinkNative
{

    internal static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");

    internal static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");

    internal const uint SlgpShortPath = 0x1;
    internal const uint SlgpUncPriority = 0x2;
    internal const uint SlgpRawPath = 0x4;
    internal const uint SlgpRelativePriority = 0x8;

    internal const uint StgmRead = 0x0000_0000;

    internal const int Win32FindDataSize = 592;

    internal const int MaxPath = 260;
    internal const int InfoTipSize = 1024;

    internal static readonly StrategyBasedComWrappers Wrappers = new();

    internal static unsafe int TryCreateShellLink(out object? instance)
    {
        instance = null;

        var iid = IidIUnknown;
        var clsid = ClsidShellLink;
        void* pointer;
        var hr = PInvoke.CoCreateInstance(&clsid, null, CLSCTX.CLSCTX_INPROC_SERVER, &iid, &pointer).Value;
        var punk = (nint)pointer;
        if (hr < 0 || punk == 0) return hr < 0 ? hr : unchecked((int)0x8000_4005);

        try
        {

            instance = Wrappers.GetOrCreateObjectForComInstance(punk, CreateObjectFlags.UniqueInstance);
            return 0;
        }
        catch (Exception)
        {
            return unchecked((int)0x8000_FFFF);
        }
        finally
        {

            Marshal.Release(punk);
        }
    }

    internal static void Release(object? instance)
    {
        if (instance is null) return;
        try
        {

            if (instance is ComObject com) { com.FinalRelease(); return; }
            if (instance is IDisposable disposable) disposable.Dispose();
        }
        catch (Exception)
        {

        }
    }
}

internal static class StaComThread
{
    internal static Task<T> RunAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            var hr = PInvoke.CoInitializeEx(COINIT.COINIT_APARTMENTTHREADED | COINIT.COINIT_DISABLE_OLE1DDE).Value;

            var balanced = hr >= 0;
            try
            {
                tcs.TrySetResult(work());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                if (balanced) PInvoke.CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "HyperLauncher.ShellLinkSta",
        };

        try
        {
            thread.SetApartmentState(ApartmentState.STA);
        }
        catch (Exception)
        {

        }

        thread.Start();

        return cancellationToken.CanBeCanceled
            ? tcs.Task.WaitAsync(cancellationToken)
            : tcs.Task;
    }
}
