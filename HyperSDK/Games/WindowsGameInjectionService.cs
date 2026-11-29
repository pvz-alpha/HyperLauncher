using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;
using HyperSDK.Abstractions;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Diagnostics.Debug;
using Windows.Win32.System.Diagnostics.ToolHelp;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Threading;

namespace HyperSDK.Games;

/// <summary>
/// Windows x64 游戏 DLL 注入实现。
///
/// 注入服务只接收启动器设置中明确列出的绝对路径，不会扫描目录或加载未知文件。
/// ThreadContext 使用短生命周期的远程调用桩；桩完成后保持自旋，宿主线程再次暂停并恢复
/// 原始 CONTEXT，因此不会把启动器自身的调用栈或寄存器状态带入游戏。
/// </summary>
public sealed class WindowsGameInjectionService : IGameInjectionService
{
    private const uint LoadWithAlteredSearchPath = 0x00000008;
    private const int ErrorAccessDenied = 5;
    private const int ErrorBadLength = 24;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorModNotFound = 126;
    private const int ErrorBadExeFormat = 193;
    private const int ErrorPartialCopy = 299;
    private const int ErrorTimeout = 1460;
    private const int SnapshotRetries = 10;

    // 远程数据块布局（单次 PAGE_READWRITE 分配，保证各字段自然对齐）：
    // [0..8) HMODULE 结果 | [8..12) GetLastError | [12..16) 完成标记 | [16..) UTF-16LE 路径
    private const nuint RemoteResultOffset = 0;
    private const nuint RemoteDoneOffset = sizeof(ulong) + sizeof(uint);
    private const nuint RemotePathOffset = 16;

    private static readonly TimeSpan ModuleResolutionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ThreadContextTimeout = TimeSpan.FromSeconds(15);

    public GameInjectionResult Inject(int processId, GameInjectionSettings settings)
    {
        if (settings is null || !settings.Enabled || settings.DllPaths is not { Count: > 0 })
            return GameInjectionResult.Success(0);

        if (processId <= 0)
            return Failure(-1, ErrorInvalidParameter, "进程 ID 无效。");

        var (paths, failedIndex, error) = ValidatePaths(settings.DllPaths);
        if (error is not null)
            return Failure(failedIndex, ErrorInvalidParameter, error);

        try
        {
            return settings.Method switch
            {
                InjectionMethod.RemoteThread => InjectRemoteThread(processId, paths),
                InjectionMethod.ThreadContext => InjectThreadContext(processId, paths),
                _ => Failure(-1, ErrorInvalidParameter, "不支持的注入方式。"),
            };
        }
        catch (Win32Exception ex)
        {
            return Failure(-1, ex.NativeErrorCode, ex.Message);
        }
        catch (Exception ex) when (ex is DllNotFoundException or InvalidOperationException or PlatformNotSupportedException or IOException)
        {
            return Failure(-1, 0, ex.Message);
        }
    }

    private static (IReadOnlyList<string> Paths, int FailedIndex, string? Error) ValidatePaths(
        IReadOnlyList<string> configured)
    {
        var paths = new List<string>(configured.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < configured.Count; i++)
        {
            var value = configured[i]?.Trim();
            if (string.IsNullOrWhiteSpace(value))
                return ([], i, "DLL 路径不能为空。");

            if (!Path.IsPathFullyQualified(value))
                return ([], i, "只能注入绝对路径的 .dll 文件。");

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(value);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return ([], i, "DLL 路径无效。");
            }

            if (HasAlternateDataStream(fullPath) ||
                !string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase))
                return ([], i, "只能注入绝对路径的 .dll 文件。");

            if (!File.Exists(fullPath))
                return ([], i, "DLL 文件不存在。");

            if (seen.Add(fullPath)) paths.Add(fullPath);
        }

        return (paths, -1, null);
    }

    private static bool HasAlternateDataStream(string fullPath)
    {
        var start = fullPath.Length >= 2 && fullPath[1] == ':' ? 2 : 0;
        return fullPath.AsSpan(start).IndexOf(':') >= 0;
    }

    private static GameInjectionResult InjectRemoteThread(int processId, IReadOnlyList<string> paths)
    {
        var process = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_CREATE_THREAD |
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_INFORMATION |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_OPERATION |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_READ |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_WRITE |
            PROCESS_ACCESS_RIGHTS.PROCESS_SYNCHRONIZE,
            false,
            (uint)processId);
        if (process.IsNull)
            return Failure(-1, Marshal.GetLastPInvokeError(), "无法打开目标进程。");
        try
        {
            if (!TryEnsureTargetIs64Bit(process, out var archError))
                return archError;

            // Process.Start 返回时 Unity/反作弊模块通常还在初始化；过早创建模块快照会得到
            // ERROR_PARTIAL_COPY (299)。两种注入方式都必须等待同一个 loader 就绪点。
            WaitForLoaderInitialization(process, processId);

            if (!TryResolveLocalRva("kernelbase.dll", "LoadLibraryW", out var loadLibraryRva, out var resolveError) ||
                !TryWaitForRemoteModuleBase(process, processId, "kernelbase.dll", out var remoteBase, out resolveError))
            {
                return Failure(-1, resolveError, "无法解析目标进程中的 LoadLibraryW。");
            }

            var loadLibrary = (nint)(remoteBase + loadLibraryRva);
            for (var i = 0; i < paths.Count; i++)
            {
                var result = InjectOneRemoteThread(process, processId, loadLibrary, paths[i]);
                if (!result.Succeeded)
                    return result with { FailedIndex = i, InjectedCount = i };
            }

            return GameInjectionResult.Success(paths.Count);
        }
        finally
        {
            _ = PInvoke.CloseHandle(process);
        }
    }

    private static GameInjectionResult InjectOneRemoteThread(
        HANDLE process,
        int processId,
        nint loadLibrary,
        string path)
    {
        var bytes = EncodeNullTerminatedUnicode(path);
        unsafe
        {
            var remotePath = Allocate(process, (nuint)bytes.Length, PAGE_PROTECTION_FLAGS.PAGE_READWRITE);
            if (remotePath == 0)
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法为 DLL 路径分配远程内存。");

            var keepRemotePath = false;
            try
            {
                if (!PInvoke.WriteProcessMemory(process, (void*)remotePath, bytes, out var written) ||
                    written != (nuint)bytes.Length)
                    return Failure(-1, Marshal.GetLastPInvokeError(), "无法写入远程 DLL 路径。");

                var start = (delegate* unmanaged[Stdcall]<void*, uint>)loadLibrary;
                var thread = PInvoke.CreateRemoteThread(
                    process,
                    null,
                    0,
                    start,
                    (void*)remotePath,
                    0,
                    out _);
                if (thread.IsNull)
                    return Failure(-1, Marshal.GetLastPInvokeError(), "无法创建远程线程。");

                try
                {
                    var wait = PInvoke.WaitForSingleObject(thread, 30_000);
                    if (wait == WAIT_EVENT.WAIT_TIMEOUT)
                    {
                        // 远程线程仍在执行 LoadLibraryW，不能提前释放它正在读取的路径缓冲区。
                        keepRemotePath = true;
                        return Failure(-1, ErrorTimeout, "远程 DLL 加载超时。");
                    }

                    if (wait != WAIT_EVENT.WAIT_OBJECT_0)
                    {
                        var waitError = Marshal.GetLastPInvokeError();
                        keepRemotePath = true;
                        return Failure(-1, waitError, "等待远程 DLL 加载失败。");
                    }

                    if (!PInvoke.GetExitCodeThread(thread, out var module))
                        return Failure(-1, Marshal.GetLastPInvokeError(), "无法读取远程 DLL 加载结果。");

                    // GetExitCodeThread 只返回 HMODULE 的低 32 位；4 GiB 边界映射会导致 module == 0，需回查模块列表确认。
                    if (module == 0 && !IsRemoteModuleLoaded(processId, path))
                        return Failure(-1, 0, "目标进程拒绝加载 DLL。");

                    return GameInjectionResult.Success(1);
                }
                finally
                {
                    _ = PInvoke.CloseHandle(thread);
                }
            }
            finally
            {
                if (!keepRemotePath)
                    Free(process, remotePath);
            }
        }
    }

    private static GameInjectionResult InjectThreadContext(int processId, IReadOnlyList<string> paths)
    {
        var process = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_INFORMATION |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_OPERATION |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_READ |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_WRITE |
            PROCESS_ACCESS_RIGHTS.PROCESS_SYNCHRONIZE,
            false,
            (uint)processId);
        if (process.IsNull)
            return Failure(-1, Marshal.GetLastPInvokeError(), "无法打开目标进程。");
        try
        {
            if (!TryEnsureTargetIs64Bit(process, out var archError))
                return archError;

            // 与官方注入器一致，先给 Windows loader 一小段初始化时间，再劫持已有线程。
            WaitForLoaderInitialization(process, processId);

            if (!TryResolveLocalRva("kernelbase.dll", "LoadLibraryExW", out var loadLibraryRva, out var resolveError))
                return Failure(-1, resolveError, "无法解析目标进程中的 LoadLibraryExW。");

            if (!TryResolveLocalRva("kernelbase.dll", "GetLastError", out var getLastErrorRva, out resolveError))
                return Failure(-1, resolveError, "无法解析目标进程中的 GetLastError。");

            if (!TryWaitForRemoteModuleBase(process, processId, "kernelbase.dll", out var remoteBase, out resolveError))
                return Failure(-1, resolveError, "无法解析目标进程中的 kernelbase.dll 基址。");

            var loadLibrary = (nint)(remoteBase + loadLibraryRva);
            var getLastError = (nint)(remoteBase + getLastErrorRva);

            for (var i = 0; i < paths.Count; i++)
            {
                var result = InjectOneThreadContext(
                    process, processId, loadLibrary, getLastError, paths[i]);
                if (!result.Succeeded)
                    return result with { FailedIndex = i, InjectedCount = i };
            }

            return GameInjectionResult.Success(paths.Count);
        }
        finally
        {
            _ = PInvoke.CloseHandle(process);
        }
    }

    private static unsafe GameInjectionResult InjectOneThreadContext(
        HANDLE process,
        int processId,
        nint loadLibrary,
        nint getLastError,
        string path)
    {
        var thread = OpenFirstThread(processId, out var openThreadError);
        if (thread.IsNull)
            return Failure(-1, openThreadError, "找不到可注入的目标线程。");

        var previousSuspendCount = PInvoke.SuspendThread(thread);
        if (previousSuspendCount == uint.MaxValue)
        {
            var error = Marshal.GetLastPInvokeError();
            _ = PInvoke.CloseHandle(thread);
            return Failure(-1, error, "无法暂停目标线程。");
        }

        var desiredSuspendCount = previousSuspendCount;
        var currentSuspendCount = checked(previousSuspendCount + 1);
        var contextHijacked = false;
        var remoteData = (nuint)0;
        var remoteCode = (nuint)0;
        var context = (CONTEXT*)NativeMemory.AlignedAlloc((nuint)sizeof(CONTEXT), 16);

        CONTEXT original = default;
        try
        {
            *context = default;
            context->ContextFlags = CONTEXT_FLAGS.CONTEXT_FULL_AMD64;
            if (!PInvoke.GetThreadContext(thread, context))
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法读取目标线程上下文。");
            original = *context;

            var bytes = EncodeNullTerminatedUnicode(path);
            remoteData = Allocate(process, RemotePathOffset + (nuint)bytes.Length, PAGE_PROTECTION_FLAGS.PAGE_READWRITE);
            if (remoteData == 0)
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法为 ThreadContext 注入分配远程内存。");

            var remoteResult = remoteData + RemoteResultOffset;
            var remoteDone = remoteData + RemoteDoneOffset;
            var remotePath = remoteData + RemotePathOffset;

            if (!PInvoke.WriteProcessMemory(process, (void*)remotePath, bytes, out var written) ||
                written != (nuint)bytes.Length)
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法写入远程 DLL 路径。");

            var shellcode = BuildRemoteCallCode(
                loadLibrary,
                getLastError,
                remotePath,
                remoteResult,
                remoteDone);

            // 先按 RW 写入桩代码再切换为 RX，避免在目标进程留下同时可写可执行的页面。
            remoteCode = Allocate(process, (nuint)shellcode.Length, PAGE_PROTECTION_FLAGS.PAGE_READWRITE);
            if (remoteCode == 0)
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法分配 ThreadContext 代码内存。");

            if (!PInvoke.WriteProcessMemory(process, (void*)remoteCode, shellcode, out var codeWritten) ||
                codeWritten != (nuint)shellcode.Length)
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法写入 ThreadContext 代码。");

            PAGE_PROTECTION_FLAGS oldProtect;
            if (!PInvoke.VirtualProtectEx(
                    process,
                    (void*)remoteCode,
                    (nuint)shellcode.Length,
                    PAGE_PROTECTION_FLAGS.PAGE_EXECUTE_READ,
                    &oldProtect) ||
                !PInvoke.FlushInstructionCache(process, (void*)remoteCode, (nuint)shellcode.Length))
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法准备 ThreadContext 可执行代码页。");

            var hijacked = original;
            hijacked.Rip = remoteCode;
            // 与官方实现一致，复用原线程栈下方的空间，避免破坏线程的栈/CET 状态。
            // 对齐后的 RSP 为 16 的倍数，sub rsp, 20h 后 call 满足 Windows x64 ABI。
            hijacked.Rsp = (original.Rsp - 0x100UL) & ~0xFUL;
            *context = hijacked;
            if (!PInvoke.SetThreadContext(thread, context))
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法设置目标线程上下文。");
            contextHijacked = true;

            while (currentSuspendCount > 0)
            {
                if (PInvoke.ResumeThread(thread) == uint.MaxValue)
                    return Failure(-1, Marshal.GetLastPInvokeError(), "无法恢复目标线程。");
                currentSuspendCount--;
            }

            if (!WaitForRemoteFlag(process, remoteDone, ThreadContextTimeout, out var processExited))
                return Failure(
                    -1,
                    processExited ? 0 : ErrorTimeout,
                    processExited ? "目标进程在 ThreadContext 注入期间退出。" : "ThreadContext 远程调用超时。");

            // 远程桩完成后自旋，重新暂停可安全恢复原始上下文。
            var suspendedAfterCall = PInvoke.SuspendThread(thread);
            if (suspendedAfterCall == uint.MaxValue)
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法暂停完成后的目标线程。");
            currentSuspendCount = checked(suspendedAfterCall + 1);

            *context = original;
            if (!PInvoke.SetThreadContext(thread, context))
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法恢复目标线程上下文。");
            contextHijacked = false;

            Span<byte> resultBuffer = stackalloc byte[sizeof(ulong) + sizeof(uint)];
            if (!PInvoke.ReadProcessMemory(process, (void*)remoteResult, resultBuffer, out var resultRead) ||
                resultRead != (nuint)resultBuffer.Length)
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法读取 ThreadContext 调用结果。");

            if (BitConverter.ToUInt64(resultBuffer) == 0)
            {
                var remoteError = BitConverter.ToUInt32(resultBuffer[sizeof(ulong)..]);
                return Failure(
                    -1,
                    remoteError is > 0 and <= int.MaxValue ? (int)remoteError : 0,
                    "目标进程拒绝加载 DLL。");
            }

            return GameInjectionResult.Success(1);
        }
        finally
        {
            if (contextHijacked)
            {
                // 超时或中途失败时桩可能仍在运行，必须先暂停并恢复原始上下文，确认脱钩后再释放远程内存。
                if (currentSuspendCount == 0)
                {
                    var suspended = PInvoke.SuspendThread(thread);
                    if (suspended != uint.MaxValue)
                        currentSuspendCount = checked(suspended + 1);
                }

                if (currentSuspendCount > 0)
                {
                    *context = original;
                    if (PInvoke.SetThreadContext(thread, context))
                        contextHijacked = false;
                }
            }

            if (!contextHijacked)
            {
                Free(process, remoteCode);
                Free(process, remoteData);
                _ = RestoreSuspendCount(thread, ref currentSuspendCount, desiredSuspendCount);
            }

            NativeMemory.AlignedFree(context);
            _ = PInvoke.CloseHandle(thread);
        }
    }

    private static bool TryEnsureTargetIs64Bit(HANDLE process, out GameInjectionResult failure)
    {
        if (PInvoke.IsWow64Process(process, out var isWow64) && isWow64)
        {
            failure = Failure(-1, ErrorBadExeFormat, "不支持向 32 位目标进程注入 x64 DLL。");
            return false;
        }

        failure = default!;
        return true;
    }

    private static HANDLE OpenFirstThread(int processId, out int error)
    {
        error = 0;
        HANDLE snapshot = default;
        for (var attempt = 0; attempt < SnapshotRetries; attempt++)
        {
            snapshot = PInvoke.CreateToolhelp32Snapshot(
                CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPTHREAD,
                0);
            if (!snapshot.IsNull && snapshot != HANDLE.INVALID_HANDLE_VALUE) break;
            error = Marshal.GetLastPInvokeError();
            if (error != ErrorBadLength) return default;
        }

        if (snapshot.IsNull || snapshot == HANDLE.INVALID_HANDLE_VALUE) return default;

        try
        {
            unsafe
            {
                THREADENTRY32 entry = new() { dwSize = (uint)sizeof(THREADENTRY32) };
                if (!PInvoke.Thread32First(snapshot, ref entry))
                {
                    error = Marshal.GetLastPInvokeError();
                    return default;
                }

                do
                {
                    if (entry.th32OwnerProcessID != (uint)processId) continue;

                    var thread = PInvoke.OpenThread(
                        THREAD_ACCESS_RIGHTS.THREAD_SUSPEND_RESUME |
                        THREAD_ACCESS_RIGHTS.THREAD_GET_CONTEXT |
                        THREAD_ACCESS_RIGHTS.THREAD_SET_CONTEXT |
                        THREAD_ACCESS_RIGHTS.THREAD_QUERY_INFORMATION,
                        false,
                        entry.th32ThreadID);
                    if (!thread.IsNull)
                    {
                        error = 0;
                        return thread;
                    }

                    error = Marshal.GetLastPInvokeError();
                }
                while (PInvoke.Thread32Next(snapshot, ref entry));
            }
        }
        finally
        {
            _ = PInvoke.CloseHandle(snapshot);
        }

        return default;
    }

    private static bool RestoreSuspendCount(HANDLE thread, ref uint current, uint desired)
    {
        while (current < desired)
        {
            if (PInvoke.SuspendThread(thread) == uint.MaxValue) return false;
            current++;
        }

        while (current > desired)
        {
            if (PInvoke.ResumeThread(thread) == uint.MaxValue) return false;
            current--;
        }

        return true;
    }

    private static bool WaitForRemoteFlag(HANDLE process, nuint address, TimeSpan timeout, out bool processExited)
    {
        processExited = false;
        var started = Stopwatch.GetTimestamp();
        Span<byte> buffer = stackalloc byte[sizeof(uint)];

        unsafe
        {
            while (Stopwatch.GetElapsedTime(started) < timeout)
            {
                if (PInvoke.ReadProcessMemory(process, (void*)address, buffer, out var read) &&
                    read == (nuint)buffer.Length && BitConverter.ToUInt32(buffer) != 0)
                    return true;

                if (!IsProcessAlive(process))
                {
                    processExited = true;
                    return false;
                }

                Thread.Sleep(2);
            }
        }

        return false;
    }

    private static bool TryResolveLocalRva(
        string moduleName,
        string exportName,
        out nuint rva,
        out int error)
    {
        // LoadLibrary* 与 GetLastError 均由 KernelBase 实际实现；按本地 RVA 加上目标进程基址计算地址，
        // 不假定 ASLR 后各进程仍共享同一基址。
        rva = 0;
        error = ErrorModNotFound;

        var module = PInvoke.GetModuleHandle(moduleName);
        if (module.IsNull)
        {
            error = Marshal.GetLastPInvokeError();
            return false;
        }

        var proc = PInvoke.GetProcAddress(module, exportName);
        if (proc == default)
        {
            error = Marshal.GetLastPInvokeError();
            return false;
        }

        var localBase = (nuint)(nint)module;
        var localProc = (nuint)(nint)proc;
        if (localProc < localBase)
        {
            error = ErrorInvalidParameter;
            return false;
        }

        rva = localProc - localBase;
        error = 0;
        return true;
    }

    private static bool TryWaitForRemoteModuleBase(
        HANDLE process,
        int processId,
        string moduleName,
        out nuint remoteBase,
        out int error)
    {
        remoteBase = 0;
        var started = Stopwatch.GetTimestamp();
        var lastError = ErrorModNotFound;

        while (Stopwatch.GetElapsedTime(started) < ModuleResolutionTimeout)
        {
            if (TryFindRemoteModuleBase(processId, moduleName, out remoteBase, out var currentError))
            {
                error = 0;
                return true;
            }

            if (currentError is ErrorPartialCopy or ErrorBadLength or ErrorAccessDenied)
                lastError = currentError;

            if (!IsProcessAlive(process))
            {
                error = currentError > 0 ? currentError : ErrorModNotFound;
                return false;
            }

            Thread.Sleep(100);
        }

        error = lastError == ErrorModNotFound ? ErrorTimeout : lastError;
        return false;
    }

    private static bool IsProcessAlive(HANDLE process) =>
        PInvoke.WaitForSingleObject(process, 0) == WAIT_EVENT.WAIT_TIMEOUT;

    private static unsafe bool TryFindRemoteModuleBase(
        int processId,
        string moduleName,
        out nuint remoteBase,
        out int error)
    {
        remoteBase = 0;
        error = ErrorModNotFound;

        for (var attempt = 0; attempt < SnapshotRetries; attempt++)
        {
            var snapshot = PInvoke.CreateToolhelp32Snapshot(
                CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPMODULE,
                (uint)processId);
            if (snapshot.IsNull || snapshot == HANDLE.INVALID_HANDLE_VALUE)
            {
                error = Marshal.GetLastPInvokeError();
                if (error == ErrorBadLength) continue;
                return false;
            }

            try
            {
                var entry = new MODULEENTRY32W { dwSize = (uint)sizeof(MODULEENTRY32W) };
                if (!PInvoke.Module32FirstW(snapshot, ref entry))
                {
                    error = Marshal.GetLastPInvokeError();
                    return false;
                }

                do
                {
                    if (SliceNullTerminated(entry.szModule.AsReadOnlySpan())
                        .Equals(moduleName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        remoteBase = (nuint)entry.modBaseAddr;
                        error = 0;
                        return true;
                    }
                }
                while (PInvoke.Module32NextW(snapshot, ref entry));

                error = ErrorModNotFound;
                return false;
            }
            finally
            {
                _ = PInvoke.CloseHandle(snapshot);
            }
        }

        return false;
    }

    private static unsafe bool IsRemoteModuleLoaded(int processId, string fullPath)
    {
        var expected = TrimDevicePrefix(fullPath.AsSpan());

        for (var attempt = 0; attempt < SnapshotRetries; attempt++)
        {
            var snapshot = PInvoke.CreateToolhelp32Snapshot(
                CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPMODULE,
                (uint)processId);
            if (snapshot.IsNull || snapshot == HANDLE.INVALID_HANDLE_VALUE)
            {
                if (Marshal.GetLastPInvokeError() == ErrorBadLength) continue;
                return false;
            }

            try
            {
                var entry = new MODULEENTRY32W { dwSize = (uint)sizeof(MODULEENTRY32W) };
                if (!PInvoke.Module32FirstW(snapshot, ref entry)) return false;

                do
                {
                    var loaded = TrimDevicePrefix(SliceNullTerminated(entry.szExePath.AsReadOnlySpan()));
                    if (loaded.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                while (PInvoke.Module32NextW(snapshot, ref entry));

                return false;
            }
            finally
            {
                _ = PInvoke.CloseHandle(snapshot);
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> SliceNullTerminated(ReadOnlySpan<char> buffer)
    {
        var nullIndex = buffer.IndexOf('\0');
        return nullIndex < 0 ? buffer : buffer[..nullIndex];
    }

    private static ReadOnlySpan<char> TrimDevicePrefix(ReadOnlySpan<char> path) =>
        path.StartsWith(@"\\?\".AsSpan(), StringComparison.Ordinal) ? path[4..] : path;

    private static void WaitForLoaderInitialization(HANDLE process, int processId)
    {
        if (!IsProcessAlive(process)) return;

        try
        {
            using var target = Process.GetProcessById(processId);
            var idle = target.WaitForInputIdle(1_000);
            if (IsProcessAlive(process)) Thread.Sleep(idle ? 50 : 250);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ArgumentException)
        {
            // 无消息队列的游戏会让 WaitForInputIdle 失败；官方实现同样回退到短暂等待。
            if (IsProcessAlive(process)) Thread.Sleep(250);
        }
    }

    internal static byte[] BuildRemoteCallCode(
        nint loadLibrary,
        nint getLastError,
        nuint path,
        nuint result,
        nuint done)
    {
        var assembler = new Assembler(64);
        var spin = assembler.CreateLabel();

        // 显式清除方向标志，防止被劫持线程恰好停在置位 DF 的指令上而违背 Windows x64 ABI。
        assembler.cld();
        assembler.sub(rsp, 0x20);
        assembler.mov(rcx, (ulong)path);
        assembler.xor(edx, edx);
        assembler.mov(r8d, LoadWithAlteredSearchPath);
        assembler.mov(rax, (ulong)loadLibrary);
        assembler.call(rax);
        assembler.mov(rdx, (ulong)result);
        assembler.mov(__qword_ptr[rdx], rax);
        assembler.mov(rax, (ulong)getLastError);
        assembler.call(rax);
        assembler.mov(rdx, (ulong)result);
        assembler.mov(__dword_ptr[rdx + 8], eax);
        assembler.mov(rdx, (ulong)done);
        assembler.mov(eax, 1);
        assembler.mov(__dword_ptr[rdx], eax);
        assembler.Label(ref spin);
        assembler.pause();
        assembler.jmp(spin);

        using var stream = new MemoryStream();
        assembler.Assemble(new StreamCodeWriter(stream), 0);
        return stream.ToArray();
    }

    private static byte[] EncodeNullTerminatedUnicode(string path)
    {
        var bytes = new byte[Encoding.Unicode.GetByteCount(path) + sizeof(char)];
        Encoding.Unicode.GetBytes(path, bytes);
        return bytes;
    }

    private static unsafe nuint Allocate(HANDLE process, nuint size, PAGE_PROTECTION_FLAGS protection) =>
        (nuint)PInvoke.VirtualAllocEx(
            process,
            null,
            size,
            VIRTUAL_ALLOCATION_TYPE.MEM_COMMIT | VIRTUAL_ALLOCATION_TYPE.MEM_RESERVE,
            protection);

    private static unsafe void Free(HANDLE process, nuint address)
    {
        if (address != 0)
            _ = PInvoke.VirtualFreeEx(process, (void*)address, 0, VIRTUAL_FREE_TYPE.MEM_RELEASE);
    }

    private static GameInjectionResult Failure(int failedIndex, int error, string message, int injectedCount = 0) => new()
    {
        Succeeded = false,
        InjectedCount = injectedCount,
        FailedIndex = failedIndex < 0 ? null : failedIndex,
        Win32Error = error > 0 ? error : null,
        Error = message,
    };
}
