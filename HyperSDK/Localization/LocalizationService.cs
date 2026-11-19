using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;

namespace HyperSDK.Localization;

public sealed class LocalizationService : ILocalizationService, IDisposable
{

    private static readonly LocaleInfo[] Locales =
    [
        new("zh-CN", "简体中文", "Chinese (Simplified)"),
        new("zh-TW", "繁體中文", "Chinese (Traditional)"),
        new("en-US", "English", "English"),
        new("ja-JP", "日本語", "Japanese"),
        new("ko-KR", "한국어", "Korean"),
        new("ru-RU", "Русский", "Russian"),
        new("es-MX", "Español", "Spanish"),
        new("pt-BR", "Português (Brasil)", "Portuguese (Brazil)"),
        new("de-DE", "Deutsch", "German"),
        new("fr-FR", "Français", "French"),
        new("th-TH", "ภาษาไทย", "Thai"),
        new("vi-VN", "Tiếng Việt", "Vietnamese"),
        new("id-ID", "Bahasa Indonesia", "Indonesian"),
        new("it-IT", "Italiano", "Italian"),
    ];

    public const string FallbackLanguage = "en-US";

    private static readonly Dictionary<string, string> Empty = new(0, StringComparer.Ordinal);

    private readonly Dictionary<string, Dictionary<string, string>> _cache =
        [with(StringComparer.OrdinalIgnoreCase)];

    private readonly Lock _gate = new();
    private readonly StateSignal<string> _language;
    private readonly Dictionary<string, string> _fallback;

    private Dictionary<string, string> _active;
    private CultureInfo _culture;

    public LocalizationService(string? preferredLanguage = null)
    {
        var tag = Resolve(preferredLanguage);

        _fallback = Load(FallbackLanguage);
        _active = tag == FallbackLanguage ? _fallback : Load(tag);
        _culture = CultureFor(tag);
        _language = new StateSignal<string>(tag);

        ApplyCulture(_culture);
    }

    public string Language => _language.Value;

    public IReadOnlyList<LocaleInfo> Available => Locales;

    public IObservable<string> LanguageChanged => _language;

    public CultureInfo Culture => _culture;

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        var active = _active;
        if (active.TryGetValue(key, out var text))
        {
            return text;
        }

        return _fallback.TryGetValue(key, out text) ? text : key;
    }

    public string Format(string key, params object?[] args)
    {
        var text = Get(key);
        if (args is null || args.Length == 0)
        {
            return text;
        }

        var composite = QtPlaceholders.Present(text) ? QtPlaceholders.ToComposite(text) : text;

        try
        {
            return string.Format(_culture, composite, args);
        }
        catch (FormatException)
        {
            return text;
        }
    }

    public bool Contains(string key) => _active.ContainsKey(key) || _fallback.ContainsKey(key);

    public IReadOnlyCollection<string> Keys => _active.Keys;

    public Task SetLanguageAsync(string language, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var tag = Resolve(language);
        if (string.Equals(tag, _language.Value, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        var catalogue = tag == FallbackLanguage ? _fallback : Load(tag);
        var culture = CultureFor(tag);

        _active = catalogue;
        _culture = culture;
        ApplyCulture(culture);

        _language.OnNext(tag);
        return Task.CompletedTask;
    }

    public void Dispose() => _language.Dispose();

    public static bool IsSupported(string? tag) => Match(tag) is not null;

    private Dictionary<string, string> Load(string tag)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(tag, out var cached))
            {
                return cached;
            }

            var loaded = EmbeddedCatalogue.TryLoad(tag) ?? Empty;
            _cache[tag] = loaded;
            return loaded;
        }
    }

    private static string Resolve(string? requested)
    {
        return Match(requested)
               ?? Match(CultureInfo.CurrentUICulture.Name)
               ?? FallbackLanguage;
    }

    private static string? Match(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        foreach (var locale in Locales)
        {
            if (string.Equals(locale.Tag, tag, StringComparison.OrdinalIgnoreCase))
            {
                return locale.Tag;
            }
        }

        var dash = tag.IndexOf('-');
        var language = dash < 0 ? tag : tag[..dash];

        if (language.Equals("zh", StringComparison.OrdinalIgnoreCase))
        {
            return tag.Contains("Hant", StringComparison.OrdinalIgnoreCase)
                   || tag.Contains("-HK", StringComparison.OrdinalIgnoreCase)
                   || tag.Contains("-MO", StringComparison.OrdinalIgnoreCase)
                ? "zh-TW"
                : "zh-CN";
        }

        foreach (var locale in Locales)
        {
            if (locale.Tag.AsSpan(0, 2).Equals(language, StringComparison.OrdinalIgnoreCase))
            {
                return locale.Tag;
            }
        }

        return null;
    }

    [SuppressMessage("Globalization", "CA1304", Justification = "Tag is one of 14 fixed BCP-47 codes.")]
    private static CultureInfo CultureFor(string tag)
    {
        try
        {
            return CultureInfo.GetCultureInfo(tag);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    private static void ApplyCulture(CultureInfo culture)
    {
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
