using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace HyperLauncher.Integrations.Mcp;

internal enum McpListenerState
{
    Stopped,
    Starting,
    Listening,
    Failed,
}

internal readonly record struct McpListenerStatus(McpListenerState State, int Port = 0);

internal sealed class GuiMcpServer(ISettingsService settings, GameMcpToolset sharedGames, GuiMcpOperations operations,
    GuiMcpPresentationTools presentationTools, GuiMcpAccountTools accountTools, GuiMcpCharacterTools characterTools,
    GuiMcpSettingsTools settingsTools) : IDisposable
{
    private const string Route = "/mcp";
    public const int MaxTokenLength = 256;
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly StateSignal<McpListenerStatus> _state = new(new(McpListenerState.Stopped));
    private Listener? _listener;
    private int _disposed;

    public IObservable<McpListenerStatus> State => _state;

    public void ApplySettings() => _ = Task.Run(ApplySettingsAsync);

    public static bool IsValidPort(int port) => port is >= 1 and <= IPEndPoint.MaxPort;

    public static int NormalizePort(int port) => IsValidPort(port) ? port : LauncherSettings.DefaultMcpPort;

    public static string CreateToken() => RandomNumberGenerator.GetHexString(64, lowercase: true);

    public static bool IsValidToken(string? token)
    {
        if (token is not { Length: > 0 and <= MaxTokenLength }) return false;
        var body = token.AsSpan().TrimEnd('=');
        if (body.IsEmpty) return false;
        foreach (var ch in body)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '.' or '_' or '~' or '+' or '/'))
                return false;
        }
        return true;
    }

    /// <summary>创建 GUI MCP 监听器实际注册的全部工具，供监听器构建与工具目录共用。</summary>
    public IReadOnlyList<McpServerTool> CreateTools() =>
    [
        .. sharedGames.Create(operations, GuiMcpDispatch.InvokeAsync, operations.CreateShortcutAsync),
        .. presentationTools.Create(),
        .. accountTools.Create(),
        .. characterTools.Create(),
        .. settingsTools.Create(),
    ];

    public string? GetClientConfiguration()
    {
        var listener = Volatile.Read(ref _listener);
        if (listener is null || !MatchesSettings(listener.StartPort, listener.Token))
            return null;

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("mcpServers");
            writer.WriteStartObject("hyperlauncher");
            writer.WriteString("type", "http");
            writer.WriteString("url", OriginFor(listener.Port) + Route);
            writer.WriteStartObject("headers");
            writer.WriteString("Authorization", "Bearer " + listener.Token);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    private async Task ApplySettingsAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var launcher = settings.Launcher;
            if (!launcher.McpEnabled)
            {
                await StopAsync().ConfigureAwait(false);
                _state.OnNext(new(McpListenerState.Stopped));
                return;
            }
            if (_listener is { } listener && MatchesSettings(listener.StartPort, listener.Token)) return;
            _state.OnNext(new(McpListenerState.Starting));
            await StopAsync().ConfigureAwait(false);
            if (!IsValidToken(launcher.McpToken))
            {
                await settings.UpdateLauncherAsync(value => value.McpEnabled && !IsValidToken(value.McpToken)
                    ? value with { McpToken = CreateToken() } : value).ConfigureAwait(false);
                await settings.FlushAsync().ConfigureAwait(false);
            }
            launcher = settings.Launcher;
            if (launcher is { McpEnabled: true, McpToken: { } token })
                await StartAsync(NormalizePort(launcher.McpPort), token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Trace.TraceError("MCP 启动或停止失败：{0}", error.GetType().Name);
            await StopAsync().ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 0) _state.OnNext(new(McpListenerState.Failed));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StartAsync(int startPort, string token)
    {
        for (var port = startPort; port <= IPEndPoint.MaxPort && MatchesSettings(startPort, token); port++)
        {
            var app = Build(port, token);
            try
            {
                await app.StartAsync().ConfigureAwait(false);
                if (!MatchesSettings(startPort, token)) return;
                Volatile.Write(ref _listener, new Listener(app, startPort, port, token));
                _state.OnNext(new(McpListenerState.Listening, port));
                return;
            }
            catch (Exception error) when (IsUnavailablePort(error))
            {
                // 以实际绑定结果为准，端口枚举无法消除与其他进程的竞争。
            }
            finally
            {
                if (_listener?.App != app) await DisposeAppAsync(app).ConfigureAwait(false);
            }
        }
        if (MatchesSettings(startPort, token)) _state.OnNext(new(McpListenerState.Failed));
    }

    private bool MatchesSettings(int startPort, string token)
    {
        var current = settings.Launcher;
        return Volatile.Read(ref _disposed) == 0 && current.McpEnabled &&
               startPort == NormalizePort(current.McpPort) && current.McpToken == token;
    }

    private static bool IsUnavailablePort(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is AddressInUseException or
                SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })
                return true;
        }
        return false;
    }

    private static string HostFor(int port) => "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
    private static string OriginFor(int port) => "http://" + HostFor(port);

    private WebApplication Build(int port, string token)
    {
        // 只使用显式监听地址，避免环境变量或配置文件扩大本机接口的访问范围。
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 64 * 1024;
        });
        var version = typeof(GuiMcpServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        var mcp = builder.Services.AddMcpServer(options =>
            options.ServerInfo = new() { Name = "HyperLauncher", Version = version });
        mcp.WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.StatefulForInitializeClients);
        foreach (var tool in CreateTools())
            builder.Services.AddSingleton<McpServerTool>(tool);

        var app = builder.Build();
        var host = HostFor(port);
        var allowedOrigin = OriginFor(port);
        var credential = Encoding.ASCII.GetBytes("Bearer " + token);
        app.Use((context, next) =>
        {
            var request = context.Request;
            if (!string.Equals(request.Host.Value, host, StringComparison.Ordinal) ||
                request.Headers.TryGetValue("Origin", out var origin) &&
                (origin.Count != 1 || !string.Equals(origin[0], allowedOrigin, StringComparison.Ordinal)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            var auth = request.Headers.Authorization;
            if (auth.Count != 1 || auth[0] is not { } value || value.Length != credential.Length ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), credential))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return Task.CompletedTask;
            }

            return next(context);
        });
        app.MapMcp(Route);
        return app;
    }

    private async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _listener, null) is not { App: var app }) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Trace.TraceError("MCP 监听器停止失败：{0}", error.GetType().Name);
        }
        finally
        {
            await DisposeAppAsync(app).ConfigureAwait(false);
        }
    }

    private static async Task DisposeAppAsync(WebApplication app)
    {
        try { await app.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { Trace.TraceError("MCP 监听器释放失败：{0}", error.GetType().Name); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { DisposeCoreAsync().WaitAsync(ExitTimeout).GetAwaiter().GetResult(); }
        catch (TimeoutException) { Trace.TraceWarning("退出启动器时等待 MCP 清理超时。"); }
    }

    private async Task DisposeCoreAsync()
    {
        // 即使已取得门锁也切到线程池，避免 MCP 会话的关闭续作被同步等待的 UI 线程阻塞。
        await _gate.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try { await StopAsync().ConfigureAwait(false); }
        finally
        {
            _state.Dispose();
            _gate.Release();
        }
    }

    private sealed record Listener(WebApplication App, int StartPort, int Port, string Token);
}
