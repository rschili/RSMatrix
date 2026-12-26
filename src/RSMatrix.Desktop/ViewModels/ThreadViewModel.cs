using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The replies to one message, shown as their own conversation below the room.</summary>
public sealed partial class ThreadViewModel : ConversationViewModel
{
    public ThreadViewModel(RoomViewModel room, string rootEventId, ChatViewModel chat)
        : base(chat, room.Timeline.Messages)
    {
        Room = room;
        RootEventId = rootEventId;
    }

    public override RoomViewModel Room { get; }

    public string RootEventId { get; }

    public override string? ThreadRootId => RootEventId;

    public override string Title => Root?.PreviewText ?? "Thread";

    public override string ComposerPlaceholder => "Reply in thread";

    /// <summary>The message that started the thread, once it is loaded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(ThreadRoot), nameof(IsThreadRootMissing))]
    public partial MessageViewModel? Root { get; internal set; }

    public override MessageViewModel? ThreadRoot => Root;

    public int ReplyCount => Timeline.MessageCount;

    public bool HasReplies => ReplyCount > 0;

    public string ReplyCountText => ReplyCount == 1 ? "1 reply" : $"{ReplyCount} replies";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastReplyText))]
    public partial DateTimeOffset LastActivity { get; private set; }

    public string LastReplyText => $"Last reply {FormatActivity(LastActivity, DateTimeOffset.Now)}";

    internal void AddOlderMessages(IReadOnlyList<Message> messages)
    {
        var viewModels = messages.Select(CreateMessageViewModel).ToList();
        if (Timeline.Prepend(viewModels) == 0)
            return;
        OnMessageAdded(viewModels[^1]);
    }

    /// <summary>The room loads its messages again, including the replies in this thread.</summary>
    internal void ClearMessages()
    {
        Timeline.Clear();
        NotifyReplyCountChanged();
    }

    internal void RefreshTimes() => OnPropertyChanged(nameof(LastReplyText));

    internal void RefreshTitle() => OnPropertyChanged(nameof(Title));

    internal override Task JumpToMessageAsync(string eventId)
    {
        if (eventId == RootEventId && Root is { } root)
        {
            ScrollTo(root);
            return Task.CompletedTask;
        }
        if (Timeline.Messages.Find(eventId) is { } loaded && Timeline.Items.Contains(loaded))
        {
            ScrollTo(loaded);
            return Task.CompletedTask;
        }
        if ((Timeline.Messages.Find(eventId) ?? Timeline.Messages.FindLoadedTarget(eventId)) is { ThreadRootId: null })
        {
            Chat.SelectedConversation = Room;
            return Room.JumpToMessageAsync(eventId);
        }
        return Task.CompletedTask;
    }

    internal void ApplyServerUnread(UnreadCount? count)
    {
        if (count is { NotificationCount: > 0 } || count is { MentionCount: > 0 })
        {
            UnreadCount = count.NotificationCount;
            HasMention = count.MentionCount > 0;
            HasUnread = true;
        }
        else if (UnreadCount > 0 || HasMention)
        {
            UnreadCount = 0;
            HasMention = false;
            HasUnread = false;
        }
    }

    internal void CountUnread()
    {
        UnreadCount++;
        HasUnread = true;
    }

    internal void ClearUnread()
    {
        UnreadCount = 0;
        HasMention = false;
        HasUnread = false;
    }

    protected override void OnMessageAdded(MessageViewModel message)
    {
        NotifyReplyCountChanged();
        if (message.Timestamp > LastActivity)
            LastActivity = message.Timestamp;
    }

    private void NotifyReplyCountChanged()
    {
        OnPropertyChanged(nameof(ReplyCount));
        OnPropertyChanged(nameof(HasReplies));
        OnPropertyChanged(nameof(ReplyCountText));
    }
}

/// <summary>Sidebar entry that opens the threads of a room that don't fit below it.</summary>
public sealed partial class MoreThreadsViewModel(RoomViewModel room) : ObservableObject
{
    public RoomViewModel Room { get; } = room;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text))]
    public partial IReadOnlyList<ThreadViewModel> Threads { get; internal set; } = [];

    public string Text => Threads.Count == 1 ? "1 more thread" : $"{Threads.Count} more threads";
}
