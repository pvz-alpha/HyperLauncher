using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using ReactiveUI;

namespace HyperLauncher.ViewModels;

public sealed class BannerCarouselViewModel : ViewModelBase
{
    private readonly IContentService _content;
    private readonly MediaFileCache _mediaCache;
    private readonly ISettingsService _settings;
    private readonly ILocalizationService _localization;

    private readonly SerialDisposable _imageLoads = new();

    private DispatcherTimer? _autoplay;
    private TimeSpan _autoplayInterval = TimeSpan.FromSeconds(5);
    private BannerStrings _strings;
    private BannerFrame? _currentFrame;
    private int _selectedIndex = -1;
    private bool _isPointerOver;
    private bool _isWindowActive = true;
    private bool _reduceMotion;

    public BannerCarouselViewModel()
        : this(
            Resolve<IContentService>(),
            Resolve<MediaFileCache>(),
            Resolve<ISettingsService>(),
            Resolve<ILocalizationService>())
    {
    }

    public BannerCarouselViewModel(
        IContentService content,
        MediaFileCache mediaCache,
        ISettingsService settings,
        ILocalizationService localization)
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
            if (slide is not null) SelectIndex(Slides.IndexOf(slide), restartAutoplay: true);
        });
        Open = ReactiveCommand.Create(() => { SafeLink.Open(Current?.JumpUrl); });

        this.WhenActivated(disposables =>
        {

            Disposable.Create(() => _imageLoads.Disposable = null).DisposeWith(disposables);

            _content.Content
                .DistinctUntilChanged()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(c => Load(c?.Banners ?? []))
                .DisposeWith(disposables);

            _settings.LauncherChanged
                .Select(static s => s.ReduceMotion)
                .DistinctUntilChanged()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(v => ReduceMotion = Motion.IsReduced(v))
                .DisposeWith(disposables);

            _localization.LanguageChanged
                .Skip(1)
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(_ => Strings = new BannerStrings(_localization))
                .DisposeWith(disposables);

            Observable
                .Merge(
                    Next.ThrownExceptions,
                    Previous.ThrownExceptions,
                    Select.ThrownExceptions,
                    Open.ThrownExceptions)
                .Subscribe(static ex => Trace.WriteLine($"[banner] command failed: {ex}"))
                .DisposeWith(disposables);

            Disposable.Create(StopAutoplay).DisposeWith(disposables);
            RestartAutoplay();
        });
    }

    public ObservableCollection<BannerSlide> Slides { get; } = [];

    public ReactiveCommand<Unit, Unit> Next { get; }

    public ReactiveCommand<Unit, Unit> Previous { get; }

    public ReactiveCommand<BannerSlide?, Unit> Select { get; }

    public ReactiveCommand<Unit, Unit> Open { get; }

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

    public bool IsWindowActive
    {
        get => _isWindowActive;
        set
        {
            this.RaiseAndSetIfChanged(ref _isWindowActive, value);
            this.RaisePropertyChanged(nameof(IsPaused));
        }
    }

    public bool IsPaused => _isPointerOver || !_isWindowActive;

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

    public void Load(IReadOnlyList<Banner> banners)
    {
        ArgumentNullException.ThrowIfNull(banners);

        _imageLoads.Disposable = null;
        _selectedIndex = -1;
        ClearCurrentFrame();
        Slides.Clear();

        var index = 0;
        foreach (var banner in banners)
        {

            if (string.IsNullOrWhiteSpace(banner.Url) && !SafeLink.IsAllowed(banner.JumpUrl)) continue;
            Slides.Add(new BannerSlide(banner, ++index, _mediaCache));
        }

        SelectIndex(Slides.Count > 0 ? 0 : -1, restartAutoplay: true);

        this.RaisePropertyChanged(nameof(HasSlides));
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(CanCycle));

        StartImageLoads();
    }

    private void StartImageLoads()
    {
        if (Slides.Count == 0) return;

        var cts = new CancellationTokenSource();
        _imageLoads.Disposable = Disposable.Create(() =>
        {
            cts.Cancel();
            cts.Dispose();
        });

        foreach (var slide in Slides)
        {
            _ = slide.LoadImageAsync(cts.Token, OnSlideImageLoaded);
        }
    }

    private void Step(int delta)
    {
        if (!CanCycle) return;
        var next = (_selectedIndex + delta + Slides.Count) % Slides.Count;
        SelectIndex(next, restartAutoplay: true);
    }

    private void SelectIndex(int index, bool restartAutoplay)
    {
        if (index == _selectedIndex && Current is not null) return;

        foreach (var slide in Slides) slide.IsCurrent = false;

        _selectedIndex = index;
        if (Current is { } current) current.IsCurrent = true;

        this.RaisePropertyChanged(nameof(SelectedIndex));
        this.RaisePropertyChanged(nameof(Current));
        RefreshCurrentFrame();

        if (restartAutoplay) RestartAutoplay();
    }

    private void OnSlideImageLoaded(BannerSlide slide)
    {
        if (ReferenceEquals(Current, slide)) RefreshCurrentFrame();
    }

    private void RefreshCurrentFrame()
    {
        CurrentFrame = Current?.Image is { } image ? new BannerFrame(image) : null;
    }

    private void ClearCurrentFrame()
    {
        _currentFrame?.Clear();
        CurrentFrame = null;
    }

    private void RestartAutoplay()
    {
        StopAutoplay();
        if (!CanCycle) return;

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
        SelectIndex((_selectedIndex + 1) % Slides.Count, restartAutoplay: false);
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

public sealed class BannerFrame : ReactiveObject
{
    private Bitmap? _image;

    public BannerFrame(Bitmap image)
    {
        _image = image;
    }

    public Bitmap? Image
    {
        get => _image;
        private set => this.RaiseAndSetIfChanged(ref _image, value);
    }

    internal void Clear() => Image = null;
}

public sealed class BannerSlide : ReactiveObject
{
    private readonly MediaFileCache _mediaCache;
    private Bitmap? _image;
    private bool _isCurrent;

    public BannerSlide(Banner banner, int number)
        : this(banner, number, Resolve<MediaFileCache>())
    {
    }

    internal BannerSlide(Banner banner, int number, MediaFileCache mediaCache)
    {
        ArgumentNullException.ThrowIfNull(banner);
        ArgumentNullException.ThrowIfNull(mediaCache);

        _mediaCache = mediaCache;
        Id = banner.Id ?? "";
        ImageUrl = banner.Url;
        JumpUrl = banner.JumpUrl;
        NeedsToken = banner.NeedToken ?? false;
        Number = number;
    }

    public BannerSlide(string? imageUrl, string? jumpUrl, int number)
        : this(new Banner { Url = imageUrl, JumpUrl = jumpUrl }, number)
    {
    }

    public string Id { get; }

    public string? ImageUrl { get; }

    public string? JumpUrl { get; }

    public bool NeedsToken { get; }

    public int Number { get; }

    public bool CanOpen => SafeLink.IsAllowed(JumpUrl);

    public Bitmap? Image
    {
        get => _image;
        private set
        {
            this.RaiseAndSetIfChanged(ref _image, value);
            this.RaisePropertyChanged(nameof(HasImage));
        }
    }

    public bool HasImage => _image is not null;

    public bool IsCurrent
    {
        get => _isCurrent;
        set => this.RaiseAndSetIfChanged(ref _isCurrent, value);
    }

    internal async Task LoadImageAsync(
        CancellationToken cancellationToken,
        Action<BannerSlide> onLoaded)
    {
        ArgumentNullException.ThrowIfNull(onLoaded);

        var bitmap = await RemoteImage.LoadAsync(_mediaCache, ImageUrl, decodeWidth: 520, cancellationToken)
            .ConfigureAwait(false);

        if (bitmap is null || cancellationToken.IsCancellationRequested) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested) return;

            Image = bitmap;
            onLoaded(this);
        });
    }

    private static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
}

public static partial class Motion
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    private static readonly Lazy<bool> OsPrefersReduced = new(QueryOperatingSystem);

    public static bool IsReducedByOs => OsPrefersReduced.Value;

    public static bool IsReduced(bool fromSettings) => fromSettings || OsPrefersReduced.Value;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);

    private static bool QueryOperatingSystem()
    {
        if (!OperatingSystem.IsWindows()) return false;

        var animationsEnabled = 1;
        return SystemParametersInfo(SpiGetClientAreaAnimation, 0, ref animationsEnabled, 0)
            && animationsEnabled == 0;
    }
}

public static class RemoteImage
{
    private static readonly Dictionary<string, Bitmap?> Cache = [];

    public static async Task<Bitmap?> LoadAsync(
        MediaFileCache mediaCache,
        string? url,
        int decodeWidth,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mediaCache);
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;

        var key = uri.AbsoluteUri + "@" + decodeWidth.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
        }

        Bitmap? bitmap = null;
        try
        {
            await using var stream = await OpenReadAsync(mediaCache, uri, cancellationToken).ConfigureAwait(false);
            if (stream is not null)
            {
                bitmap = decodeWidth > 0
                    ? Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.HighQuality)
                    : new Bitmap(stream);
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ArgumentException or NotSupportedException)
        {
            Trace.WriteLine($"[image] {uri} did not decode: {ex.Message}");
        }

        lock (Cache)
        {
            Cache[key] = bitmap;
        }

        return bitmap;
    }

    private static async Task<Stream?> OpenReadAsync(
        MediaFileCache mediaCache,
        Uri uri,
        CancellationToken cancellationToken)
    {
        if (string.Equals(uri.Scheme, "avares", StringComparison.OrdinalIgnoreCase))
        {
            return AssetLoader.Open(uri);
        }

        if (uri.IsFile)
        {
            return new FileStream(
                uri.LocalPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 64 * 1024,
                useAsync: true);
        }

        if (!SafeLink.IsAllowed(uri.AbsoluteUri)) return null;

        var path = await mediaCache
            .GetAsync(uri.AbsoluteUri, MediaCacheKind.Image, cancellationToken)
            .ConfigureAwait(false);
        if (path is null) return null;

        return new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            bufferSize: 64 * 1024,
            useAsync: true);
    }
}
