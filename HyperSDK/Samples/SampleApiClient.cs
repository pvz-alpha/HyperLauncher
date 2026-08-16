using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace HyperSDK.Samples;

public sealed class SampleApiClient : IDisposable
{

    public const string EchoEndpoint = "https://api.ipify.org/?format=json";

    private readonly HttpClient _http;

    public SampleApiClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            EnableMultipleHttp2Connections = true,
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 8,
        };

        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("HyperLauncher/0.1 (+sample)");
    }

    public Task<SampleIpResponse?> GetEchoAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync(EchoEndpoint, SampleJsonContext.Default.SampleIpResponse, ct);

    public static string SerializeGame(SampleGameInfo game) =>
        JsonSerializer.Serialize(game, SampleJsonContext.Default.SampleGameInfo);

    public static SampleGameInfo? DeserializeGame(string json) =>
        JsonSerializer.Deserialize(json, SampleJsonContext.Default.SampleGameInfo);

    public static string SerializePackage(SamplePackage package) =>
        JsonSerializer.Serialize(package, SampleJsonContext.Default.SamplePackage);

    public static SamplePackage? DeserializePackage(string json) =>
        JsonSerializer.Deserialize(json, SampleJsonContext.Default.SamplePackage);

    public void Dispose() => _http.Dispose();
}
