using System.Collections.ObjectModel;
using System.Globalization;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Api;

namespace HyperLauncher.ViewModels.Dialogs.Notifications;

public sealed class MessageItem(string id, string category, string content, DateTimeOffset? at, string? jumpUrl, bool pinned, bool needsToken) : ReactiveObject
{
    public string Id { get; } = id;

    public string Category { get; } = category;

    public string Content { get; } = content;

    public DateTimeOffset? At { get; } = at;

    public string? JumpUrl { get; } = jumpUrl;

    public bool IsPinned { get; } = pinned;
    public bool NeedsToken { get; } = needsToken;

    public bool HasLink => !string.IsNullOrWhiteSpace(JumpUrl);

    public string DateText => At?.ToLocalTime().ToString("yyyy/MM/dd", CultureInfo.CurrentCulture) ?? "";

    public bool IsRead
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsUnread));
        }
    }

    public bool IsUnread => !IsRead;
}

/// <summary>服务端消息列表、已读状态和跳转行为的对话框状态。</summary>
public sealed class MessageCenterViewModel : DialogViewModelBase
{

    private static readonly HashSet<string> ReadThisSession = [with(StringComparer.Ordinal)];

    private readonly IContentService _content;
    private readonly ContentLinkService _links;

    public MessageCenterViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IContentService content,
        ContentLinkService links)
        : base(dialogs, localization)
    {
        _content = content;
        _links = links;

        Open = ReactiveCommand.CreateFromTask<MessageItem>(OpenMessageAsync);
        MarkAllRead = ReactiveCommand.Create(MarkEverythingRead);
    }

    public MessageCenterViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IContentService>(),
            AppHost.GetForDesign<ContentLinkService>())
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

    public ReactiveCommand<MessageItem, RxVoid> Open { get; }

    public ReactiveCommand<RxVoid, RxVoid> MarkAllRead { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        Open.ThrownExceptions,
        MarkAllRead.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        _content.Content
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(Rebuild)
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
                    announcement.Pin == true,
                    announcement.NeedToken == true)
                {
                    IsRead = ReadThisSession.Contains(id),
                });
            }
        }

        RaiseCounts();
    }

    private Task OpenMessageAsync(MessageItem message)
    {
        if (!message.IsRead)
        {
            message.IsRead = true;
            ReadThisSession.Add(message.Id);
            RaiseCounts();
        }

        return _links.OpenAsync(message.JumpUrl, message.NeedsToken);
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
