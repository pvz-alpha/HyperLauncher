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
    private ContentUpdate? _loadedUpdate;
    private NoticeTab? _selectedTab;
    private NoticeStrings _strings;
    private int _locateSequence;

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
                .Subscribe(ApplyUpdate)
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

    public bool ShowTabStrip => Tabs.Count > 0;

    /// <summary>切换游戏或发行方时递增，对应官方容器 remount 以重置页签和滚动位置。</summary>
    public int ContextGeneration
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public NoticeStrings Strings
    {
        get => _strings;
        private set => this.RaiseAndSetIfChanged(ref _strings, value);
    }

    /// <summary>当前需要滚动并高亮的公告定位目标；切换页签或刷新内容时清空。</summary>
    public NoticeLocationTarget? LocatedTarget
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public void Load(IReadOnlyList<AnnouncementTab> tabs, bool preserveSelection = true)
    {
        ArgumentNullException.ThrowIfNull(tabs);

        _source = tabs;
        var previousId = preserveSelection ? _selectedTab?.Id : null;

        Tabs.Clear();
        for (var tabIndex = 0; tabIndex < tabs.Count; tabIndex++)
        {
            var tab = tabs[tabIndex];
            var rows = BuildRows(tab);
            if (rows.Count == 0) continue;
            Tabs.Add(new NoticeTab(tab.TabId ?? "", TabTitle(tab), rows, tabIndex));
        }

        var restored = previousId is null
            ? null
            : Tabs.FirstOrDefault(t => string.Equals(t.Id, previousId, StringComparison.Ordinal));
        SelectTabCore(restored ?? Tabs.FirstOrDefault());

        this.RaisePropertyChanged(nameof(HasNotices));
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(ShowTabStrip));
    }

    /// <summary>按当前内容快照的原始页签与条目索引切换到目标页签并发布定位目标，避免空标题过滤或同名项错位。</summary>
    internal bool TryLocate(ContentUpdate update, int sourceTabIndex, int sourceItemIndex)
    {
        if (update.Content is null || update != _content.CurrentUpdate) return false;

        ApplyUpdate(update);

        for (var tabIndex = 0; tabIndex < Tabs.Count; tabIndex++)
        {
            var tab = Tabs[tabIndex];
            if (tab.SourceIndex != sourceTabIndex) continue;

            for (var itemIndex = 0; itemIndex < tab.Items.Count; itemIndex++)
            {
                if (tab.Items[itemIndex].SourceIndex != sourceItemIndex) continue;

                SelectTabCore(tab);
                LocatedTarget = new(tabIndex, itemIndex, ++_locateSequence);
                return true;
            }

            return false;
        }

        return false;
    }

    private void ApplyUpdate(ContentUpdate update)
    {
        var tabs = update.Content?.AnnouncementTabs ?? [];
        var sameGame = _loadedUpdate is { } loaded &&
            string.Equals(loaded.AppCode, update.AppCode, StringComparison.Ordinal) &&
            loaded.Publisher == update.Publisher;
        var sameContext = sameGame &&
            string.Equals(_loadedUpdate?.Language, update.Language, StringComparison.OrdinalIgnoreCase);

        if (sameContext && HasSameTabs(_source, tabs))
        {
            _loadedUpdate = update;
            return;
        }

        _loadedUpdate = update;
        Load(tabs, preserveSelection: sameGame);
        if (!sameGame) ContextGeneration++;
    }

    private static bool HasSameTabs(IReadOnlyList<AnnouncementTab> current, IReadOnlyList<AnnouncementTab> incoming) =>
        current.Count == incoming.Count && current.Zip(incoming).All(static pair =>
            pair.First.TabId == pair.Second.TabId &&
            pair.First.TabName == pair.Second.TabName &&
            pair.First.AnnouncementsOrEmpty.SequenceEqual(pair.Second.AnnouncementsOrEmpty));

    private static List<NoticeItem> BuildRows(AnnouncementTab tab)
    {
        var culture = CultureInfo.CurrentCulture;
        var announcements = tab.AnnouncementsOrEmpty;
        var rows = new List<NoticeItem>(announcements.Count);

        for (var itemIndex = 0; itemIndex < announcements.Count; itemIndex++)
        {
            var announcement = announcements[itemIndex];
            var title = announcement.Content;
            if (string.IsNullOrWhiteSpace(title)) continue;

            rows.Add(new NoticeItem(
                title.Trim(),
                announcement.JumpUrl,
                NoticeDates.Format(announcement.StartsAt, culture),
                announcement.Pin ?? false,
                announcement.NeedToken == true,
                itemIndex));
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
        LocatedTarget = null;
        foreach (var candidate in Tabs) candidate.IsSelected = ReferenceEquals(candidate, tab);
        SelectedTab = tab;
    }


}

/// <summary>公告分类页签的可绑定状态。</summary>
public sealed class NoticeTab(string id, string title, IReadOnlyList<NoticeItem> items, int sourceIndex = -1) : ReactiveObject
{
    public string Id { get; } = id;

    public string Title { get; } = title;

    public IReadOnlyList<NoticeItem> Items { get; } = items;

    internal int SourceIndex { get; } = sourceIndex;

    public bool IsSelected
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }
}

public sealed record NoticeItem(
    string Title,
    string? JumpUrl,
    string DateText,
    bool IsPinned,
    bool NeedsToken,
    int SourceIndex = -1)
{
    public bool CanOpen => SafeLink.IsAllowed(JumpUrl);
}

/// <summary>待在公告列表中滚动显现并高亮的显示坐标与递增序号。</summary>
public readonly record struct NoticeLocationTarget(int TabIndex, int ItemIndex, int Sequence);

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
