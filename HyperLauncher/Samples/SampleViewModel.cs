using System.Diagnostics.CodeAnalysis;
using System.Reactive;
using System.Reactive.Linq;
using HyperSDK.Samples;
using ReactiveUI;

namespace HyperLauncher.Samples;

public sealed class SampleViewModel : ReactiveObject, IDisposable
{

    internal const string WhenAnyValueJustification =
        "ReactiveUI expression-based property observation. View-model assemblies are rooted " +
        "via TrimmerRootAssembly so the observed properties and their metadata survive trimming.";

    private readonly ObservableAsPropertyHelper<string> _payload;
    private readonly ObservableAsPropertyHelper<bool> _isBusy;
    private readonly SampleApiClient _api = new();

    private string _query = "endfield";
    private string _lastError = string.Empty;

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueJustification)]
    public SampleViewModel()
    {
        var canRefresh = this.WhenAnyValue(x => x.Query, q => !string.IsNullOrWhiteSpace(q));

        Refresh = ReactiveCommand.CreateFromTask(RefreshAsync, canRefresh);

        _payload = Refresh.ToProperty(this, x => x.Payload, initialValue: string.Empty);
        _isBusy = Refresh.IsExecuting.ToProperty(this, x => x.IsBusy, initialValue: false);

        Refresh.ThrownExceptions.Subscribe(ex => LastError = ex.Message);
    }

    public string Query
    {
        get => _query;
        set => this.RaiseAndSetIfChanged(ref _query, value);
    }

    public string LastError
    {
        get => _lastError;
        private set => this.RaiseAndSetIfChanged(ref _lastError, value);
    }

    public string Payload => _payload.Value;

    public bool IsBusy => _isBusy.Value;

    public ReactiveCommand<Unit, string> Refresh { get; }

    private async Task<string> RefreshAsync(CancellationToken ct)
    {
        var game = new SampleGameInfo
        {
            GameId = Query,
            DisplayName = "终末地",
            Channel = SampleChannel.Official,
            PackageSizeBytes = 42_949_672_960,
            UpdatedAt = DateTimeOffset.Now,
        };

        var json = SampleApiClient.SerializeGame(game);
        var roundTripped = SampleApiClient.DeserializeGame(json);

        string ip;
        try
        {
            var echo = await _api.GetEchoAsync(ct).ConfigureAwait(false);
            ip = echo?.Ip ?? "(no ip)";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ip = "(offline)";
        }

        return $"{roundTripped?.DisplayName} / {roundTripped?.Channel} / {json.Length} B / {ip}";
    }

    public void Dispose()
    {
        _payload.Dispose();
        _isBusy.Dispose();
        Refresh.Dispose();
        _api.Dispose();
    }
}
