using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

/// <summary>独立维护当前游戏的 DLL 注入配置；界面只显示文件名，设置仍保存绝对路径。</summary>
public sealed class InjectionSettingsViewModel : DialogViewModelBase
{
    private readonly ISettingsService _settings;
    private readonly IGameSelectionService _selection;
    private readonly IGameCatalogService _catalog;
    private readonly IDialogPlatform _platform;
    private readonly string _appCode;

    private bool _applying;
    private bool _enabled;
    private InjectionMethod _method = InjectionMethod.RemoteThread;
    private InjectionMethodChoice? _selectedMethod;
    private IReadOnlyList<InjectionMethodChoice> _methods = [];
    private IReadOnlyList<InjectionDllItem> _dlls = [];
    private InjectionDllItem? _selectedDll;
    private string _gameName = "";

    public InjectionSettingsViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        ISettingsService settings,
        IGameSelectionService selection,
        IGameCatalogService catalog,
        IDialogPlatform platform,
        string? appCode = null)
        : base(dialogs, localization)
    {
        _settings = settings;
        _selection = selection;
        _catalog = catalog;
        _platform = platform;
        _appCode = appCode ?? selection.CurrentGame?.AppCode ?? "";
        _methods = BuildMethods();
        _gameName = ResolveGameName();
        ReadFromSettings(_settings.GetGame(_appCode));

        AddDlls = ReactiveCommand.CreateFromTask(AddDllsAsync);
        RemoveDll = ReactiveCommand.Create(RemoveSelectedDll);
    }

    public InjectionSettingsViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<ISettingsService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            AppHost.GetForDesign<IGameCatalogService>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => S["gamesetting.injection.header"];

    public override string? Subtitle => string.IsNullOrWhiteSpace(_gameName) ? null : _gameName;

    public string InjectionEnabledLabel => S["gamesetting.injection.enabled"];

    public string InjectionEnabledHint => S["gamesetting.injection.enabled_hint"];

    public bool InjectionEnabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            this.RaiseAndSetIfChanged(ref _enabled, value);
            if (!_applying) Persist(g => g with { Injection = (g.Injection ?? new GameInjectionSettings()) with { Enabled = value } });
        }
    }

    public string InjectionMethodLabel => S["gamesetting.injection.method"];

    public string InjectionMethodHint => S["gamesetting.injection.method_hint"];

    public IReadOnlyList<InjectionMethodChoice> InjectionMethods => _methods;

    public InjectionMethodChoice? SelectedInjectionMethod
    {
        get => _selectedMethod;
        set
        {
            if (value is null)
            {
                if (_selectedMethod is not null) this.RaiseAndSetIfChanged(ref _selectedMethod, null);
                return;
            }

            if (_method == value.Method && Equals(_selectedMethod, value)) return;
            _method = value.Method;
            this.RaiseAndSetIfChanged(ref _selectedMethod, value);
            if (!_applying) Persist(g => g with { Injection = (g.Injection ?? new GameInjectionSettings()) with { Method = _method } });
        }
    }

    public string InjectionDllsLabel => S["gamesetting.injection.dlls"];

    public string AddInjectionDllLabel => S["gamesetting.injection.add"];

    public string RemoveInjectionDllLabel => S["gamesetting.injection.remove"];

    public string InjectionDllsEmptyText => S["gamesetting.injection.empty"];

    public IReadOnlyList<InjectionDllItem> InjectionDlls
    {
        get => _dlls;
        private set
        {
            if (ReferenceEquals(_dlls, value)) return;
            this.RaiseAndSetIfChanged(ref _dlls, value);
            this.RaisePropertyChanged(nameof(HasInjectionDlls));
            this.RaisePropertyChanged(nameof(CanRemoveInjectionDll));
        }
    }

    public InjectionDllItem? SelectedInjectionDll
    {
        get => _selectedDll;
        set
        {
            if (ReferenceEquals(_selectedDll, value)) return;
            this.RaiseAndSetIfChanged(ref _selectedDll, value);
            this.RaisePropertyChanged(nameof(CanRemoveInjectionDll));
        }
    }

    public bool HasInjectionDlls => _dlls.Count > 0;

    public bool CanRemoveInjectionDll => _selectedDll is not null;

    public ReactiveCommand<RxVoid, RxVoid> AddDlls { get; }

    public ReactiveCommand<RxVoid, RxVoid> RemoveDll { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        AddDlls.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        _settings.GameChanged
            .Where(game => string.Equals(game.AppCode, _appCode, StringComparison.Ordinal))
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(ReadFromSettings)
            .DisposeWith(disposables);

        _catalog.Games
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(_ =>
            {
                _gameName = ResolveGameName();
                this.RaisePropertyChanged(nameof(Subtitle));
            })
            .DisposeWith(disposables);
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        _methods = BuildMethods();
        _selectedMethod = _methods.FirstOrDefault(item => item.Method == _method);
        this.RaisePropertyChanged(nameof(InjectionMethods));
        this.RaisePropertyChanged(nameof(SelectedInjectionMethod));
    }

    private async Task AddDllsAsync()
    {
        var picked = await _platform.PickFilesAsync(
            S["gamesetting.injection.file_picker_title"],
            _settings.GetGame(_appCode).InstallPath,
            allowMultiple: true).ConfigureAwait(true);
        if (picked.Count == 0) return;

        var paths = _dlls.Select(item => item.FullPath)
            .Concat(picked)
            .Select(NormalizeDllPath)
            .Where(path => path is not null)
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var current = _dlls.Select(item => item.FullPath).ToArray();
        if (paths.SequenceEqual(current, StringComparer.OrdinalIgnoreCase)) return;

        InjectionDlls = CreateItems(paths);
        Persist(g => g with { Injection = (g.Injection ?? new GameInjectionSettings()) with { DllPaths = paths } });
    }

    private void RemoveSelectedDll()
    {
        if (_selectedDll is null) return;
        var paths = _dlls
            .Where(item => !ReferenceEquals(item, _selectedDll))
            .Select(item => item.FullPath)
            .ToArray();
        SelectedInjectionDll = null;
        InjectionDlls = CreateItems(paths);
        Persist(g => g with { Injection = (g.Injection ?? new GameInjectionSettings()) with { DllPaths = paths } });
    }

    private void ReadFromSettings(GameSettings game)
    {
        _applying = true;
        try
        {
            var injection = game.Injection ?? new GameInjectionSettings();
            _enabled = injection.Enabled;
            _method = Enum.IsDefined(injection.Method) ? injection.Method : InjectionMethod.RemoteThread;
            _selectedMethod = _methods.FirstOrDefault(item => item.Method == _method);
            _dlls = CreateItems(injection.DllPaths);
            _selectedDll = null;
        }
        finally
        {
            _applying = false;
        }

        this.RaisePropertyChanged(nameof(InjectionEnabled));
        this.RaisePropertyChanged(nameof(SelectedInjectionMethod));
        this.RaisePropertyChanged(nameof(InjectionDlls));
        this.RaisePropertyChanged(nameof(HasInjectionDlls));
        this.RaisePropertyChanged(nameof(SelectedInjectionDll));
        this.RaisePropertyChanged(nameof(CanRemoveInjectionDll));
    }

    private void Persist(Func<GameSettings, GameSettings> mutate)
    {
        if (string.IsNullOrWhiteSpace(_appCode)) return;
        _ = _settings.UpdateGameAsync(_appCode, mutate);
    }

    private IReadOnlyList<InjectionMethodChoice> BuildMethods() =>
    [
        new(InjectionMethod.RemoteThread, S["gamesetting.injection.method.remote_thread"]),
        new(InjectionMethod.ThreadContext, S["gamesetting.injection.method.thread_context"]),
    ];

    private IReadOnlyList<InjectionDllItem> CreateItems(IEnumerable<string>? paths) =>
        (paths ?? [])
            .Select(NormalizeDllPath)
            .Where(path => path is not null)
            .Select(path => new InjectionDllItem(path!, Path.GetFileName(path!)))
            .DistinctBy(item => item.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private string ResolveGameName() => _catalog.Find(_appCode)?.DisplayName
        ?? _catalog.Find(_appCode)?.GameName
        ?? _selection.CurrentGame?.DisplayName
        ?? _selection.CurrentGame?.GameName
        ?? "";

    private static string? NormalizeDllPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path.Trim());
            return string.Equals(Path.GetExtension(full), ".dll", StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }
    }
}

public sealed record InjectionDllItem(string FullPath, string DisplayName);
