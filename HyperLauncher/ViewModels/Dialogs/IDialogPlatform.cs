namespace HyperLauncher.ViewModels.Dialogs;

/// <summary>封装对话框 ViewModel 所需的桌面平台操作。</summary>
public interface IDialogPlatform
{

    /// <summary>显示文件夹选择器。</summary>
    Task<string?> PickFolderAsync(
        string title,
        string? startAt = null,
        CancellationToken cancellationToken = default);

    /// <summary>显示文件选择器并返回用户选中的本地路径。</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(
        string title,
        string? startAt = null,
        bool allowMultiple = true,
        CancellationToken cancellationToken = default);

    /// <summary>使用系统默认程序打开 HTTP(S) 地址。</summary>
    void OpenUrl(Uri uri);

    /// <summary>在文件资源管理器中打开文件夹。</summary>
    void OpenFolder(string path);

    /// <summary>把文本写入系统剪贴板。</summary>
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

    public Task<IReadOnlyList<string>> PickFilesAsync(
        string title,
        string? startAt = null,
        bool allowMultiple = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public void OpenUrl(Uri uri)
    {
    }

    public void OpenFolder(string path)
    {
    }

    public Task CopyToClipboardAsync(string text, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
