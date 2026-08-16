namespace HyperSDK.Install;

public sealed class NotSupportedPatchApplier : IPatchApplier
{
    public static NotSupportedPatchApplier Instance { get; } = new();

    public string Name => "none";

    public bool CanApply(PatchDescriptor descriptor) => false;

    public Task<PatchResult> ApplyAsync(
        PatchDescriptor descriptor, string outputPath, IProgress<long>? bytesDelta, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ct.ThrowIfCancellationRequested();

        var format = PatchFormats.Detect(descriptor.PatchPath);
        return Task.FromResult(PatchResult.Rejected(
            $"no patch applier is configured (delta format: {format}); falling back to a full download"));
    }
}
