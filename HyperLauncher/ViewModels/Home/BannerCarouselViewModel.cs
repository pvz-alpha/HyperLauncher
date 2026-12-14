using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HyperLauncher.Controls.Rendering;
using HyperLauncher.Presentation;
using HyperLauncher.Services.Content;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Models;

namespace HyperLauncher.ViewModels.Home;

/// <summary>
/// 首页轮播图的索引、预加载与自动推进状态；目标图片未就绪时保留当前帧。
/// </summary>
public sealed class BannerCarouselViewModel : ViewModelBase
{
    private readonly IContentService _content;
    private readonly MediaFileCache _mediaCache;
    private readonly ISettingsService _settings;
    private readonly ILocalizationService _localization;

    private DispatcherTimer? _autoplay;
    private TimeSpan _autoplayInterval = TimeSpan.FromSeconds(10);
    private BannerStrings _strings;
    private BannerFrame? _currentFrame;
    private int _selectedIndex = -1;
    private bool _isActivated;
    private bool _isPointerOver;
    private bool _isWindowShown = true;
    private bool _reduceMotion;
    private bool _isTransitionReversed;

    public BannerCarouselViewModel()
        : this(
            Resolve<IContentService>(),
            Resolve<MediaFileCache>(),
            Resolve<ISettingsService>(),
            Resolve<ILocalizationService>(),
            Resolve<ContentLinkService>())
    {
    }

    public BannerCarouselViewModel(
        IContentService content,
        MediaFileCache mediaCache,
        ISettingsService settings,
        ILocalizationService localization,
        ContentLinkService links)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(mediaCache);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(localization);

        _content = content;
        _mediaCache = mediaCache;
        _settings = settings;
        _localization = localization;
        _strings = new BannerStrings(localization);
        _reduceMotion = Motion.IsReduced(settings.Launcher.ReduceMotion);

        Next = ReactiveCommand.Create(() => Step(1));
        Previous = ReactiveCommand.Create(() => Step(-1));
        Select = ReactiveCommand.Create<BannerSlide?>(slide =>
        {
            if (slide is not null)
            {
                var index = Slides.IndexOf(slide);
                SelectIndex(
                    index,
                    restartAutoplay: true,
                    reverse: _selectedIndex >= 0 && index < _selectedIndex);
            }
        });
        Open = ReactiveCommand.CreateFromTask(() => CurrentFrame is { } frame
            ? links.OpenAsync(frame.JumpUrl, frame.NeedsToken)
            : Task.CompletedTask);

        this.WhenActivated(disposables =>
        {

            (string AppCode, string Language, LauncherRegion Publisher) source = default;
            IReadOnlyList<Banner> previous = [];
            var imagesReady = true;
            _content.Updates
                .ObserveOn(AvaloniaScheduler.Instance)
                .Where(update => update == _content.CurrentUpdate)
                .Select(update =>
                {
                    var identity = (update.AppCode, update.Language, update.Publisher);
                    var banners = update.Content?.Banners.Take(LauncherImageSet.MaxVisibleBanners).ToArray() ?? [];
                    var gameChanged = identity != source;
                    if (gameChanged)
                    {
                        source = identity;
                        previous = [];
                        imagesReady = true;
                        ApplySlides([]);
                    }

                    var unchanged = !gameChanged && previous.SequenceEqual(banners) && imagesReady;
                    if (!unchanged)
                    {
                        previous = banners;
                        imagesReady = true;
                    }

                    return (banners, unchanged);
                })
                .Where(static request => !request.unchanged)
                .Select(request => Signal.FromAsync(token => LoadSlidesAsync(request.banners, token))
                    .ObserveOn(AvaloniaScheduler.Instance))
                .SwitchTo()
                .Subscribe(result =>
                {
                    imagesReady = result.AllLoaded;
                    ApplySlides(result.Slides);
                }, static ex => Trace.WriteLine($"[banner] image load failed ({ex.GetType().Name})."))
                .DisposeWith(disposables);

            _settings.LauncherChanged
                .Select(static s => s.ReduceMotion)
                .DistinctUntilChanged()
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(v => ReduceMotion = Motion.IsReduced(v))
                .DisposeWith(disposables);

            _localization.LanguageChanged
                .Skip(1)
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ => Strings = new BannerStrings(_localization))
                .DisposeWith(disposables);

            Signal
                .Merge(
                    Next.ThrownExceptions,
                    Previous.ThrownExceptions,
                    Select.ThrownExceptions,
                    Open.ThrownExceptions)
                .Subscribe(static ex => Trace.WriteLine($"[banner] command failed: {ex}"))
                .DisposeWith(disposables);

            _isActivated = true;
            new ActionDisposable(() =>
            {
                _isActivated = false;
                StopAutoplay();
            }).DisposeWith(disposables);
            RestartAutoplay();
        });
    }

    public ObservableCollection<BannerSlide> Slides { get; } = [];

    public ReactiveCommand<RxVoid, RxVoid> Next { get; }

    public ReactiveCommand<RxVoid, RxVoid> Previous { get; }

    public ReactiveCommand<BannerSlide?, RxVoid> Select { get; }

    public ReactiveCommand<RxVoid, RxVoid> Open { get; }

    public BannerSlide? Current => _selectedIndex >= 0 && _selectedIndex < Slides.Count
        ? Slides[_selectedIndex]
        : null;

    public BannerFrame? CurrentFrame
    {
        get => _currentFrame;
        private set => this.RaiseAndSetIfChanged(ref _currentFrame, value);
    }

    public int SelectedIndex => _selectedIndex;

    public bool HasSlides => Slides.Count > 0;

    public bool IsEmpty => Slides.Count == 0;

    public bool CanCycle => Slides.Count > 1;

    public bool IsTransitionReversed
    {
        get => _isTransitionReversed;
        private set => this.RaiseAndSetIfChanged(ref _isTransitionReversed, value);
    }

    public BannerStrings Strings
    {
        get => _strings;
        private set => this.RaiseAndSetIfChanged(ref _strings, value);
    }

    public TimeSpan AutoplayInterval
    {
        get => _autoplayInterval;
        set
        {
            if (value <= TimeSpan.Zero || value == _autoplayInterval) return;
            this.RaiseAndSetIfChanged(ref _autoplayInterval, value);
            RestartAutoplay();
        }
    }

    public bool IsPointerOver
    {
        get => _isPointerOver;
        set
        {
            this.RaiseAndSetIfChanged(ref _isPointerOver, value);
            this.RaisePropertyChanged(nameof(IsPaused));
        }
    }

    /// <summary>主窗口是否处于显示态（非最小化且未隐藏至托盘）；非显示态停表，恢复后重新完整计时。</summary>
    public bool IsWindowShown
    {
        get => _isWindowShown;
        set
        {
            if (_isWindowShown == value) return;
            this.RaiseAndSetIfChanged(ref _isWindowShown, value);
            if (!value)
            {
                IsPointerOver = false;
                StopAutoplay();
            }
            else
            {
                RestartAutoplay();
            }

            this.RaisePropertyChanged(nameof(IsPaused));
        }
    }

    public bool IsPaused => _isPointerOver || !_isWindowShown;

    public bool ReduceMotion
    {
        get => _reduceMotion;
        private set
        {
            this.RaiseAndSetIfChanged(ref _reduceMotion, value);
            this.RaisePropertyChanged(nameof(AllowMotion));
        }
    }

    public bool AllowMotion => !_reduceMotion;

    private async Task<(BannerSlide[] Slides, bool AllLoaded)> LoadSlidesAsync(
        Banner[] banners, CancellationToken cancellationToken)
    {
        var images = await Task.WhenAll(banners.Select(banner =>
            ArtworkCache.GetRemoteAsync(_mediaCache, LauncherImageSet.ToUri(banner.Url), 520, cancellationToken)))
            .ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        var slides = new List<BannerSlide>(images.Length);
        for (var i = 0; i < images.Length; i++)
        {
            if (images[i] is { } bitmap)
                slides.Add(new BannerSlide(banners[i], slides.Count + 1, bitmap));
        }

        return ([.. slides], slides.Count == banners.Length);
    }

    private void ApplySlides(BannerSlide[] slides)
    {
        if (Slides.Count == slides.Length && Slides.Zip(slides).All(static pair =>
            pair.First.Id == pair.Second.Id && pair.First.ImageUrl == pair.Second.ImageUrl &&
            pair.First.JumpUrl == pair.Second.JumpUrl && pair.First.NeedsToken == pair.Second.NeedsToken &&
            ReferenceEquals(pair.First.Image, pair.Second.Image))) return;

        var current = Current;
        _selectedIndex = -1;
        if (slides.Length == 0) ClearCurrentFrame();
        Slides.Clear();
        foreach (var slide in slides) Slides.Add(slide);

        var previous = Array.FindIndex(slides, slide => current is not null &&
            slide.Id == current.Id && slide.ImageUrl == current.ImageUrl);
        SelectIndex(slides.Length == 0 ? -1 : Math.Max(0, previous), restartAutoplay: true, reverse: false);

        this.RaisePropertyChanged(nameof(HasSlides));
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(CanCycle));
    }

    private void Step(int delta)
    {
        if (!CanCycle) return;
        var next = (_selectedIndex + delta + Slides.Count) % Slides.Count;
        SelectIndex(next, restartAutoplay: true, reverse: delta < 0);
    }

    private void SelectIndex(int index, bool restartAutoplay, bool reverse)
    {
        if (index == _selectedIndex && Current is not null) return;

        foreach (var slide in Slides) slide.IsCurrent = false;

        IsTransitionReversed = reverse;
        _selectedIndex = index;
        if (Current is { } current) current.IsCurrent = true;

        this.RaisePropertyChanged(nameof(SelectedIndex));
        this.RaisePropertyChanged(nameof(Current));
        RefreshCurrentFrame();

        if (restartAutoplay) RestartAutoplay();
    }

    private void RefreshCurrentFrame()
    {
        if (Current is { Image: { } image } current)
            CurrentFrame = new BannerFrame(image, current.JumpUrl, current.NeedsToken);
    }

    private void ClearCurrentFrame()
    {
        _currentFrame?.Clear();
        CurrentFrame = null;
    }

    private void RestartAutoplay()
    {
        StopAutoplay();
        if (!_isActivated || !_isWindowShown || !CanCycle) return;

        _autoplay = new DispatcherTimer { Interval = _autoplayInterval };
        _autoplay.Tick += OnAutoplayTick;
        _autoplay.Start();
    }

    private void StopAutoplay()
    {
        if (_autoplay is null) return;
        _autoplay.Stop();
        _autoplay.Tick -= OnAutoplayTick;
        _autoplay = null;
    }

    private void OnAutoplayTick(object? sender, EventArgs e)
    {

        if (IsPaused || !CanCycle) return;
        SelectIndex((_selectedIndex + 1) % Slides.Count, restartAutoplay: false, reverse: false);
    }

    private static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
}

public sealed class BannerStrings
{
    public BannerStrings(ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(loc);

        Empty = loc["banner.no_banners"];       
        Previous = loc["banner.previous"];      
        Next = loc["banner.next"];              
    }

    public string Empty { get; }

    public string Previous { get; }

    public string Next { get; }
}

/// <summary>轮播控件当前与待切换图像的双帧状态。</summary>
public sealed class BannerFrame(Bitmap image, string? jumpUrl, bool needsToken) : ReactiveObject
{
    private Bitmap? _image = image;

    public string? JumpUrl { get; } = jumpUrl;
    public bool NeedsToken { get; } = needsToken;

    public Bitmap? Image
    {
        get => _image;
        private set => this.RaiseAndSetIfChanged(ref _image, value);
    }

    internal void Clear() => Image = null;
}

public sealed class BannerSlide : ReactiveObject
{
    internal BannerSlide(Banner banner, int number, Bitmap image)
    {
        Id = banner.Id ?? "";
        ImageUrl = banner.Url;
        JumpUrl = banner.JumpUrl;
        NeedsToken = banner.NeedToken ?? false;
        Number = number;
        Image = image;
    }

    public string Id { get; }

    public string? ImageUrl { get; }

    public string? JumpUrl { get; }

    public bool NeedsToken { get; }

    public int Number { get; }

    public bool CanOpen => SafeLink.IsAllowed(JumpUrl);

    public Bitmap Image { get; }

    public bool IsCurrent
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

}
