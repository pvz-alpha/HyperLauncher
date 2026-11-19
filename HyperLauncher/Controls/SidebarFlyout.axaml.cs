using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperLauncher.ViewModels;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;

namespace HyperLauncher.Controls;

/// <summary>
/// 右侧媒体栏的顶层弹层；弹层独立于主按钮指针事件，避免鼠标移入浮层时提前关闭。
/// </summary>
public partial class SidebarFlyout : UserControl
{
    public static readonly StyledProperty<SidebarItem?> ItemProperty =
        AvaloniaProperty.Register<SidebarFlyout, SidebarItem?>(nameof(Item));

    private CancellationTokenSource? _imageLoads;
    private bool _attached;
    private readonly Border? _contentRoot;

    public SidebarFlyout()
    {
        InitializeComponent();
        _contentRoot = this.FindControl<Border>("ContentRoot");
        SetModel(SidebarFlyoutModel.From(null));
    }

    public SidebarItem? Item
    {
        get => GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemProperty) Rebuild();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        StartImageLoads();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        CancelImageLoads();
        base.OnDetachedFromVisualTree(e);
    }

    private void Rebuild()
    {
        CancelImageLoads();
        SetModel(SidebarFlyoutModel.From(Item));
        StartImageLoads();
    }

    private void StartImageLoads()
    {
        if (!_attached) return;
        if (_contentRoot?.DataContext is not SidebarFlyoutModel model) return;

        CancelImageLoads();
        _imageLoads = new CancellationTokenSource();
        _ = model.LoadImagesAsync(_imageLoads.Token);
    }

    private void CancelImageLoads()
    {
        if (_imageLoads is null) return;

        _imageLoads.Cancel();
        _imageLoads.Dispose();
        _imageLoads = null;
    }

    private void SetModel(SidebarFlyoutModel model)
    {
        Width = model.PreferredWidth;
        Height = model.PreferredHeight;
        _contentRoot?.DataContext = model;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}

public sealed class SidebarFlyoutModel : ReactiveObject
{
    private readonly MediaFileCache _mediaCache;
    private Bitmap? _picture;

    private SidebarFlyoutModel(
        SidebarItem item,
        ILocalizationService loc,
        MediaFileCache mediaCache,
        ContentLinkService links)
    {
        _mediaCache = mediaCache;
        Channel = item.Media?.Trim() ?? "";
        DisplayType = item.DisplayType ?? SidebarDisplayTypes.Default;
        JumpUrl = item.JumpUrl;
        PictureUrl = item.Pic?.Url;
        PictureDescription = string.IsNullOrWhiteSpace(item.Pic?.Description)
            ? loc["media.scan_qr"]          
            : item.Pic!.Description!.Trim();
        EmptyText = loc["media.no_links"];  

        var labels = new List<SidebarFlyoutLabel>(item.SidebarLabelsOrEmpty.Count);
        foreach (var label in item.SidebarLabelsOrEmpty)
        {
            var content = label.Content?.Trim();
            if (string.IsNullOrEmpty(content) && string.IsNullOrEmpty(label.PicUrl)) continue;
            labels.Add(new SidebarFlyoutLabel(content ?? "", label.JumpUrl, label.PicUrl, label.NeedToken == true, mediaCache));
        }

        Labels = labels;

        Open = ReactiveCommand.CreateFromTask(() => links.OpenAsync(JumpUrl, item.NeedToken == true));
        OpenLabel = ReactiveCommand.CreateFromTask<SidebarFlyoutLabel>(label => links.OpenAsync(label.JumpUrl, label.NeedsToken));
        Open.ThrownExceptions.Subscribe(static ex => Trace.WriteLine($"[media] open failed: {ex}"));
        OpenLabel.ThrownExceptions.Subscribe(static ex => Trace.WriteLine($"[media] open failed: {ex}"));
    }

    public static SidebarFlyoutModel From(SidebarItem? item) =>
        new(
            item ?? new SidebarItem(),
            Resolve<ILocalizationService>(),
            Resolve<MediaFileCache>(),
            Resolve<ContentLinkService>());

    public string Channel { get; }

    public string DisplayType { get; }

    public string? JumpUrl { get; }

    public string? PictureUrl { get; }

    public string PictureDescription { get; }

    public string EmptyText { get; }

    public IReadOnlyList<SidebarFlyoutLabel> Labels { get; }

    public ReactiveCommand<RxVoid, RxVoid> Open { get; }
    public ReactiveCommand<SidebarFlyoutLabel, RxVoid> OpenLabel { get; }

    public bool IsGrid => string.Equals(DisplayType, SidebarDisplayTypes.Grid, StringComparison.Ordinal);

    public bool IsList => !IsGrid;

    public bool HasLabels => Labels.Count > 0;

    public bool HasPicture => !string.IsNullOrWhiteSpace(PictureUrl);

    public bool CanOpen => SafeLink.IsAllowed(JumpUrl);

    public bool IsBare => !HasPicture && !HasLabels;

    public bool HasChannelName => Channel.Length > 0;

    public int GridColumns => Labels.Count switch
    {
        <= 3 => Math.Max(1, Labels.Count),
        4 => 2,
        _ => 3,
    };

    public double PreferredWidth => IsGrid
        ? 20 + (GridColumns * 68)
        : 180;

    public double PreferredHeight
    {
        get
        {
            if (IsGrid)
            {
                var rows = (int)Math.Ceiling(Labels.Count / (double)GridColumns);
                return 20 + (Math.Max(1, rows) * 78);
            }

            if (IsBare) return 46;

            var pictureHeight = HasPicture ? 178 : 0;
            var labelsHeight = HasLabels ? Labels.Count * 30 : 0;
            var gap = HasPicture && HasLabels ? 8 : 0;
            return 16 + pictureHeight + labelsHeight + gap;
        }
    }

    public Bitmap? Picture
    {
        get => _picture;
        private set
        {
            this.RaiseAndSetIfChanged(ref _picture, value);
            this.RaisePropertyChanged(nameof(HasPictureImage));
        }
    }

    public bool HasPictureImage => _picture is not null;

    internal async Task LoadImagesAsync(CancellationToken cancellationToken)
    {

        var picture = await RemoteImage.LoadAsync(_mediaCache, PictureUrl, decodeWidth: 272, cancellationToken)
            .ConfigureAwait(true);

        if (cancellationToken.IsCancellationRequested) return;
        if (picture is not null) Picture = picture;

        foreach (var label in Labels)
        {
            if (cancellationToken.IsCancellationRequested) return;
            await label.LoadThumbnailAsync(cancellationToken).ConfigureAwait(true);
        }
    }

    private static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
}

public sealed class SidebarFlyoutLabel(
    string content,
    string? jumpUrl,
    string? pictureUrl,
    bool needsToken,
    MediaFileCache mediaCache) : ReactiveObject
{
    private readonly MediaFileCache _mediaCache = mediaCache;
    private Bitmap? _thumbnail;

    public string Content { get; } = content;

    public string? JumpUrl { get; } = jumpUrl;

    public string? PictureUrl { get; } = pictureUrl;
    public bool NeedsToken { get; } = needsToken;

    public bool CanOpen => SafeLink.IsAllowed(JumpUrl);

    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            this.RaiseAndSetIfChanged(ref _thumbnail, value);
            this.RaisePropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    internal async Task LoadThumbnailAsync(CancellationToken cancellationToken)
    {
        var bitmap = await RemoteImage.LoadAsync(_mediaCache, PictureUrl, decodeWidth: 72, cancellationToken)
            .ConfigureAwait(true);

        if (bitmap is null || cancellationToken.IsCancellationRequested) return;
        Thumbnail = bitmap;
    }
}
