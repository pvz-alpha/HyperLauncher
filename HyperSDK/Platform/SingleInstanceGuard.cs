using System.Globalization;
using System.IO.Pipes;
using System.Text;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Platform.Interop;

namespace HyperSDK.Platform;

public sealed class SingleInstanceGuard : ISingleInstanceGuard
{

    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ActivationReplayWindow = TimeSpan.FromSeconds(15);

    private const int MaxMessageBytes = 8 * 1024;

    private readonly ReplaySignal<string> _activations = new(bufferSize: 1, window: ActivationReplayWindow);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ITelemetry? _telemetry;
    private readonly Mutex? _mutex;
    private readonly Task? _server;

    private readonly int _ownerThreadId;

    private int _disposed;

    public SingleInstanceGuard(BootstrapContext? context = null, ITelemetry? telemetry = null)
    {
        _telemetry = telemetry;

        var scope = BuildScope(context);

        MutexName = @"Local\HyperLauncher.instance." + scope;

        PipeName = "HyperLauncher.activate." + scope + "." + SessionId().ToString(CultureInfo.InvariantCulture);

        _ownerThreadId = Environment.CurrentManagedThreadId;
        _mutex = TryCreateMutex(MutexName);
        IsPrimary = TryAcquire(_mutex);

        if (IsPrimary)
        {
            _server = Task.Run(() => ServeAsync(_shutdown.Token), CancellationToken.None);
        }
    }

    public bool IsPrimary { get; }

    public string MutexName { get; }

    public string PipeName { get; }

    public IObservable<string> ActivationRequested => _activations.AsObservable();

    public async Task SignalPrimaryAsync(string commandLine, CancellationToken cancellationToken = default)
    {
        if (IsPrimary) return;
        if (Volatile.Read(ref _disposed) != 0) return;

        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(ConnectTimeout);

            await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
            await client.WriteAsync(Encode(commandLine), deadline.Token).ConfigureAwait(false);
            await client.FlushAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {

            _telemetry?.Log(
                TelemetryLevel.Warning,
                "Could not hand activation to the primary instance on " + PipeName + ".",
                ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            _shutdown.Cancel();

            _server?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (Exception)
        {
        }

        try
        {
            _activations.OnCompleted();
            _activations.Dispose();
        }
        catch (Exception)
        {
        }

        try
        {
            if (_mutex is not null)
            {

                if (IsPrimary && Environment.CurrentManagedThreadId == _ownerThreadId)
                {
                    _mutex.ReleaseMutex();
                }

                _mutex.Dispose();
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            _shutdown.Dispose();
        }
    }

    private static Mutex? TryCreateMutex(string name)
    {
        try
        {
            return new Mutex(initiallyOwned: false, name, out _);
        }
        catch (Exception)
        {

            return null;
        }
    }

    private static bool TryAcquire(Mutex? mutex)
    {
        if (mutex is null) return true;

        try
        {
            return mutex.WaitOne(TimeSpan.Zero, exitContext: false);
        }
        catch (AbandonedMutexException)
        {

            return true;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private async Task ServeAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;

            try
            {
                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                return;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                _telemetry?.Log(TelemetryLevel.Warning, "Activation pipe accept failed.", ex);

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            var accepted = server;
            _ = Task.Run(() => ReceiveAsync(accepted, token), CancellationToken.None);
        }
    }

    private async Task ReceiveAsync(NamedPipeServerStream server, CancellationToken token)
    {
        try
        {
            using (server)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(ReadTimeout);

                var buffer = new byte[MaxMessageBytes];
                var total = 0;

                while (total < buffer.Length)
                {
                    var read = await server
                        .ReadAsync(buffer.AsMemory(total), deadline.Token)
                        .ConfigureAwait(false);

                    if (read == 0) break;
                    total += read;
                }

                if (total == 0) return;

                var commandLine = Encoding.UTF8.GetString(buffer, 0, total).Trim('\0', '\r', '\n', ' ');

                _telemetry?.Event(TelemetryEvents.SecondInstanceActivation, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["length"] = commandLine.Length.ToString(CultureInfo.InvariantCulture),
                });

                _activations.OnNext(commandLine);
            }
        }
        catch (Exception)
        {

        }
    }

    private static string BuildScope(BootstrapContext? context)
    {
        var raw = context?.OfficialIdentityKey;
        if (string.IsNullOrWhiteSpace(raw)) raw = context?.AppCode;
        if (string.IsNullOrWhiteSpace(raw)) return "default";

        Span<char> buffer = stackalloc char[32];
        var written = 0;

        foreach (var c in raw)
        {
            if (written == buffer.Length) break;
            if (!char.IsAsciiLetterOrDigit(c)) continue;
            buffer[written++] = char.ToLowerInvariant(c);
        }

        return written == 0 ? "default" : new string(buffer[..written]);
    }

    private static uint SessionId()
    {
        try
        {
            return Kernel32.ProcessIdToSessionId(Kernel32.GetCurrentProcessId(), out var session)
                ? session
                : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static byte[] Encode(string? commandLine)
    {
        var text = commandLine ?? "";
        var bytes = Encoding.UTF8.GetBytes(text);

        if (bytes.Length <= MaxMessageBytes) return bytes;

        return bytes[..MaxMessageBytes];
    }
}
