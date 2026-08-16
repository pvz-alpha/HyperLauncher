namespace HyperLauncher.ViewModels.Dialogs;

public interface IDialogPlatform
{

    Task<string?> PickFolderAsync(
        string title,
        string? startAt = null,
        CancellationToken cancellationToken = default);

    void OpenUrl(Uri uri);

    void OpenFolder(string path);

    Task CopyToClipboardAsync(string text, CancellationToken cancellationToken = default);
}

public sealed class NullDialogPlatform : IDialogPlatform
{
    public static readonly NullDialogPlatform Instance = new();

    private NullDialogPlatform()
    {
    }

    public Task<string?> PickFolderAsync(
        string title,
        string? startAt = null,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    public void OpenUrl(Uri uri)
    {
    }

    public void OpenFolder(string path)
    {
    }

    public Task CopyToClipboardAsync(string text, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
