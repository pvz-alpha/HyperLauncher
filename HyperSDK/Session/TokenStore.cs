using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperSDK.Session;

public sealed class TokenStore : ITokenStore
{
    public const string DefaultFileName = "session.bin";

    private static readonly byte[] Entropy = "HyperLauncher/session/v1"u8.ToArray();

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TokenStore(BootstrapContext context)
        : this(ResolvePath(context))
    {
    }

    public TokenStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _path = Path.GetFullPath(filePath);
    }

    public string FilePath => _path;

    public async Task<string?> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] ciphertext;
            try
            {
                if (!File.Exists(_path)) return null;
                ciphertext = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[session] token blob unreadable ({ex.GetType().Name}); treating as signed out.");
                return null;
            }

            if (ciphertext.Length == 0) return null;

            byte[] plaintext;
            try
            {
                plaintext = ProtectedData.Unprotect(ciphertext, Entropy, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException)
            {

                Trace.WriteLine("[session] token blob did not decrypt; discarding it.");
                TryDelete();
                return null;
            }

            try
            {
                return Encoding.UTF8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task WriteAsync(string token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);

        if (token.Length == 0)
        {
            await ClearAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var plaintext = Encoding.UTF8.GetBytes(token);
        byte[] ciphertext;
        try
        {
            ciphertext = ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {

            Trace.WriteLine("[session] DPAPI declined to protect the session; it will not survive this run.");
            return;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var temporary = _path + ".tmp";
            await File.WriteAllBytesAsync(temporary, ciphertext, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[session] could not persist the session ({ex.GetType().Name}).");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TryDelete();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void TryDelete()
    {
        try
        {
            File.Delete(_path);
            File.Delete(_path + ".tmp");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[session] could not delete the token blob ({ex.GetType().Name}).");
        }
    }

    private static string ResolvePath(BootstrapContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var directory = string.IsNullOrWhiteSpace(context.DataDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HyperLauncher")
            : context.DataDirectory;

        return Path.Combine(directory, context.Region == LauncherRegion.Global
            ? "session.gryphline.bin"
            : DefaultFileName);
    }
}
