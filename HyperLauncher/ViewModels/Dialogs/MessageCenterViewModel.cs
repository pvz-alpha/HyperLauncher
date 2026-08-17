using System.Collections.ObjectModel;
using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed class MessageItem : ReactiveObject
{
    private bool _isRead;

    public MessageItem(string id, string category, string content, DateTimeOffset? at, string? jumpUrl, bool pinned)
    {
        Id = id;
        Category = category;
        Content = content;
        At = at;
        JumpUrl = jumpUrl;
        IsPinned = pinned;
    }

    public string Id { get; }

    public string Category { get; }

    public string Content { get; }

    public DateTimeOffset? At { get; }

    public string? JumpUrl { get; }

    public bool IsPinned { get; }

    public bool HasLink => !string.IsNullOrWhiteSpace(JumpUrl);

    public string DateText => At?.ToLocalTime().ToString("yyyy/MM/dd", CultureInfo.CurrentCulture) ?? "";

    public bool IsRead
    {
        get => _isRead;
        set
        {
            this.RaiseAndSetIfChanged(ref _isRead, value);
            this.RaisePropertyChanged(nameof(IsUnread));
        }
    }

    public bool IsUnread => !_isRead;
}

public sealed class MessageCenterViewModel : DialogViewModelBase
{

    private static readonly HashSet<string> ReadThisSession = new(StringComparer.Ordinal);

    private readonly IContentService _content;
    private readonly IGameSelectionService _selection;
    private readonly IDialogPlatform _platform;

    public MessageCenterViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IContentService content,
        IGameSelectionService selection,
        IDialogPlatform platform)
        : base(dialogs, localization)
    {
        _content = content;
        _selection = selection;
        _platform = platform;

        Open = ReactiveCommand.Create<MessageItem>(OpenMessage);
        MarkAllRead = ReactiveCommand.Create(MarkEverythingRead);
    }

    public MessageCenterViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IContentService>(),
            AppHost.GetForDesign<IGameSelectionService>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => S["header.message_center"];

    public override string? Subtitle => UnreadCount == 0 ? null : UnreadText;

    public ObservableCollection<MessageItem> Messages { get; } = [];

    public bool HasMessages => Messages.Count > 0;

    public bool IsEmpty => Messages.Count == 0;

    public int UnreadCount => Messages.Count(m => m.IsUnread);

    public string UnreadText => Fill("message.unread_count", UnreadCount.ToString(CultureInfo.CurrentCulture));

    public string EmptyText => S["message.empty"];

    public string MarkAllReadLabel => S["message.mark_all_read"];

    public string OpenLabel => S["message.open"];

    public ReactiveCommand<MessageItem, Unit> Open { get; }

    public ReactiveCommand<Unit, Unit> MarkAllRead { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        Open.ThrownExceptions,
        MarkAllRead.ThrownExceptions,
    ];

    protected override void OnActivated(ActivationDisposable disposables)
    {
        _content.Content
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(Rebuild)
            .DisposeWith(disposables);

        var appCode = _selection.CurrentGame?.AppCode;
        if (string.IsNullOrEmpty(appCode)) return;

        Observable.FromAsync(ct => _content.LoadAsync(appCode, ct))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(static _ => { }, static _ => { })
            .DisposeWith(disposables);
    }

    private void Rebuild(MainContent? content)
    {
        Messages.Clear();

        foreach (var tab in content?.AnnouncementTabs ?? [])
        {
            var category = tab.TabName ?? tab.TabId ?? "";

            foreach (var announcement in tab.AnnouncementsOrEmpty)
            {
                var text = announcement.Content;
                if (string.IsNullOrWhiteSpace(text)) continue;

                var id = $"{category}\u241F{text}\u241F{announcement.StartTimestamp}";

                Messages.Add(new MessageItem(
                    id,
                    category,
                    text,
                    announcement.StartsAt,
                    announcement.JumpUrl,
                    announcement.Pin == true)
                {
                    IsRead = ReadThisSession.Contains(id),
                });
            }
        }

        RaiseCounts();
    }

    private void OpenMessage(MessageItem message)
    {
        if (!message.IsRead)
        {
            message.IsRead = true;
            ReadThisSession.Add(message.Id);
            RaiseCounts();
        }

        if (string.IsNullOrWhiteSpace(message.JumpUrl)) return;
        if (!Uri.TryCreate(message.JumpUrl, UriKind.Absolute, out var uri)) return;

        _platform.OpenUrl(uri);
    }

    private void MarkEverythingRead()
    {
        foreach (var message in Messages)
        {
            message.IsRead = true;
            ReadThisSession.Add(message.Id);
        }

        RaiseCounts();
    }

    private void RaiseCounts()
    {
        this.RaisePropertyChanged(nameof(HasMessages));
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(UnreadCount));
        this.RaisePropertyChanged(nameof(UnreadText));
        this.RaisePropertyChanged(nameof(Subtitle));
    }
}
