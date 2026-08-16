using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Text;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using ReactiveUI;

namespace HyperLauncher.ViewModels;

public sealed class NoticePanelViewModel : ViewModelBase
{
    private readonly IContentService _content;
    private readonly ILocalizationService _localization;

    private IReadOnlyList<AnnouncementTab> _source = [];
    private NoticeTab? _selectedTab;
    private NoticeStrings _strings;

    public NoticePanelViewModel()
        : this(Resolve<IContentService>(), Resolve<ILocalizationService>())
    {
    }

    public NoticePanelViewModel(IContentService content, ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(localization);

        _content = content;
        _localization = localization;
        _strings = new NoticeStrings(localization);

        SelectTab = ReactiveCommand.Create<NoticeTab?>(SelectTabCore);
        OpenItem = ReactiveCommand.Create<NoticeItem?>(item => { SafeLink.Open(item?.JumpUrl); });

        this.WhenActivated(disposables =>
        {
            _content.Content
                .DistinctUntilChanged()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(c => Load(c?.AnnouncementTabs ?? []))
                .DisposeWith(disposables);

            _localization.LanguageChanged
                .Skip(1)
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(_ =>
                {
                    Strings = new NoticeStrings(_localization);
                    Load(_source);
                })
                .DisposeWith(disposables);

            Observable
                .Merge(SelectTab.ThrownExceptions, OpenItem.ThrownExceptions)
                .Subscribe(static ex => Trace.WriteLine($"[notices] command failed: {ex}"))
                .DisposeWith(disposables);
        });
    }

    public ObservableCollection<NoticeTab> Tabs { get; } = [];

    public ReactiveCommand<NoticeTab?, Unit> SelectTab { get; }

    public ReactiveCommand<NoticeItem?, Unit> OpenItem { get; }

    public NoticeTab? SelectedTab
    {
        get => _selectedTab;
        private set
        {
            this.RaiseAndSetIfChanged(ref _selectedTab, value);
            this.RaisePropertyChanged(nameof(Items));
        }
    }

    public IReadOnlyList<NoticeItem> Items => _selectedTab?.Items ?? [];

    public bool HasNotices => Tabs.Count > 0;

    public bool IsEmpty => Tabs.Count == 0;

    public bool ShowTabStrip => Tabs.Count > 1;

    public NoticeStrings Strings
    {
        get => _strings;
        private set => this.RaiseAndSetIfChanged(ref _strings, value);
    }

    public void Load(IReadOnlyList<AnnouncementTab> tabs)
    {
        ArgumentNullException.ThrowIfNull(tabs);

        _source = tabs;
        var previousId = _selectedTab?.Id;

        Tabs.Clear();
        foreach (var tab in tabs)
        {
            var rows = BuildRows(tab);
            if (rows.Count == 0) continue;  
            Tabs.Add(new NoticeTab(tab.TabId ?? "", TabTitle(tab), rows));
        }

        var restored = Tabs.FirstOrDefault(t => string.Equals(t.Id, previousId, StringComparison.Ordinal));
        SelectTabCore(restored ?? Tabs.FirstOrDefault());

        this.RaisePropertyChanged(nameof(HasNotices));
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(ShowTabStrip));
    }

    private List<NoticeItem> BuildRows(AnnouncementTab tab)
    {
        var culture = CultureInfo.CurrentCulture;
        var rows = new List<NoticeItem>(tab.AnnouncementsOrEmpty.Count);

        foreach (var announcement in tab.AnnouncementsOrEmpty)
        {
            var title = announcement.Content;
            if (string.IsNullOrWhiteSpace(title)) continue;  

            rows.Add(new NoticeItem(
                title.Trim(),
                announcement.JumpUrl,
                announcement.StartsAt,
                NoticeDates.Format(announcement.StartsAt, culture),
                announcement.Pin ?? false));
        }

        return rows;
    }

    private string TabTitle(AnnouncementTab tab)
    {
        if (!string.IsNullOrWhiteSpace(tab.TabName)) return tab.TabName.Trim();

        var id = tab.TabId ?? "";
        if (id.Contains("news", StringComparison.OrdinalIgnoreCase)) return Strings.TabNews;
        if (id.Contains("act", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("event", StringComparison.OrdinalIgnoreCase))
        {
            return Strings.TabActivity;
        }

        return Strings.TabAnnouncement;
    }

    private void SelectTabCore(NoticeTab? tab)
    {
        foreach (var candidate in Tabs) candidate.IsSelected = ReferenceEquals(candidate, tab);
        SelectedTab = tab;
    }

    private static T Resolve<T>() where T : notnull =>
        AppHost.IsBuilt ? AppHost.Get<T>() : AppHost.GetForDesign<T>();
}

public sealed class NoticeTab : ReactiveObject
{
    private bool _isSelected;

    public NoticeTab(string id, string title, IReadOnlyList<NoticeItem> items)
    {
        Id = id;
        Title = title;
        Items = items;
    }

    public string Id { get; }

    public string Title { get; }

    public IReadOnlyList<NoticeItem> Items { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => this.RaiseAndSetIfChanged(ref _isSelected, value);
    }
}

public sealed record NoticeItem(
    string Title,
    string? JumpUrl,
    DateTimeOffset? StartsAt,
    string DateText,
    bool IsPinned)
{
    public bool CanOpen => SafeLink.IsAllowed(JumpUrl);

    public string? Timestamp => StartsAt is { } ts
        ? ts.ToLocalTime().ToString("f", CultureInfo.CurrentCulture)
        : null;
}

public sealed class NoticeStrings
{
    public NoticeStrings(ILocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(loc);

        TabAnnouncement = loc["notice.tab_announcement"];   
        TabNews = loc["notice.tab_news"];                   
        TabActivity = loc["notice.tab_activity"];           
        Empty = loc["notice.no_announcements"];             
        Pinned = loc["notice.pinned"];                      
    }

    public string TabAnnouncement { get; }

    public string TabNews { get; }

    public string TabActivity { get; }

    public string Empty { get; }

    public string Pinned { get; }
}

public static class NoticeDates
{
    private static readonly Dictionary<string, string> PatternCache = [];

    public static string Format(DateTimeOffset? timestamp, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (timestamp is not { } value) return "";

        var local = value.ToLocalTime();
        return local.Year == DateTime.Now.Year
            ? local.ToString(MonthDayPattern(culture), culture)
            : local.ToString("d", culture);
    }

    private static string MonthDayPattern(CultureInfo culture)
    {
        var key = culture.Name;
        lock (PatternCache)
        {
            if (PatternCache.TryGetValue(key, out var cached)) return cached;
        }

        var pattern = StripYear(culture.DateTimeFormat.ShortDatePattern);
        if (pattern.Length == 0) pattern = culture.DateTimeFormat.ShortDatePattern;

        lock (PatternCache)
        {
            PatternCache[key] = pattern;
        }

        return pattern;
    }

    private static string StripYear(string pattern)
    {
        var tokens = Tokenize(pattern);
        tokens.RemoveAll(static t => t.Kind == TokenKind.Field && t.Text[0] == 'y');

        while (tokens.Count > 0 && tokens[0].Kind != TokenKind.Field) tokens.RemoveAt(0);
        while (tokens.Count > 0 && tokens[^1].Kind != TokenKind.Field) tokens.RemoveAt(tokens.Count - 1);

        var builder = new StringBuilder(pattern.Length);
        foreach (var token in tokens) builder.Append(token.Text);
        return builder.ToString();
    }

    private static List<Token> Tokenize(string pattern)
    {
        var tokens = new List<Token>();

        for (var i = 0; i < pattern.Length;)
        {
            var c = pattern[i];

            if (c is '\'' or '"')
            {
                var start = i++;
                while (i < pattern.Length && pattern[i] != c) i++;
                if (i < pattern.Length) i++;
                tokens.Add(new Token(TokenKind.Literal, pattern[start..i]));
            }
            else if (c == '\\' && i + 1 < pattern.Length)
            {
                tokens.Add(new Token(TokenKind.Literal, pattern.Substring(i, 2)));
                i += 2;
            }
            else if (char.IsAsciiLetter(c))
            {
                var start = i;
                while (i < pattern.Length && pattern[i] == c) i++;
                tokens.Add(new Token(TokenKind.Field, pattern[start..i]));
            }
            else
            {
                var start = i;
                while (i < pattern.Length && !char.IsAsciiLetter(pattern[i]) && pattern[i] is not ('\'' or '"' or '\\')) i++;
                tokens.Add(new Token(TokenKind.Separator, pattern[start..i]));
            }
        }

        return tokens;
    }

    private enum TokenKind
    {
        Field,
        Literal,
        Separator,
    }

    private readonly record struct Token(TokenKind Kind, string Text);
}
