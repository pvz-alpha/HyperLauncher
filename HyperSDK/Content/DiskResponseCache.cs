using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;

namespace HyperSDK.Content;

public sealed class DiskResponseCache : IResponseCache
{

    public const string DefaultSubdirectory = @"cache\api";

    private const string FileExtension = ".json";

    private const int StemLength = 48;

    private static readonly ContentJsonContext Json = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    });

    private static readonly long MinUnixTimeMilliseconds = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    private static readonly long MaxUnixTimeMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ConcurrentDictionary<string, Entry> _memory = new(StringComparer.Ordinal);
    private readonly string _directory;
    private readonly TimeProvider _time;

    public DiskResponseCache(BootstrapContext context, TimeProvider? timeProvider = null)
        : this(ResolveDirectory(context), timeProvider)
    {
    }

    public DiskResponseCache(string directory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        _directory = Path.GetFullPath(directory);
        _time = timeProvider ?? TimeProvider.System;
    }

    public string RootDirectory => _directory;

    public Task<long> MeasureAsync(CancellationToken cancellationToken = default) =>
        DirectorySize.MeasureAsync(_directory, cancellationToken);

    public async ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var now = _time.GetUtcNow();

        if (_memory.TryGetValue(key, out var cached))
        {
            if (cached.ExpiresAt > now) return cached.Payload;
            // 按原条目精确移除，避免覆盖并发写入的新鲜缓存。
            _memory.TryRemove(KeyValuePair.Create(key, cached));
        }

        var path = PathFor(key);
        CacheFile? file;
        try
        {
            if (!File.Exists(path)) return null;

            var json = await File.ReadAllTextAsync(path, Utf8, cancellationToken).ConfigureAwait(false);
            file = JsonSerializer.Deserialize(json, Json.CacheFile);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[cache] entry unreadable ({ex.GetType().Name}); treating as a miss.");
            return null;
        }

        if (file is null || file.Payload is null) return null;

        if (!string.Equals(file.Key, key, StringComparison.Ordinal)) return null;

        if (file.ExpiresAtUnixMilliseconds < MinUnixTimeMilliseconds ||
            file.ExpiresAtUnixMilliseconds > MaxUnixTimeMilliseconds)
        {
            Trace.WriteLine("[cache] entry expiry out of range; treating as a miss.");
            return null;
        }

        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(file.ExpiresAtUnixMilliseconds);
        if (expiresAt <= now)
        {

            TryDelete(path);
            return null;
        }

        // 磁盘读取期间若有并发写入，应保留最新的内存条目。
        var restored = _memory.GetOrAdd(key, new Entry(file.Payload, expiresAt));
        return restored.ExpiresAt > now ? restored.Payload : null;
    }

    public async ValueTask SetAsync(
        string key,
        string payload,
        TimeSpan timeToLive,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(payload);
        cancellationToken.ThrowIfCancellationRequested();

        if (timeToLive <= TimeSpan.Zero) return;

        var now = _time.GetUtcNow();
        var expiresAt = now + timeToLive;
        _memory[key] = new Entry(payload, expiresAt);

        var file = new CacheFile
        {
            Key = key,
            StoredAtUnixMilliseconds = now.ToUnixTimeMilliseconds(),
            ExpiresAtUnixMilliseconds = expiresAt.ToUnixTimeMilliseconds(),
            Payload = payload,
        };

        var path = PathFor(key);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(_directory);

            var json = JsonSerializer.Serialize(file, Json.CacheFile);
            await File.WriteAllTextAsync(temporary, json, Utf8, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            TryDelete(temporary);
            throw;
        }
        catch (Exception ex)
        {

            Trace.WriteLine($"[cache] entry not persisted ({ex.GetType().Name}).");
            TryDelete(temporary);
        }
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        _memory.TryRemove(key, out _);
        TryDelete(PathFor(key));
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _memory.Clear();

        try
        {
            if (!Directory.Exists(_directory)) return ValueTask.CompletedTask;

            foreach (var path in Directory.EnumerateFiles(_directory, "*" + FileExtension))
            {
                TryDelete(path);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[cache] clear did not complete ({ex.GetType().Name}).");
        }

        return ValueTask.CompletedTask;
    }

    private string PathFor(string key)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(key), digest);
        var suffix = Convert.ToHexStringLower(digest[..8]);

        var stem = new StringBuilder(StemLength);
        foreach (var c in key)
        {
            if (stem.Length == StemLength) break;
            stem.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '-');
        }

        return Path.Combine(_directory, $"{stem}.{suffix}{FileExtension}");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[cache] could not delete an entry ({ex.GetType().Name}).");
        }
    }

    private static string ResolveDirectory(BootstrapContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var root = string.IsNullOrWhiteSpace(context.DataDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HyperLauncher")
            : context.DataDirectory;

        return Path.Combine(root, DefaultSubdirectory);
    }

    private readonly record struct Entry(string Payload, DateTimeOffset ExpiresAt);
}
