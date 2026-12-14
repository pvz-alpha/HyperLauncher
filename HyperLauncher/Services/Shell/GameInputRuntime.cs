using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HyperLauncher.Services.Shell;

[Flags]
internal enum GameInputGamepadButtons : uint
{
    None = 0x00000000,
    Menu = 0x00000001,
    View = 0x00000002,
    A = 0x00000004,
    B = 0x00000008,
    X = 0x00000010,
    Y = 0x00000020,
}

[StructLayout(LayoutKind.Sequential)]
internal struct GameInputGamepadState
{
    public GameInputGamepadButtons Buttons;
    public float LeftTrigger;
    public float RightTrigger;
    public float LeftThumbstickX;
    public float LeftThumbstickY;
    public float RightThumbstickX;
    public float RightThumbstickY;
}

/// <summary>
/// Microsoft GameInput v4（Microsoft.GameInput 4.1.324）原生侧载加载与只读手柄轮询封装。
/// 接口 IID、vtable 槽位和 DLL 版本择优规则与包内 native/include/v4/GameInput.h、native/src/GameInput.cpp 一致。
/// </summary>
internal sealed unsafe class GameInputRuntime : IDisposable
{
    private const uint GameInputKindGamepad = 0x00040000;
    private static readonly Guid IidIGameInputV4 = new("F2DAAE4C-4D21-4250-8953-4F791E6279AB");

    private static readonly Lock LoaderGate = new();
    private static nint s_loadedModule;

    private nint _gameInput;

    private GameInputRuntime(nint gameInput) => _gameInput = gameInput;

    public static GameInputRuntime? TryCreate()
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            var module = EnsureLoadedModule();
            if (module == 0) return null;

            if (!NativeLibrary.TryGetExport(module, "GameInputInitialize", out var initExport) || initExport == 0)
                return null;

            var iid = IidIGameInputV4;
            nint instance = 0;
            var init = (delegate* unmanaged[Stdcall]<Guid*, nint*, int>)initExport;
            var hr = init(&iid, &instance);
            return hr >= 0 && instance != 0 ? new GameInputRuntime(instance) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 读取最近活跃手柄的最新状态，并返回对应设备句柄标识用于多手柄切换去抖。
    /// </summary>
    public bool TryGetCurrentGamepadState(out GameInputGamepadState state, out nint deviceToken)
    {
        state = default;
        deviceToken = 0;

        var gameInput = _gameInput;
        if (gameInput == 0) return false;

        // IGameInput v4 slot 4: HRESULT GetCurrentReading(GameInputKind, IGameInputDevice*, IGameInputReading**)
        var vtable = *(nint**)gameInput;
        var getCurrentReading = (delegate* unmanaged[Stdcall]<nint, uint, nint, nint*, int>)vtable[4];

        nint reading = 0;
        if (getCurrentReading(gameInput, GameInputKindGamepad, 0, &reading) < 0 || reading == 0)
            return false;

        try
        {
            var readingVtable = *(nint**)reading;

            // IGameInputReading v4 slot 18: bool GetGamepadState(GameInputGamepadState*)
            var getGamepadState = (delegate* unmanaged[Stdcall]<nint, GameInputGamepadState*, byte>)readingVtable[18];
            GameInputGamepadState localState = default;
            if (getGamepadState(reading, &localState) == 0)
                return false;
            state = localState;

            // IGameInputReading v4 slot 5: void GetDevice(IGameInputDevice**)
            var getDevice = (delegate* unmanaged[Stdcall]<nint, nint*, void>)readingVtable[5];
            nint device = 0;
            getDevice(reading, &device);
            if (device != 0)
            {
                deviceToken = device;
                ReleaseCom(device);
            }

            return true;
        }
        finally
        {
            ReleaseCom(reading);
        }
    }

    public void Dispose()
    {
        var instance = Interlocked.Exchange(ref _gameInput, 0);
        if (instance != 0)
            ReleaseCom(instance);
    }

    private static void ReleaseCom(nint comPtr)
    {
        if (comPtr == 0) return;
        var vtable = *(nint**)comPtr;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
        _ = release(comPtr);
    }

    /// <summary>
    /// 对应 Microsoft.GameInput native/src/GameInput.cpp LoadGameInputDll（L508-596）：
    /// 在 System32\GameInput.dll、System32/RedistDir\GameInputRedist.dll 与应用目录侧载 GameInputRedist.dll
    /// 中选择文件版本最高者；版本相同时优先使用侧载运行库。
    /// </summary>
    private static nint EnsureLoadedModule()
    {
        lock (LoaderGate)
        {
            if (s_loadedModule != 0) return s_loadedModule;

            string? bestPath = null;
            ulong bestVersion = 0;

            void Consider(string? path)
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
                var version = ReadFileVersion(path);
                if (bestPath is null || version >= bestVersion)
                {
                    bestPath = path;
                    bestVersion = version;
                }
            }

            var systemDir = Environment.SystemDirectory;
            Consider(Path.Combine(systemDir, "GameInput.dll"));

            var systemRedist = Path.Combine(systemDir, "GameInputRedist.dll");
            if (File.Exists(systemRedist))
                Consider(systemRedist);
            else if (TryReadRedistDirectory() is { } redistDir)
                Consider(Path.Combine(redistDir, "GameInputRedist.dll"));

            Consider(Path.Combine(AppContext.BaseDirectory, "GameInputRedist.dll"));

            if (bestPath is not null && NativeLibrary.TryLoad(bestPath, out var loaded))
                s_loadedModule = loaded;

            return s_loadedModule;
        }
    }

    private static string? TryReadRedistDirectory()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\GameInput");
            return key?.GetValue("RedistDir") as string;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ulong ReadFileVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return ((ulong)(ushort)info.FileMajorPart << 48) |
                   ((ulong)(ushort)info.FileMinorPart << 32) |
                   ((ulong)(ushort)info.FileBuildPart << 16) |
                   (ushort)info.FilePrivatePart;
        }
        catch (Exception)
        {
            return 0;
        }
    }
}
