using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed class LocalizedStrings : INotifyPropertyChanged
{
    private readonly ILocalizationService _localization;

    public LocalizedStrings(ILocalizationService localization) => _localization = localization;

    public string this[string key] => _localization[key];

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh()
    {

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

public abstract class DialogViewModelBase : ReactiveObject, IActivatableViewModel
{
    protected DialogViewModelBase(IDialogService dialogs, ILocalizationService localization)
    {
        Dialogs = dialogs;
        Localization = localization;
        S = new LocalizedStrings(localization);

        CloseCommand = ReactiveCommand.Create(RequestClose);

        this.WhenActivated(disposables =>
        {
            Localization.LanguageChanged
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(_ => OnLanguageChanged())
                .DisposeWith(disposables);

            Observable.Merge(CommandFailures)
                .Subscribe(ex => Trace.WriteLine($"[dialog] {GetType().Name} command failed: {ex}"))
                .DisposeWith(disposables);

            OnActivated(disposables);
        });
    }

    public ViewModelActivator Activator { get; } = new();

    protected IDialogService Dialogs { get; }

    protected ILocalizationService Localization { get; }

    public LocalizedStrings S { get; }

    public ReactiveCommand<Unit, Unit> CloseCommand { get; }

    public abstract string Title { get; }

    public virtual string? Subtitle => null;

    public virtual bool AllowLightDismiss => true;

    public virtual bool ShowClose => true;

    public string CloseTooltip => S["header.close"];

    protected virtual IEnumerable<IObservable<Exception>> CommandFailures => [];

    protected virtual void OnActivated(ActivationDisposable disposables)
    {
    }

    public virtual void RequestClose() => Dialogs.Close();

    protected virtual void OnLanguageChanged()
    {
        S.Refresh();
        this.RaisePropertyChanged(string.Empty);
    }

    protected string Tr(string key) => Localization[key];

    protected string Fill(string key, params string?[] values)
    {
        var text = Localization[key];
        for (var i = 0; i < values.Length && i < 9; i++)
            text = text.Replace($"%{i + 1}", values[i] ?? "", StringComparison.Ordinal);

        return text;
    }
}

internal static class Humanise
{

    public static string Bytes(long bytes)
    {
        if (bytes <= 0) return "0 MB";

        var culture = CultureInfo.CurrentCulture;
        return bytes switch
        {
            >= 1L << 40 => string.Create(culture, $"{bytes / (double)(1L << 40):0.##} TB"),
            >= 1L << 30 => string.Create(culture, $"{bytes / (double)(1L << 30):0.##} GB"),
            >= 1L << 20 => string.Create(culture, $"{bytes / (double)(1L << 20):0.##} MB"),
            >= 1L << 10 => string.Create(culture, $"{bytes / (double)(1L << 10):0.##} KB"),
            _ => string.Create(culture, $"{bytes} B"),
        };
    }

    public static string Rate(double bytesPerSecond) =>
        bytesPerSecond <= 0 ? "—" : Bytes((long)bytesPerSecond) + "/s";

    public static string Duration(double seconds)
    {
        if (seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) return "—";

        var span = TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.MaxValue.TotalSeconds - 1));
        var culture = CultureInfo.CurrentCulture;

        return span.TotalHours >= 1
            ? string.Create(culture, $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}")
            : string.Create(culture, $"{span.Minutes:00}:{span.Seconds:00}");
    }
}
