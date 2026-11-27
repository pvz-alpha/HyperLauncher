using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using HyperLauncher.Services.Content;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperLauncher.ViewModels.Dialogs;

namespace HyperLauncher.Views.Dialogs.Confirmations;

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

    private void OnOpenProtocolDocument(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProtocolDocument document })
            SafeLink.Open(document.Link);
    }

    private async void OnOpenPurchasePage(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PurchaseLinkDetail detail } button) return;
        button.IsEnabled = false;
        try { await detail.OpenAsync(); }
        finally { button.IsEnabled = true; }
    }

    private async void OnChooseInstallFolder(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: InstallConfirmDetail detail }) return;

        string? start = detail.InstallPath;
        while (start is not null && !Directory.Exists(start)) start = Path.GetDirectoryName(start);
        if (await _platform.PickFolderAsync(detail.BrowseLabel, start) is { } picked && this.IsAttachedToVisualTree())
            await detail.ChooseFolderAsync(picked);
    }
}
