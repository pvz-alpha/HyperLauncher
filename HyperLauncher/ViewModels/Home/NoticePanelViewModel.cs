using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Collections.Concurrent;
using System.Text;
using HyperLauncher.Services.Content;
using HyperSDK.Abstractions;
using HyperSDK.Api;

namespace HyperLauncher.ViewModels.Home;

/// <summary>
/// 公告面板的分类、选择和滚动状态；内容本身由主页内容服务提供。
/// </summary>
public sealed class NoticePanelViewModel : ViewModelBase
{
    private readonly IContentService _content;
    private readonly ILocalizationService _localization;

    private IReadOnlyList<AnnouncementTab> _source = [];
    private NoticeTab? _selectedTab;
    private NoticeStrings _strings;

    public NoticePanelViewModel(IContentService content, ILocalizationService localization, ContentLinkService links)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(localization);

        _content = content;
        _localization = localization;
        _strings = new NoticeStrings(localization);

        SelectTab = ReactiveCommand.Create<NoticeTab?>(SelectTabCore);
        OpenItem = ReactiveCommand.CreateFromTask<NoticeItem?>(item => item is not null
            ? links.OpenAsync(item.JumpUrl, item.NeedsToken)
            : Task.CompletedTask);

        this.WhenActivated(disposables =>
        {
            _content.Updates
                .ObserveOn(AvaloniaScheduler.Instance)
                .Where(update => update == _content.CurrentUpdate)
                .Subscribe(update =>
                {
                    var tabs = update.Content?.AnnouncementTabs ?? [];
                    if (_source.Count == tabs.Count && _source.Zip(tabs).All(static pair =>
                        pair.First.TabId == pair.Second.TabId &&
                        pair.First.TabName == pair.Second.TabName &&
                        pair.First.AnnouncementsOrEmpty.SequenceEqual(pair.Second.AnnouncementsOrEmpty)))
                        return;

                    Load(tabs);
                })
                .DisposeWith(disposables);

            _localization.LanguageChanged
                .Skip(1)
                .ObserveOn(AvaloniaScheduler.Instance)
                .Subscribe(_ =>
                {
                    Strings = new NoticeStrings(_localization);
                    Load(_source);
                })
                .DisposeWith(disposables);

            Signal
                .Merge(SelectTab.ThrownExceptions, OpenItem.ThrownExceptions)
                .Subscribe(static ex => Trace.WriteLine($"[notices] command failed: {ex}"))
                .DisposeWith(disposables);
        });
    }

    public ObservableCollection<NoticeTab> Tabs { get; } = [];

    public ReactiveCommand<NoticeTab?, RxVoid> SelectTab { get; }

    public ReactiveCommand<NoticeItem?, RxVoid> OpenItem { get; }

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

    private static List<NoticeItem> BuildRows(AnnouncementTab tab)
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
                announcement.Pin ?? false,
                announcement.NeedToken == true));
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


}

/// <summary>公告分类页签的可绑定状态。</summary>
public sealed class NoticeTab(string id, string title, IReadOnlyList<NoticeItem> items) : ReactiveObject
{
    public string Id { get; } = id;

    public string Title { get; } = title;

    public IReadOnlyList<NoticeItem> Items { get; } = items;

    public bool IsSelected
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }
}

public sealed record NoticeItem(
    string Title,
    string? JumpUrl,
    DateTimeOffset? StartsAt,
    string DateText,
    bool IsPinned,
    bool NeedsToken)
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
    private static readonly ConcurrentDictionary<string, string> MonthDayPatterns = new(StringComparer.Ordinal);

    public static string Format(DateTimeOffset? timestamp, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (timestamp is not { } value) return "";

        var local = value.ToLocalTime();
        return local.Year == DateTime.Now.Year
            ? local.ToString(MonthDayPattern(culture), culture)
            : local.ToString("d", culture);
    }

    private static string MonthDayPattern(CultureInfo culture) =>
        MonthDayPatterns.GetOrAdd(culture.DateTimeFormat.ShortDatePattern, static pattern =>
            StripYear(pattern) is { Length: > 0 } monthDay ? monthDay : pattern);

    private static string StripYear(string pattern)
    {
        var builder = new StringBuilder(pattern.Length);
        var lastField = 0;
        for (var i = 0; i < pattern.Length;)
        {
            var start = i++;
            var c = pattern[start];
            if (char.IsAsciiLetter(c))
            {
                while (i < pattern.Length && pattern[i] == c) i++;
                if (c == 'y') continue;
                builder.Append(pattern.AsSpan(start, i - start));
                lastField = builder.Length;
                continue;
            }

            if (c is '\'' or '"')
            {
                while (i < pattern.Length && pattern[i] != c) i++;
                if (i < pattern.Length) i++;
            }
            else if (c == '\\' && i < pattern.Length) i++;

            if (lastField > 0) builder.Append(pattern.AsSpan(start, i - start));
        }

        builder.Length = lastField;
        return builder.ToString();
    }
}
