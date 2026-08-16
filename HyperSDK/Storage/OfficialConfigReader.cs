using Microsoft.Win32;

namespace HyperSDK.Storage;

public sealed record OfficialConfigSnapshot
{

    public string? LauncherRoot { get; init; }

    public string? IdentityKey { get; init; }

    public OfficialConfigContainerInfo? Container { get; init; }

    public string? Language { get; init; }

    public IReadOnlyList<string> GameDirectories { get; init; } = [];

    public bool IsPresent => LauncherRoot is { Length: > 0 };
}

public static class OfficialConfigReader
{

    private const string DefaultRoot = @"D:\Program Files\Hypergryph Launcher";

    private const string HypergryphKey = @"SOFTWARE\Hypergryph";

    private const string UninstallKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    private const string Vendor = "Hypergryph";

    private static readonly string[] LanguageValueNames =
        ["language", "install_language", "intall_language"];

    private static ReadOnlySpan<RegistryView> Views => [RegistryView.Registry64, RegistryView.Registry32];

    public static OfficialConfigSnapshot? TryRead(string? identityKey = null, string? launcherRoot = null)
    {
        try
        {
            var root = launcherRoot ?? Locate(identityKey);
            var (language, sourceKey) = ReadLanguage(identityKey);

            if (root is null && language is null) return null;

            return new OfficialConfigSnapshot
            {
                LauncherRoot = root,
                IdentityKey = sourceKey,
                Container = root is null ? null : OfficialConfigContainer.TryRead(root),
                Language = language,
                GameDirectories = root is null ? [] : EnumerateGameDirectories(root),
            };
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static (string? Language, string? IdentityKey) ReadLanguage(string? identityKey)
    {
        string? agreed = null;
        string? source = null;

        foreach (var view in Views)
        {
            using var baseKey = TryOpenBaseKey(RegistryHive.CurrentUser, view);
            using var vendor = TryOpenSubKey(baseKey, HypergryphKey);
            if (vendor is null) continue;

            foreach (var productName in ProductNodes(vendor))
            {
                using var product = TryOpenSubKey(vendor, productName);
                if (product is null) continue;

                foreach (var subKeyName in SubKeyNames(product))
                {
                    if (identityKey is { Length: > 0 } &&
                        !subKeyName.Equals(identityKey, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    using var entry = TryOpenSubKey(product, subKeyName);
                    var tag = entry is null ? null : ReadLanguageValue(entry);
                    if (tag is null) continue;

                    if (identityKey is { Length: > 0 }) return (tag, subKeyName);

                    if (agreed is null) (agreed, source) = (tag, subKeyName);
                    else if (!string.Equals(agreed, tag, StringComparison.Ordinal)) return (null, null);
                }
            }
        }

        return (agreed, source);
    }

    private static IEnumerable<string> ProductNodes(RegistryKey vendor)
    {
        var names = SubKeyNames(vendor)
            .Where(name => name.EndsWith("Launcher", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        return names
            .Where(name => name.Equals("Launcher", StringComparison.OrdinalIgnoreCase))
            .Concat(names.Where(name => !name.Equals("Launcher", StringComparison.OrdinalIgnoreCase)));
    }

    private static string? ReadLanguageValue(RegistryKey entry)
    {
        foreach (var name in LanguageValueNames)
        {
            try
            {
                if (entry.GetValue(name) is string raw && ToBcp47(raw) is { } tag) return tag;
            }
            catch (Exception ex)
                when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return null;
            }
        }

        return null;
    }

    public static string? ToBcp47(string? officialCode) => officialCode?.Trim().ToLowerInvariant() switch
    {
        "zh-cn" => "zh-CN",
        "zh-tw" => "zh-TW",
        "en-us" => "en-US",
        "ja-jp" => "ja-JP",
        "ko-kr" => "ko-KR",
        "de-de" => "de-DE",
        "fr-fr" => "fr-FR",
        "es-mx" => "es-MX",
        "it-it" => "it-IT",
        "id-id" => "id-ID",
        "ru-ru" => "ru-RU",
        "pt-br" => "pt-BR",
        "vi-vn" => "vi-VN",
        "th-th" => "th-TH",
        _ => null,
    };

    private static string? Locate(string? identityKey)
    {
        string? fallback = null;

        foreach (var view in Views)
        {
            foreach (var hive in (ReadOnlySpan<RegistryHive>)[RegistryHive.LocalMachine, RegistryHive.CurrentUser])
            {
                using var baseKey = TryOpenBaseKey(hive, view);
                using var uninstall = TryOpenSubKey(baseKey, UninstallKey);
                if (uninstall is null) continue;

                foreach (var name in SubKeyNames(uninstall))
                {
                    using var entry = TryOpenSubKey(uninstall, name);
                    if (entry is null || !IsHypergryph(entry)) continue;

                    var root = RootFrom(entry);
                    if (root is null) continue;

                    if (identityKey is { Length: > 0 } &&
                        name.Equals(identityKey, StringComparison.OrdinalIgnoreCase))
                    {
                        return root;
                    }

                    fallback ??= root;
                }
            }
        }

        if (fallback is not null) return fallback;
        return Directory.Exists(DefaultRoot) ? DefaultRoot : null;
    }

    private static bool IsHypergryph(RegistryKey entry)
    {
        foreach (var name in (ReadOnlySpan<string>)["Publisher", "DisplayName"])
        {
            if (entry.GetValue(name) is string value &&
                value.Contains(Vendor, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? RootFrom(RegistryKey entry)
    {
        if (entry.GetValue("InstallLocation") is string location && IsExistingDirectory(location, out var direct))
            return direct;

        foreach (var name in (ReadOnlySpan<string>)["DisplayIcon", "UninstallString"])
        {
            if (entry.GetValue(name) is not string raw || string.IsNullOrWhiteSpace(raw)) continue;

            var path = raw.Trim().Trim('"');

            var comma = path.LastIndexOf(',');
            if (comma > 0 && path.AsSpan(comma + 1).TrimStart('-').Length <= 3) path = path[..comma];

            string? parent;
            try { parent = Path.GetDirectoryName(path); }
            catch (ArgumentException) { continue; }

            if (IsExistingDirectory(parent, out var derived)) return derived;
        }

        return null;
    }

    private static bool IsExistingDirectory(string? candidate, out string normalised)
    {
        normalised = "";
        if (string.IsNullOrWhiteSpace(candidate)) return false;

        var trimmed = candidate.Trim().Trim('"').TrimEnd('\\');
        if (trimmed.Length == 0 || !Directory.Exists(trimmed)) return false;

        normalised = trimmed;
        return true;
    }

    private static IReadOnlyList<string> EnumerateGameDirectories(string root)
    {
        var games = Path.Combine(root, "games");
        if (!Directory.Exists(games)) return [];

        try
        {
            return [.. Directory.EnumerateDirectories(games)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static RegistryKey? TryOpenBaseKey(RegistryHive hive, RegistryView view)
    {
        try
        {
            return RegistryKey.OpenBaseKey(hive, view);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static RegistryKey? TryOpenSubKey(RegistryKey? parent, string name)
    {
        if (parent is null) return null;

        try
        {
            return parent.OpenSubKey(name);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static string[] SubKeyNames(RegistryKey key)
    {
        try
        {
            return key.GetSubKeyNames();
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [];
        }
    }
}
