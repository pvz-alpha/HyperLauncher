using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using HyperLauncher.Services;
using HyperLauncher.ViewModels.Dialogs;

namespace HyperLauncher.Views.Dialogs;

public partial class ConfirmView : UserControl
{
    private readonly IDialogPlatform _platform;

    public ConfirmView() : this(NullDialogPlatform.Instance) { }

    public ConfirmView(IDialogPlatform platform)
    {
        _platform = platform;
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private async void OnChooseInstallFolder(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: InstallConfirmDetail detail }) return;

        string? start = detail.InstallPath;
        while (start is not null && !Directory.Exists(start)) start = Path.GetDirectoryName(start);
        if (await _platform.PickFolderAsync(detail.BrowseLabel, start) is { } picked && this.IsAttachedToVisualTree())
            await detail.ChooseFolderAsync(picked);
    }
}
