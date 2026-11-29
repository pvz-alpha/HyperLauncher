using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HyperSDK.Install;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace HyperSDK.Games;

/// <summary>
/// 复制终末地游戏目录中的 PlatformProcess.exe 为启动器同目录的 Games.exe，
/// 以挂起的 Games.exe 作为 PROC_THREAD_ATTRIBUTE_PARENT_PROCESS 父进程启动游戏；
/// 游戏运行期间保持 Games.exe 挂起，直到游戏退出或启动器退出时再终止并回收。
/// </summary>
internal static class GamesExeParentLauncher
{
    private const string PlatformProcessFileName = "PlatformProcess.exe";
    private const string GamesExeFileName = "Games.exe";
    private const nuint ProcThreadAttributeParentProcess = 0x0002_0000;

    internal static string DefaultLauncherDirectory =>
        Path.GetDirectoryName(Environment.ProcessPath) is { Length: > 0 } dir
            ? dir
            : AppContext.BaseDirectory;

    internal static string? ResolvePlatformProcessPath(string workingDirectory, string? installPath)
    {
        if (TryCandidate(workingDirectory, out var found)) return found;
        if (!string.IsNullOrWhiteSpace(installPath))
        {
            if (!string.Equals(installPath, workingDirectory, StringComparison.OrdinalIgnoreCase) &&
                TryCandidate(installPath, out found))
                return found;

            // 兼容用户将 PlatformProcess.exe 放置在安装目录上一级同级位置的情况。
            if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(installPath)) is { Length: > 0 } parent &&
                TryCandidate(parent, out found))
                return found;
        }

        return null;
    }

    internal static string StageGamesExe(string sourcePlatformProcessPath, string launcherDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePlatformProcessPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(launcherDirectory);

        Directory.CreateDirectory(launcherDirectory);
        var targetPath = Path.Combine(launcherDirectory, GamesExeFileName);

        // 内容一致时直接复用已有副本，避免重复写入或触发额外文件占用。
        if (File.Exists(targetPath) && FilesHaveSameContent(sourcePlatformProcessPath, targetPath))
            return targetPath;

        var tempPath = Path.Combine(launcherDirectory, $"{GamesExeFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(sourcePlatformProcessPath, tempPath, overwrite: true);
            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    internal static unsafe (Process GameProcess, IDisposable ParentHost) Start(
        string sourcePlatformProcessPath,
        string launcherDirectory,
        string executable,
        string workingDirectory,
        GameCommandLine commandLine,
        bool detachChildConsole = false)
    {
        var gamesExePath = StageGamesExe(sourcePlatformProcessPath, launcherDirectory);

        // 以挂起且无窗口方式启动 Games.exe，只建立有效父进程内核对象，不执行其用户态代码也不依赖游戏目录 DLL。
        STARTUPINFOW parentSi = new() { cb = (uint)sizeof(STARTUPINFOW) };
        PROCESS_INFORMATION parentPi = default;
        fixed (char* parentApp = gamesExePath)
        fixed (char* parentDir = launcherDirectory)
        {
            if (!PInvoke.CreateProcess(
                    parentApp,
                    null,
                    null,
                    null,
                    false,
                    PROCESS_CREATION_FLAGS.CREATE_SUSPENDED | PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW,
                    null,
                    parentDir,
                    &parentSi,
                    &parentPi))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }

        _ = PInvoke.CloseHandle(parentPi.hThread);
        var parentHost = new SuspendedParentHost(parentPi.hProcess);
        var handoffSucceeded = false;

        try
        {
            nuint attributeListSize = 0;
            _ = PInvoke.InitializeProcThreadAttributeList(default, 1, 0, &attributeListSize);
            if (attributeListSize == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var attributeBuffer = NativeMemory.AllocZeroed(attributeListSize);
            var attributeList = new LPPROC_THREAD_ATTRIBUTE_LIST(attributeBuffer);
            var listInitialized = false;
            try
            {
                if (!PInvoke.InitializeProcThreadAttributeList(attributeList, 1, 0, &attributeListSize))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                listInitialized = true;

                var parentHandle = parentPi.hProcess;
                if (!PInvoke.UpdateProcThreadAttribute(
                        attributeList,
                        0,
                        ProcThreadAttributeParentProcess,
                        &parentHandle,
                        (nuint)sizeof(HANDLE),
                        null,
                        null))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }

                // CreateProcessW 要求 lpCommandLine 指向可写缓冲，保留完整的程序路径和所有启动参数。
                var commandBuffer = new char[commandLine.FullCommandLine.Length + 1];
                commandLine.FullCommandLine.CopyTo(commandBuffer);

                STARTUPINFOEXW childSi = default;
                childSi.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);
                childSi.lpAttributeList = attributeList;
                PROCESS_INFORMATION childPi = default;

                var childFlags = PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT;
                if (detachChildConsole) childFlags |= PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW;

                fixed (char* childApp = executable)
                fixed (char* childCmd = commandBuffer)
                fixed (char* childDir = workingDirectory)
                {
                    if (!PInvoke.CreateProcess(
                            childApp,
                            childCmd,
                            null,
                            null,
                            false,
                            childFlags,
                            null,
                            childDir,
                            (STARTUPINFOW*)&childSi,
                            &childPi))
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    }
                }

                try
                {
                    // 在关闭 childPi.hProcess 前先按 PID 关联托管 Process，避免 PID 复用窗口。
                    var gameProcess = Process.GetProcessById(checked((int)childPi.dwProcessId));
                    // 仅在游戏子进程创建完成后把 Games.exe 纳入 Kill-on-Close 作业对象：
                    // 游戏本身不在作业内，而启动器即使异常崩溃也会由内核自动清理挂起的 Games.exe。
                    parentHost.AttachKillOnCloseJob();
                    handoffSucceeded = true;
                    return (gameProcess, parentHost);
                }
                catch
                {
                    _ = PInvoke.TerminateProcess(childPi.hProcess, 1);
                    throw;
                }
                finally
                {
                    _ = PInvoke.CloseHandle(childPi.hThread);
                    _ = PInvoke.CloseHandle(childPi.hProcess);
                }
            }
            finally
            {
                if (listInitialized) PInvoke.DeleteProcThreadAttributeList(attributeList);
                NativeMemory.Free(attributeBuffer);
            }
        }
        finally
        {
            if (!handoffSucceeded) parentHost.Dispose();
        }
    }

    private static bool TryCandidate(string directory, out string path)
    {
        var candidate = Path.Combine(directory, PlatformProcessFileName);
        if (DurableFile.Exists(candidate))
        {
            path = LongPath.Full(candidate);
            return true;
        }

        path = string.Empty;
        return false;
    }

    private static bool FilesHaveSameContent(string firstPath, string secondPath)
    {
        try
        {
            var firstInfo = new FileInfo(firstPath);
            var secondInfo = new FileInfo(secondPath);
            if (!firstInfo.Exists || !secondInfo.Exists || firstInfo.Length != secondInfo.Length)
                return false;

            Span<byte> firstHash = stackalloc byte[SHA256.HashSizeInBytes];
            Span<byte> secondHash = stackalloc byte[SHA256.HashSizeInBytes];
            using (var first = File.OpenRead(firstPath))
                SHA256.HashData(first, firstHash);
            using (var second = File.OpenRead(secondPath))
                SHA256.HashData(second, secondHash);

            return firstHash.SequenceEqual(secondHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class SuspendedParentHost(HANDLE process) : IDisposable
    {
        private nint _process = (nint)process;
        private nint _job;

        public unsafe void AttachKillOnCloseJob()
        {
            var processHandle = (HANDLE)Volatile.Read(ref _process);
            if (processHandle.IsNull || Volatile.Read(ref _job) != 0) return;

            var job = PInvoke.CreateJobObject(null, (PCWSTR)null);
            if (job.IsNull) return;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                },
            };

            if (!PInvoke.SetInformationJobObject(
                    job,
                    JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
                    &info,
                    (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)) ||
                !PInvoke.AssignProcessToJobObject(job, processHandle))
            {
                _ = PInvoke.CloseHandle(job);
                return;
            }

            if (Interlocked.CompareExchange(ref _job, (nint)job, 0) != 0)
                _ = PInvoke.CloseHandle(job);
        }

        public void Dispose()
        {
            var rawProcess = Interlocked.Exchange(ref _process, 0);
            if (rawProcess != 0)
            {
                var handle = (HANDLE)rawProcess;
                _ = PInvoke.TerminateProcess(handle, 0);
                _ = PInvoke.WaitForSingleObject(handle, 2_000);
                _ = PInvoke.CloseHandle(handle);
            }

            var rawJob = Interlocked.Exchange(ref _job, 0);
            if (rawJob != 0)
                _ = PInvoke.CloseHandle((HANDLE)rawJob);
        }
    }
}
