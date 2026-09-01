using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperLauncher.ViewModels;
using HyperSDK.Abstractions;
using ReactiveUI;
using ReactiveUI.Avalonia;

namespace HyperLauncher.Views.Panels;

/// <summary>角色看板视图，负责向 ViewModel 反馈复制和用户交互，不自行拉取角色数据。</summary>
public partial class DashboardPanel : ReactiveUserControl<DashboardViewModel>
{

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026",
        Justification = "ReactiveUI view activation observes IViewFor.ViewModel by expression. " +
                        "The UI assembly is rooted via TrimmerRootAssembly so that property survives trimming.")]
    public DashboardPanel()
    {
        InitializeComponent();

        this.WhenActivated((MultipleDisposable disposables) =>
        {
            if (ViewModel is not { } vm) return;

            vm.CopyUid
                .Where(static uid => !string.IsNullOrEmpty(uid))
                .Subscribe(uid => CopyToClipboard(uid!))
                .DisposeWith(disposables);
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is not DashboardViewModel) DataContext = CreateViewModel();

        base.OnAttachedToVisualTree(e);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private static DashboardViewModel CreateViewModel() =>
        AppHost.IsBuilt
            ? new DashboardViewModel(
                AppHost.Get<IAccountService>(),
                AppHost.Get<IContentService>(),
                AppHost.Get<IGameSelectionService>(),
                AppHost.Get<ILocalizationService>(),
                AppHost.Get<IToastService>(),
                AppHost.Get<IDialogService>())
            : new DashboardViewModel();

    private void CopyToClipboard(string uid)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        _ = clipboard.SetTextAsync(uid);
    }
}
