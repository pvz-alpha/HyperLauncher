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
    private const int ErrorInvalidParameter = 87;
    private const int ErrorBadLength = 24;
    private const int ErrorModNotFound = 126;
    private const int ErrorPartialCopy = 299;
    private const int ErrorTimeout = 1460;

    private static readonly TimeSpan ModuleResolutionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ThreadContextTimeout = TimeSpan.FromSeconds(15);

    public GameInjectionResult Inject(int processId, GameInjectionSettings settings)
    {
        if (settings is null || !settings.Enabled || settings.DllPaths is not { Count: > 0 })
            return GameInjectionResult.Success(0);

        if (processId <= 0)
            return Failure(-1, ErrorInvalidParameter, "进程 ID 无效。");

        var paths = ValidatePaths(settings.DllPaths);
        if (paths.Error is not null)
            return Failure(paths.FailedIndex, ErrorInvalidParameter, paths.Error);

        try
        {
            return settings.Method switch
            {
                InjectionMethod.RemoteThread => InjectRemoteThread(processId, paths.Paths),
                InjectionMethod.ThreadContext => InjectThreadContext(processId, paths.Paths),
                _ => Failure(-1, ErrorInvalidParameter, "不支持的注入方式。"),
            };
        }
        catch (DllNotFoundException ex)
        {
            return Failure(-1, Marshal.GetLastPInvokeError(), ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or IOException)
        {
            return Failure(-1, Marshal.GetLastPInvokeError(), ex.Message);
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

            if (!string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase))
                return ([], i, "只能注入绝对路径的 .dll 文件。");

            if (!File.Exists(fullPath))
                return ([], i, "DLL 文件不存在。");

            if (seen.Add(fullPath)) paths.Add(fullPath);
        }

        return (paths, -1, null);
    }

    private static GameInjectionResult InjectRemoteThread(int processId, IReadOnlyList<string> paths)
    {
        var process = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_CREATE_THREAD |
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_INFORMATION |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_OPERATION |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_READ |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_WRITE,
            false,
            (uint)processId);
        if (process.IsNull)
            return Failure(-1, Marshal.GetLastPInvokeError(), "无法打开目标进程。");
        try
        {
            // Process.Start 返回时 Unity/反作弊模块通常还在初始化；过早创建模块快照会得到
            // ERROR_PARTIAL_COPY (299)。两种注入方式都必须等待同一个 loader 就绪点。
            WaitForLoaderInitialization(processId);

            if (!TryResolveRemoteExport(
                    processId,
                    "LoadLibraryW",
                    out var loadLibrary,
                    out var resolveError))
            {
                return Failure(-1, resolveError, "无法解析目标进程中的 LoadLibraryW。");
            }

            for (var i = 0; i < paths.Count; i++)
            {
                var result = InjectOneRemoteThread(process, loadLibrary, paths[i]);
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
        nint loadLibrary,
        string path)
    {
        var bytes = Encoding.Unicode.GetBytes(path + "\0");
        unsafe
        {
            var remotePath = (nuint)PInvoke.VirtualAllocEx(
                process,
                null,
                (nuint)bytes.Length,
                VIRTUAL_ALLOCATION_TYPE.MEM_COMMIT | VIRTUAL_ALLOCATION_TYPE.MEM_RESERVE,
                PAGE_PROTECTION_FLAGS.PAGE_READWRITE);
            if (remotePath == 0)
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法为 DLL 路径分配远程内存。");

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
                try
                {
                    if (thread.IsNull)
                        return Failure(-1, Marshal.GetLastPInvokeError(), "无法创建远程线程。");

                    var wait = PInvoke.WaitForSingleObject(thread, 30_000);
                    if (wait == WAIT_EVENT.WAIT_TIMEOUT)
                        return Failure(-1, ErrorTimeout, "远程 DLL 加载超时。");
                    if (wait != WAIT_EVENT.WAIT_OBJECT_0)
                        return Failure(-1, Marshal.GetLastPInvokeError(), "等待远程 DLL 加载失败。");

                    if (!PInvoke.GetExitCodeThread(thread, out var module) || module == 0)
                        return Failure(-1, Marshal.GetLastPInvokeError(), "目标进程拒绝加载 DLL。");

                    return GameInjectionResult.Success(1);
                }
                finally
                {
                    if (!thread.IsNull) _ = PInvoke.CloseHandle(thread);
                }
            }
            finally
            {
                _ = PInvoke.VirtualFreeEx(
                    process,
                    (void*)remotePath,
                    0,
                    VIRTUAL_FREE_TYPE.MEM_RELEASE);
            }
        }
    }

    private static GameInjectionResult InjectThreadContext(int processId, IReadOnlyList<string> paths)
    {
        var process = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_INFORMATION |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_OPERATION |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_READ |
            PROCESS_ACCESS_RIGHTS.PROCESS_VM_WRITE,
            false,
            (uint)processId);
        if (process.IsNull)
            return Failure(-1, Marshal.GetLastPInvokeError(), "无法打开目标进程。");
        try
        {
            // 与官方注入器一致，先给 Windows loader 一小段初始化时间，再劫持已有线程。
            WaitForLoaderInitialization(processId);

            if (!TryResolveRemoteExport(
                    processId,
                    "LoadLibraryExW",
                    out var loadLibrary,
                    out var resolveError))
            {
                return Failure(-1, resolveError, "无法解析目标进程中的 LoadLibraryExW。");
            }

            if (!TryResolveRemoteExport(
                    processId,
                    "GetLastError",
                    out var getLastError,
                    out resolveError))
            {
                return Failure(-1, resolveError, "无法解析目标进程中的 GetLastError。");
            }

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
        var thread = OpenFirstThread(processId);
        if (thread.IsNull)
            return Failure(-1, Marshal.GetLastPInvokeError(), "找不到可注入的目标线程。");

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
        var keepRemoteMemory = false;
        var context = (CONTEXT*)NativeMemory.AlignedAlloc((nuint)sizeof(CONTEXT), 16);
        if (context is null)
        {
            _ = RestoreSuspendCount(thread, ref currentSuspendCount, desiredSuspendCount);
            _ = PInvoke.CloseHandle(thread);
            return Failure(-1, Marshal.GetLastPInvokeError(), "无法为目标线程上下文分配对齐内存。");
        }

        CONTEXT original = default;
        try
        {
            context->ContextFlags = CONTEXT_FLAGS.CONTEXT_FULL_AMD64;
            if (!PInvoke.GetThreadContext(thread, context))
                return Failure(-1, Marshal.GetLastPInvokeError(), "无法读取目标线程上下文。");
            original = *context;

            var bytes = Encoding.Unicode.GetBytes(path + "\0");
            var remotePath = (nuint)0;
            var remoteResult = (nuint)0;
            var remoteDone = (nuint)0;
            try
            {
                remotePath = Allocate(process, (nuint)bytes.Length, PAGE_PROTECTION_FLAGS.PAGE_READWRITE);
                remoteResult = Allocate(
                    process,
                    sizeof(ulong) + sizeof(uint),
                    PAGE_PROTECTION_FLAGS.PAGE_READWRITE);
                remoteDone = Allocate(process, sizeof(uint), PAGE_PROTECTION_FLAGS.PAGE_READWRITE);
                if (remotePath == 0 || remoteResult == 0 || remoteDone == 0)
                    return Failure(-1, Marshal.GetLastPInvokeError(), "无法为 ThreadContext 注入分配远程内存。");

                if (!PInvoke.WriteProcessMemory(process, (void*)remotePath, bytes, out var written) ||
                    written != (nuint)bytes.Length)
                    return Failure(-1, Marshal.GetLastPInvokeError(), "无法写入远程 DLL 路径。");

                var shellcode = BuildRemoteCallCode(
                    loadLibrary,
                    getLastError,
                    remotePath,
                    remoteResult,
                    remoteDone);
                var remoteCode = Allocate(process, (nuint)shellcode.Length, PAGE_PROTECTION_FLAGS.PAGE_EXECUTE_READWRITE);
                if (remoteCode == 0)
                    return Failure(-1, Marshal.GetLastPInvokeError(), "无法分配 ThreadContext 代码内存。");

                try
                {
                    if (!PInvoke.WriteProcessMemory(process, (void*)remoteCode, shellcode, out var codeWritten) ||
                        codeWritten != (nuint)shellcode.Length ||
                        !PInvoke.FlushInstructionCache(process, (void*)remoteCode, (nuint)shellcode.Length))
                        return Failure(-1, Marshal.GetLastPInvokeError(), "无法写入 ThreadContext 代码。");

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

                    var completed = WaitForRemoteFlag(process, remoteDone, ThreadContextTimeout);
                    if (!completed)
                    {
                        // 桩仍可能运行，直到外层 finally 成功暂停并恢复上下文前不能释放它。
                        keepRemoteMemory = true;
                        return Failure(-1, ErrorTimeout, "ThreadContext 远程调用超时。");
                    }

                    // 远程桩完成后自旋，重新暂停可安全恢复原始上下文。
                    var suspendedAfterCall = PInvoke.SuspendThread(thread);
                    if (suspendedAfterCall == uint.MaxValue)
                    {
                        keepRemoteMemory = true;
                        return Failure(-1, Marshal.GetLastPInvokeError(), "无法暂停完成后的目标线程。");
                    }
                    currentSuspendCount = checked(suspendedAfterCall + 1);

                    *context = original;
                    if (!PInvoke.SetThreadContext(thread, context))
                    {
                        keepRemoteMemory = true;
                        return Failure(-1, Marshal.GetLastPInvokeError(), "无法恢复目标线程上下文。");
                    }
                    contextHijacked = false;

                    var resultBuffer = new byte[sizeof(ulong) + sizeof(uint)];
                    if (!PInvoke.ReadProcessMemory(process, (void*)remoteResult, resultBuffer, out var resultRead) ||
                        resultRead != (nuint)resultBuffer.Length ||
                        BitConverter.ToUInt64(resultBuffer) == 0)
                    {
                        var remoteError = resultBuffer.Length >= sizeof(ulong) + sizeof(uint)
                            ? BitConverter.ToUInt32(resultBuffer, sizeof(ulong))
                            : 0;
                        return Failure(
                            -1,
                            remoteError > 0 ? checked((int)remoteError) : ErrorInvalidParameter,
                            "目标进程拒绝加载 DLL。");
                    }

                    return GameInjectionResult.Success(1);
                }
                finally
                {
                    if (!keepRemoteMemory)
                        _ = PInvoke.VirtualFreeEx(process, (void*)remoteCode, 0, VIRTUAL_FREE_TYPE.MEM_RELEASE);
                }
            }
            finally
            {
                if (!keepRemoteMemory)
                {
                    Free(process, remotePath);
                    Free(process, remoteResult);
                    Free(process, remoteDone);
                }
            }
        }
        finally
        {
            if (contextHijacked)
            {
                // 超时或异常时桩可能仍在执行，先暂停再恢复原始上下文。
                if (currentSuspendCount == 0)
                {
                    var suspended = PInvoke.SuspendThread(thread);
                    if (suspended != uint.MaxValue)
                        currentSuspendCount = checked(suspended + 1);
                    else
                        keepRemoteMemory = true;
                }

                if (currentSuspendCount > 0)
                {
                    *context = original;
                    if (PInvoke.SetThreadContext(thread, context))
                        contextHijacked = false;
                    else
                        keepRemoteMemory = true;
                }
            }

            if (!contextHijacked)
                _ = RestoreSuspendCount(thread, ref currentSuspendCount, desiredSuspendCount);

            NativeMemory.AlignedFree(context);
            _ = PInvoke.CloseHandle(thread);
        }
    }

    private static HANDLE OpenFirstThread(int processId)
    {
        const int ErrorBadLength = 24;
        HANDLE snapshot = default;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            snapshot = PInvoke.CreateToolhelp32Snapshot(
                CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPTHREAD,
                0);
            if (!snapshot.IsNull && snapshot != (HANDLE)new IntPtr(-1)) break;
            if (Marshal.GetLastPInvokeError() != ErrorBadLength) return default;
        }

        if (snapshot.IsNull || snapshot == (HANDLE)new IntPtr(-1)) return default;

        try
        {
            unsafe
            {
                THREADENTRY32 entry = new() { dwSize = (uint)sizeof(THREADENTRY32) };
                if (!PInvoke.Thread32First(snapshot, ref entry)) return default;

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
                        return thread;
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

    private static bool WaitForRemoteFlag(HANDLE process, nuint address, TimeSpan timeout)
    {
        var started = Stopwatch.GetTimestamp();
        var limit = timeout.TotalSeconds;
        var buffer = new byte[sizeof(uint)];

        unsafe
        {
            while ((double)(Stopwatch.GetTimestamp() - started) / Stopwatch.Frequency < limit)
            {
                if (PInvoke.ReadProcessMemory(process, (void*)address, buffer, out var read) &&
                    read == (nuint)buffer.Length && BitConverter.ToUInt32(buffer) != 0)
                    return true;
                Thread.Sleep(2);
            }
        }

        return false;
    }

    private static bool TryResolveRemoteExport(
        int processId,
        string name,
        out nint address,
        out int error)
    {
        // LoadLibrary* 通常由 KernelBase 实际实现；根据本地 RVA 计算目标进程地址，
        // 不能假定 ASLR 后 kernel32/kernelbase 在所有进程中仍位于同一基址。
        const string moduleName = "kernelbase.dll";
        address = 0;
        error = ErrorModNotFound;

        var module = PInvoke.GetModuleHandle(moduleName);
        if (module.IsNull)
        {
            error = Marshal.GetLastPInvokeError();
            return false;
        }

        var proc = PInvoke.GetProcAddress(module, name);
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

        var rva = localProc - localBase;
        var deadline = Stopwatch.GetTimestamp() +
                       (long)(ModuleResolutionTimeout.TotalSeconds * Stopwatch.Frequency);
        var lastError = ErrorModNotFound;

        while (Stopwatch.GetTimestamp() < deadline)
        {
            var remoteModule = FindRemoteModuleBase(processId, moduleName);
            if (remoteModule != 0)
            {
                address = (nint)(remoteModule + rva);
                error = 0;
                return true;
            }

            var currentError = Marshal.GetLastPInvokeError();
            if (currentError is ErrorPartialCopy or ErrorBadLength or 5)
                lastError = currentError;

            if (!IsProcessAlive(processId))
            {
                error = currentError > 0 ? currentError : ErrorModNotFound;
                return false;
            }

            Thread.Sleep(100);
        }

        error = lastError == ErrorModNotFound ? ErrorTimeout : lastError;
        return false;
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static unsafe nuint FindRemoteModuleBase(int processId, string moduleName)
    {
        const int ErrorBadLength = 24;
        const int SnapshotRetries = 10;
        var flags = CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPMODULE |
                    CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPMODULE32;

        for (var attempt = 0; attempt < SnapshotRetries; attempt++)
        {
            var snapshot = PInvoke.CreateToolhelp32Snapshot(flags, (uint)processId);
            if (snapshot.IsNull || snapshot == (HANDLE)new IntPtr(-1))
            {
                if (Marshal.GetLastPInvokeError() == ErrorBadLength) continue;
                return 0;
            }

            try
            {
                var entry = new MODULEENTRY32 { dwSize = (uint)sizeof(MODULEENTRY32) };
                if (!PInvoke.Module32First(snapshot, ref entry)) return 0;

                do
                {
                    if (ModuleNameEquals(entry.szModule, moduleName))
                        return (nuint)entry.modBaseAddr;
                }
                while (PInvoke.Module32Next(snapshot, ref entry));

                return 0;
            }
            finally
            {
                _ = PInvoke.CloseHandle(snapshot);
            }
        }

        return 0;
    }

    private static bool ModuleNameEquals(
        __CHAR_256 moduleName,
        string expected)
    {
        Span<char> chars = stackalloc char[256];
        var source = moduleName.AsReadOnlySpan();
        var length = 0;
        for (; length < chars.Length && length < source.Length; length++)
        {
            var value = (byte)(sbyte)source[length];
            if (value == 0) break;
            chars[length] = (char)value;
        }

        return chars[..length].Equals(expected.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static void WaitForLoaderInitialization(int processId)
    {
        try
        {
            using var target = Process.GetProcessById(processId);
            var idle = target.WaitForInputIdle(1_000);
            Thread.Sleep(idle ? 50 : 250);
        }
        catch (Exception)
        {
            // 无消息队列的游戏会让 WaitForInputIdle 失败；官方实现同样回退到短暂等待。
            Thread.Sleep(250);
        }
    }

    private static byte[] BuildRemoteCallCode(
        nint loadLibrary,
        nint getLastError,
        nuint path,
        nuint result,
        nuint done)
    {
        var assembler = new Assembler(64);
        var spin = assembler.CreateLabel();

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
        assembler.jmp(spin);

        using var stream = new MemoryStream();
        assembler.Assemble(new StreamCodeWriter(stream), 0);
        return stream.ToArray();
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

    private static GameInjectionResult Failure(int failedIndex, int error, string message) => new()
    {
        Succeeded = false,
        InjectedCount = failedIndex < 0 ? 0 : failedIndex,
        FailedIndex = failedIndex < 0 ? null : failedIndex,
        Win32Error = error > 0 ? error : null,
        Error = message,
    };
}
