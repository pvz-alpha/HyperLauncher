using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperLauncher.ViewModels.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Models;

namespace HyperLauncher.Views.Dialogs;

/// <summary>
/// 将对话框请求投射到顶层覆盖层，管理焦点、遮罩、确认框嵌套和当前游戏主题资源。
/// </summary>
public partial class DialogHost : UserControl, IDialogPlatform
{
    private readonly IDialogService _dialogs;
    private readonly ILocalizationService _localization;
    private readonly MultipleDisposable _overlaySizing = [];

    private MultipleDisposable _subscriptions = [];

    private readonly Panel _root;
    private readonly Border _scrim;
    private readonly Panel _modalLayer;
    private readonly ContentControl _content;
    private readonly Border _confirmScrim;
    private readonly Panel _confirmLayer;
    private readonly ContentControl _confirmContent;

    private IDisposable? _activation;
    private DialogViewModelBase? _current;
    private IDisposable? _confirmActivation;
    private ConfirmViewModel? _confirm;

    private IInputElement? _focusBeforeOpen;

    private IInputElement? _focusBeforeConfirm;

    public DialogHost()
    {
        InitializeComponent();

        _root = this.GetControl<Panel>("PART_Root");
        _scrim = this.GetControl<Border>("PART_Scrim");
        _modalLayer = this.GetControl<Panel>("PART_ModalLayer");
        _content = this.GetControl<ContentControl>("PART_Content");
        _confirmScrim = this.GetControl<Border>("PART_ConfirmScrim");
        _confirmLayer = this.GetControl<Panel>("PART_ConfirmLayer");
        _confirmContent = this.GetControl<ContentControl>("PART_Confirm");

        _dialogs = Resolve<IDialogService>();
        _localization = Resolve<ILocalizationService>();
    }

    private static bool SuppressMotion =>
        ReducedMotion.IsRequestedByOs || Resolve<ISettingsService>().Launcher.ReduceMotion;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _subscriptions = [];
        HoistIntoOverlayLayer();

        _root.AddHandler(KeyDownEvent, OnRootKeyDown, RoutingStrategies.Tunnel);
        _root.AddHandler(PointerPressedEvent, OnDialogPointerPressed, RoutingStrategies.Tunnel);
        _scrim.AddHandler(PointerPressedEvent, OnScrimPressed, RoutingStrategies.Tunnel);
        _confirmScrim.AddHandler(PointerPressedEvent, OnConfirmScrimPressed, RoutingStrategies.Tunnel);

        if (_dialogs is DialogService service) service.ConfirmHandler = ConfirmAsync;

        _dialogs.Requests
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(Render)
            .DisposeWith(_subscriptions);

        _localization.LanguageChanged
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(_ => Constrain())
            .DisposeWith(_subscriptions);

        var selection = Resolve<IGameSelectionService>();
        selection.Current
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(game => ApplyGameTheme(game?.Theme))
            .DisposeWith(_subscriptions);

        ApplyGameTheme(selection.CurrentGame?.Theme);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _root.RemoveHandler(KeyDownEvent, OnRootKeyDown);
        _root.RemoveHandler(PointerPressedEvent, OnDialogPointerPressed);
        _scrim.RemoveHandler(PointerPressedEvent, OnScrimPressed);
        _confirmScrim.RemoveHandler(PointerPressedEvent, OnConfirmScrimPressed);

        if (_dialogs is DialogService service && service.ConfirmHandler == ConfirmAsync)
            service.ConfirmHandler = null;

        _subscriptions.Dispose();
        Teardown();
        DropFromOverlayLayer();

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Constrain();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void HoistIntoOverlayLayer()
    {
        if (_root.Parent is not null && !ReferenceEquals(_root.Parent, this)) return;

        var overlay = OverlayLayer.GetOverlayLayer(this);
        if (overlay is null) return;

        Content = null;
        overlay.Children.Add(_root);

        overlay.GetObservable(BoundsProperty)
            .Subscribe(bounds =>
            {
                _root.Width = bounds.Width;
                _root.Height = bounds.Height;
                Constrain();
            })
            .DisposeWith(_overlaySizing);
    }

    private void DropFromOverlayLayer()
    {
        _overlaySizing.Clear();

        if (_root.Parent is OverlayLayer overlay)
        {
            overlay.Children.Remove(_root);
            _root.Width = double.NaN;
            _root.Height = double.NaN;
            Content = _root;
        }
    }

    private void Constrain()
    {
        var available = TopLevel.GetTopLevel(this)?.Bounds.Height ?? 0;
        if (available <= 0) available = _root.Bounds.Height;
        if (available <= 0) return;

        var cap = Math.Max(240, available - 96);
        _content.MaxHeight = cap;
        _confirmContent.MaxHeight = cap;
    }

    private void Render(DialogRequest? request)
    {
        if (request is null)
        {
            Close();
            return;
        }

        var viewModel = CreateViewModel(request.Dialog, request.Parameter);
        if (viewModel is null)
        {
            Close();
            return;
        }

        if (_current is null)
            _focusBeforeOpen = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();

        Teardown();

        _current = viewModel;
        _activation = viewModel.Activator.Activate();

        var view = CreateView(viewModel);
        view.DataContext = viewModel;

        _content.Content = view;
        _root.IsVisible = true;
        _scrim.IsVisible = true;
        _modalLayer.IsVisible = true;
        Constrain();

        PlayEnter(_content);
        FocusInto(_modalLayer);
    }

    private void Close()
    {
        Teardown();

        _modalLayer.IsVisible = false;
        _scrim.IsVisible = false;
        _root.IsVisible = true;

        var restore = _focusBeforeOpen;
        _focusBeforeOpen = null;
        if (restore is { } target && target.Focusable) target.Focus();
    }

    private void Teardown()
    {
        _content.Content = null;
        _activation?.Dispose();
        _activation = null;
        (_current as IDisposable)?.Dispose();
        _current = null;
    }

    private Task<bool> ConfirmAsync(ConfirmRequest request)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() => ShowConfirm(request, answer));
        return answer.Task;
    }

    private void ShowConfirm(ConfirmRequest request, TaskCompletionSource<bool> answer)
    {

        if (_confirm is not null)
        {
            answer.TrySetResult(false);
            return;
        }

        var viewModel = new ConfirmViewModel(
            _dialogs,
            _localization,
            request.Title,
            request.Message,
            request.ConfirmLabel,
            request.CancelLabel,
            result =>
            {
                answer.TrySetResult(result);
                CloseConfirm();
            },
            request.Destructive,
            request.Detail,
            request.CanConfirm);

        _confirm = viewModel;
        _confirmActivation = viewModel.Activator.Activate();
        _focusBeforeConfirm = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();

        var view = new ConfirmView { DataContext = viewModel };
        _confirmContent.Content = view;
        _root.IsVisible = true;
        _confirmScrim.IsVisible = true;
        _confirmLayer.IsVisible = true;
        Constrain();

        PlayEnter(_confirmContent);
        FocusInto(_confirmLayer);
    }

    private void CloseConfirm()
    {
        _confirmContent.Content = null;
        _confirmActivation?.Dispose();
        _confirmActivation = null;
        _confirm = null;

        _confirmLayer.IsVisible = false;
        _confirmScrim.IsVisible = false;
        _root.IsVisible = true;

        var restore = _focusBeforeConfirm;
        _focusBeforeConfirm = null;

        if (restore is { Focusable: true, IsEffectivelyVisible: true })
            restore.Focus(NavigationMethod.Pointer);
        else if (_current is not null)
            FocusInto(_modalLayer);
    }

    private void OnRootKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        if (_confirm is not null)
        {
            if (_confirm.AllowLightDismiss) _confirm.RequestClose();
            e.Handled = true;
            return;
        }

        if (_current is { AllowLightDismiss: true } dialog)
        {
            dialog.RequestClose();
            e.Handled = true;
        }
    }

    private void ApplyGameTheme(GameTheme? theme)
    {
        var suffix = theme switch
        {
            GameTheme.Arknights => "Arknights",
            GameTheme.Popucom => "Popucom",
            _ => "Endfield",
        };

        CopyResource("HlAccentBrush", $"HlAccent{suffix}Brush");
        CopyResource("HlAccentHoverBrush", $"HlAccent{suffix}HoverBrush");
        CopyResource("HlAccentPressedBrush", $"HlAccent{suffix}PressedBrush");
        CopyResource("HlAccentSubtleBrush", $"HlAccent{suffix}SubtleBrush");
        CopyResource("HlSuccessBrush", $"HlAccent{suffix}Brush");
        CopyResource("HlProgressFillBrush", $"HlAccent{suffix}Brush");

        CopyResource("HlAccentColor", $"HlAccent{suffix}Color");
        CopyResource("HlAccentHoverColor", $"HlAccent{suffix}HoverColor");
        CopyResource("HlAccentPressedColor", $"HlAccent{suffix}PressedColor");
        CopyResource("HlAccentSubtleColor", $"HlAccent{suffix}SubtleColor");
    }

    private void CopyResource(string targetKey, string sourceKey)
    {
        if (Application.Current?.TryFindResource(sourceKey, out var resource) != true || resource is null)
            return;

        _root.Resources[targetKey] = resource;
    }

    private void OnDialogPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_root).Properties.IsLeftButtonPressed) return;

        var combo = e.Source as ComboBox ??
                    (e.Source as Visual)?.GetVisualAncestors().OfType<ComboBox>().FirstOrDefault();
        if (combo is not { IsEffectivelyEnabled: true, IsDropDownOpen: false }) return;

        // 透明模态窗口中的 ComboBox 首次按下只会取得焦点，显式打开以保持单击语义。
        combo.Focus(NavigationMethod.Pointer);
        combo.IsDropDownOpen = true;
        e.Handled = true;
    }

    private void OnScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_confirm is not null) return;
        if (_current is not { AllowLightDismiss: true } dialog) return;

        dialog.RequestClose();
        e.Handled = true;
    }

    private void OnConfirmScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_confirm is not { AllowLightDismiss: true } confirm) return;

        confirm.RequestClose();
        e.Handled = true;
    }

    private void PlayEnter(Control target)
    {
        var scale = new ScaleTransform(1, 1);
        target.RenderTransform = scale;

        if (SuppressMotion)
        {
            target.Opacity = 1;
            return;
        }

        var duration = Resource<TimeSpan>("HlDurationPanel") ?? TimeSpan.FromMilliseconds(250);
        var easing = FindResource("HlEaseStandard") as Easing ?? new SplineEasing(0.4, 0, 0.2, 1);
        var from = Resource<double>("HlModalEnterScale") ?? 0.95;

        scale.ScaleX = from;
        scale.ScaleY = from;
        scale.Transitions =
        [
            new DoubleTransition { Property = ScaleTransform.ScaleXProperty, Duration = duration, Easing = easing },
            new DoubleTransition { Property = ScaleTransform.ScaleYProperty, Duration = duration, Easing = easing },
        ];

        target.Opacity = 0;

        Dispatcher.UIThread.Post(
            () =>
            {
                target.Opacity = 1;
                scale.ScaleX = 1;
                scale.ScaleY = 1;
            },
            DispatcherPriority.Render);
    }

    private object? FindResource(string key) => this.TryFindResource(key, out var value) ? value : null;

    private T? Resource<T>(string key) where T : struct => FindResource(key) is T value ? value : null;

    private static void FocusInto(InputElement layer)
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                InputElement? closeGlyph = null;

                foreach (var candidate in layer.GetVisualDescendants().OfType<InputElement>())
                {
                    if (!candidate.Focusable || !candidate.IsEffectivelyEnabled || !candidate.IsEffectivelyVisible)
                        continue;

                    if (candidate.Classes.Contains("dialog-close"))
                    {
                        closeGlyph ??= candidate;
                        continue;
                    }

                    // 初始焦点只用于把键盘导航限制在弹层内，不应在鼠标打开弹窗时显示选择框。
                    candidate.Focus(NavigationMethod.Pointer);
                    return;
                }

                (closeGlyph ?? layer).Focus(NavigationMethod.Pointer);
            },
            DispatcherPriority.Input);
    }

    private DialogViewModelBase? CreateViewModel(AppDialog dialog, object? parameter) => dialog switch
    {
        AppDialog.LauncherSettings => new LauncherSettingsViewModel(
            _dialogs,
            _localization,
            Resolve<ISettingsService>(),
            Resolve<IDownloadCacheService>(),
            Resolve<MediaFileCache>(),
            Resolve<DiskResponseCache>(),
            Resolve<BootstrapContext>(),
            this,
            Resolve<IRunAtLoginService>(),
            Resolve<IToastService>()),

        AppDialog.GameSettings => new GameSettingsViewModel(
            _dialogs,
            _localization,
            Resolve<ISettingsService>(),
            Resolve<IGameSelectionService>(),
            Resolve<IGameCatalogService>(),
            Resolve<IGameRegistry>(),
            Resolve<IGameActionService>(),
            Resolve<LauncherShortcutService>(),
            Resolve<IToastService>(),
            Resolve<IChannelSwitchService>(),
            this,
            Resolve<RunningGameGuard>(),
            parameter as string),

        AppDialog.InjectionSettings => new InjectionSettingsViewModel(
            _dialogs,
            _localization,
            Resolve<ISettingsService>(),
            Resolve<IGameSelectionService>(),
            Resolve<IGameCatalogService>(),
            this,
            parameter as string),

        AppDialog.PersonalCenter => new PersonalCenterViewModel(
            _dialogs,
            _localization,
            Resolve<IAccountService>(),
            Resolve<IContentService>(),
            Resolve<IGameSelectionService>(),
            Resolve<IToastService>(),
            this,
            Resolve<ISettingsService>()),

        AppDialog.Login or AppDialog.UserCenter => new LoginViewModel(
            _dialogs,
            _localization,
            Resolve<RegionalAccountService>().Active,
            Resolve<IToastService>(),
            this,
            Resolve<ISettingsService>().Launcher.Publisher),

        AppDialog.AccountRestricted when parameter is AccountRestriction restriction => new AccountRestrictionViewModel(
            _dialogs,
            _localization,
            Resolve<IAccountService>(),
            restriction),

        AppDialog.MessageCenter => new MessageCenterViewModel(
            _dialogs,
            _localization,
            Resolve<IContentService>(),
            Resolve<ContentLinkService>()),

        AppDialog.SingleEnt => new SingleEntViewModel(
            _dialogs,
            _localization,
            Resolve<IContentService>(),
            Resolve<IAccountService>(),
            this,
            parameter as SingleEnt),

        AppDialog.MicrocodeNotice => new MicrocodeNoticeViewModel(
            _dialogs,
            _localization,
            Resolve<IMicrocodeService>(),
            Resolve<IHardwareInfo>(),
            Resolve<ISettingsService>(),
            this),

        AppDialog.IntegrityCheck => new IntegrityCheckViewModel(
            _dialogs,
            _localization,
            Resolve<IIntegrityService>(),
            Resolve<IGameSelectionService>(),
            Resolve<IGameRegistry>(),
            Resolve<IToastService>(),
            Resolve<RunningGameGuard>(),
            AsIntegrityRequest(parameter)),

        AppDialog.About => new AboutViewModel(
            _dialogs,
            _localization,
            Resolve<BootstrapContext>(),
            this),

        _ => null,
    };

    private static IntegrityCheckRequest? AsIntegrityRequest(object? parameter) => parameter switch
    {
        IntegrityCheckRequest request => request,
        _ => null,
    };

    private static Control CreateView(DialogViewModelBase viewModel) => viewModel switch
    {
        LauncherSettingsViewModel => new LauncherSettingsView(),
        GameSettingsViewModel => new GameSettingsView(),
        InjectionSettingsViewModel => new InjectionSettingsView(),
        PersonalCenterViewModel => new PersonalCenterView(),
        LoginViewModel => new LoginView(),
        MessageCenterViewModel => new MessageCenterView(),
        SingleEntViewModel => new SingleEntView(),
        MicrocodeNoticeViewModel => new MicrocodeNoticeView(),
        IntegrityCheckViewModel => new IntegrityCheckView(),
        AboutViewModel => new AboutView(),
        ConfirmViewModel => new ConfirmView(),
        AccountRestrictionViewModel => new AccountRestrictionView(),
        _ => throw new NotSupportedException($"No view is registered for {viewModel.GetType().Name}."),
    };

    public async Task<string?> PickFolderAsync(
        string title,
        string? startAt = null,
        CancellationToken cancellationToken = default)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanPickFolder) return null;

        IStorageFolder? start = null;
        if (!string.IsNullOrWhiteSpace(startAt))
        {
            try
            {
                start = await storage.TryGetFolderFromPathAsync(startAt).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[dialogs] start folder '{startAt}' rejected: {ex.Message}");
            }
        }

        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
        }).ConfigureAwait(true);

        return picked.Count == 0 ? null : picked[0].TryGetLocalPath();
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync(
        string title,
        string? startAt = null,
        bool allowMultiple = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanOpen) return [];

        IStorageFolder? start = null;
        if (!string.IsNullOrWhiteSpace(startAt))
        {
            try
            {
                // StorageProvider 的建议目录只接受文件夹，安装路径正好可作为 DLL 选择器的起点。
                start = await storage.TryGetFolderFromPathAsync(startAt).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[dialogs] start folder '{startAt}' rejected: {ex.Message}");
            }
        }

        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = allowMultiple,
            SuggestedStartLocation = start,
            FileTypeFilter =
            [
                new FilePickerFileType(title) { Patterns = ["*.dll"] },
            ],
        }).ConfigureAwait(true);

        cancellationToken.ThrowIfCancellationRequested();

        return [.. picked
            .Select(file => file.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public Task<AccountSecurityProof?> VerifyAccountAsync(AccountSecurityChallenge challenge, CancellationToken cancellationToken) =>
        TopLevel.GetTopLevel(this) is Window owner
            ? AccountVerificationWindow.VerifyAsync(owner, _localization, Resolve<BootstrapContext>().DataDirectory,
                challenge, cancellationToken)
            : Task.FromResult<AccountSecurityProof?>(null);

    public Task OpenAccountPageAsync(Uri uri) => Resolve<ContentLinkService>().OpenAsync(uri.AbsoluteUri, needsToken: true);

    public void OpenUrl(Uri uri) => SafeLink.Open(uri);

    public void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[dialogs] could not reveal {path}: {ex.Message}");
        }
    }

    public async Task CopyToClipboardAsync(string text, CancellationToken cancellationToken = default)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        await clipboard.SetTextAsync(text).ConfigureAwait(true);
    }

    private static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
}
