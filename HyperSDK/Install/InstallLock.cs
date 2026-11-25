using System.IO.Pipes;

namespace HyperSDK.Install;

internal sealed class InstallLock : IDisposable
{
    private NamedPipeServerStream? _handle;

    private InstallLock(NamedPipeServerStream handle) => _handle = handle;

    internal static InstallLock? TryAcquire(string root)
    {
        var name = "HyperLauncher.Install." + InstallPaths.RootKey(root);
        try
        {
            // 管道由进程持有，退出时由系统释放，不在游戏中落锁文件。
            return new InstallLock(new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}
