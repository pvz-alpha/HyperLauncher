using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace HyperSDK.Install;

/// <summary>在链接了 hdiff.lib 的 Native AOT 程序中应用原生差分。</summary>
public sealed partial class NativeHdiffPatchApplier : IPatchApplier
{
    private readonly ManagedSingleStreamPatchApplier _managed = new();

    public string Name => RuntimeFeature.IsDynamicCodeSupported ? _managed.Name : "hdiff";

    public bool CanApply(PatchDescriptor descriptor) =>
        RuntimeFeature.IsDynamicCodeSupported ? _managed.CanApply(descriptor) :
        descriptor.BaseSize >= 0 && descriptor.TargetSize >= 0 && descriptor.PatchSize >= 0 &&
        PatchFormats.Detect(descriptor.PatchPath) is PatchFormat.HDiffSingleCompressed or PatchFormat.HDiff or PatchFormat.HDiffWindow;

    public Task<PatchResult> ApplyAsync(
        PatchDescriptor descriptor, string outputPath, IProgress<long>? bytesDelta, CancellationToken ct) =>
        RuntimeFeature.IsDynamicCodeSupported ? _managed.ApplyAsync(descriptor, outputPath, bytesDelta, ct) :
        Task.Run(() => ApplyNative(descriptor, outputPath, bytesDelta, ct), ct);

    private static unsafe PatchResult ApplyNative(
        PatchDescriptor descriptor, string outputPath, IProgress<long>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var destination = LongPath.Full(outputPath);
        var temporary = descriptor.WriteToPatchDirectory ? destination :
            destination + ".patching-" + Guid.CreateVersion7().ToString("N");
        DurableFile.EnsureDirectory(Path.GetDirectoryName(temporary));

        var callback = new ProgressCallback(progress, ct);
        var handle = GCHandle.Alloc(callback);
        var wrote = false;
        var applied = false;
        try
        {
            var result = ApplyFile(LongPath.Io(descriptor.BasePath), LongPath.Io(descriptor.PatchPath),
                LongPath.Io(temporary), descriptor.BaseSize, descriptor.PatchSize, descriptor.TargetSize,
                &ReportProgress, GCHandle.ToIntPtr(handle));
            wrote = result == NativeResult.Applied;
            callback.Failure?.Throw();
            ct.ThrowIfCancellationRequested();

            if (result == NativeResult.Unsupported)
                return PatchResult.Rejected("The HDiffPatch format or compression is not supported.");
            if (!wrote) return PatchResult.Rejected("HDiffPatch could not apply the native patch.");

            if (!descriptor.WriteToPatchDirectory)
                File.Move(LongPath.Io(temporary), LongPath.Io(destination), overwrite: true);
            applied = true;
            return PatchResult.Success;
        }
        catch (IOException ex)
        {
            return PatchResult.Rejected(ex.Message);
        }
        finally
        {
            handle.Free();
            if (wrote && !applied) DurableFile.TryDelete(temporary);
        }
    }

    private sealed class ProgressCallback(IProgress<long>? progress, CancellationToken token)
    {
        public ExceptionDispatchInfo? Failure { get; set; }

        public bool Report(long bytes)
        {
            if (token.IsCancellationRequested) return false;
            if (bytes > 0) progress?.Report(bytes);
            return !token.IsCancellationRequested;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReportProgress(nint context, long bytes)
    {
        var callback = (ProgressCallback)GCHandle.FromIntPtr(context).Target!;
        try
        {
            return callback.Report(bytes) ? 1 : 0;
        }
        catch (Exception ex)
        {
            // 回调通过返回值停止原生读写，托管异常在调用返回后重新抛出。
            callback.Failure = ExceptionDispatchInfo.Capture(ex);
            return 0;
        }
    }

    private enum NativeResult
    {
        Applied = 0,
        Unsupported = 1,
        Failed = 2,
    }

    [LibraryImport("hdiff", EntryPoint = "hdiff_apply", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial NativeResult ApplyFile(
        string oldPath, string diffPath, string outputPath, long oldSize, long diffSize, long outputSize,
        delegate* unmanaged[Cdecl]<nint, long, int> report, nint context);
}
