using System.Net;

namespace HyperSDK.Api;

public static class LauncherHttpClientFactory
{

    public static SocketsHttpHandler CreateHandler(bool allowAutoRedirect = true) => new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        EnableMultipleHttp2Connections = true,
        AllowAutoRedirect = allowAutoRedirect,
        MaxConnectionsPerServer = 8,

        UseCookies = false,
    };

    public static HttpClient Create(LauncherApiOptions? options = null, bool allowAutoRedirect = true)
    {
        var effective = options ?? LauncherApiOptions.Default;
        var client = new HttpClient(CreateHandler(allowAutoRedirect), disposeHandler: true)
        {
            BaseAddress = effective.BaseAddress,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (!string.IsNullOrWhiteSpace(effective.UserAgent))
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(effective.UserAgent);
        }

        return client;
    }
}
