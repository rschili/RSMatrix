using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class RoomViewModel : ConversationViewModel
{
    private const int HistoryPageSize = 30;
    private readonly Dictionary<string, ThreadViewModel> _threadsByRootId = new(StringComparer.Ordinal);
    private string? _oldestLoadedEventId;
    private string? _previewEventId;
    private ChatRoomInfo _info;
    private bool _isSeen;

    public RoomViewModel(ChatRoomInfo info, ChatViewModel chat)
        : base(chat, new RoomMessages(chat.CurrentUser.UserId))
    {
        RoomId = info.RoomId;
        HasMoreHistory = true;
        MoreThreads = new MoreThreadsViewModel(this);
        _info = info;
        Update(info);
        Timeline.Messages.ReplyTargetMissing += eventId => _ = LoadReplyTargetAsync(eventId);
    }

    public string RoomId { get; }

    public override RoomViewModel Room => this;

    public override string? ThreadRootId => null;

    public override string Title => Name;

    public override string ComposerPlaceholder => IsDirect ? $"Message {Name}" : $"Message #{Name}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    public partial string Name { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsEncrypted { get; private set; }

    [ObservableProperty]
    public partial bool IsDirect { get; private set; }

    /// <summary>The room's picture as an mxc:// URI, or null for the letter badge.</summary>
    [ObservableProperty]
    public partial string? AvatarUrl { get; private set; }

    [ObservableProperty]
    public partial string LastMessagePreview { get; private set; } = "";

    [ObservableProperty]
    public partial DateTimeOffset LastActivity { get; private set; }

    /// <summary>Threads with at least one reply, most recently active first.</summary>
    public IEnumerable<ThreadViewModel> ActiveThreads
        => _threadsByRootId.Values.Where(t => t.HasReplies).OrderByDescending(t => t.LastActivity);

    /// <summary>The sidebar entry for threads that don't fit below the room.</summary>
    public MoreThreadsViewModel MoreThreads { get; }

    public void Update(ChatRoomInfo info)
    {
        _info = info;
        ApplyReadState();
        Name = info.Name;
        IsEncrypted = info.IsEncrypted;
        IsDirect = info.IsDirect;
        AvatarUrl = info.AvatarUrl;
        OnPropertyChanged(nameof(ComposerPlaceholder));
    }

    /// <summary>
    /// The room is open and the window has focus. Its badge and bold name are hidden then, since the room is marked as
    /// read right away and the counts drop a moment later.
    /// </summary>
    internal bool IsSeen
    {
        get => _isSeen;
        set
        {
            _isSeen = value;
            ApplyReadState();
        }
    }

    private void ApplyReadState()
    {
        UnreadCount = _isSeen ? 0 : _info.NotificationCount;
        HasUnread = !_isSeen && (_info.HasUnread || _info.NotificationCount > 0);
        HasMention = !_isSeen && _info.MentionCount > 0;
    }

    public ThreadViewModel GetOrCreateThread(string rootEventId)
    {
        if (_threadsByRootId.TryGetValue(rootEventId, out var thread))
            return thread;
        thread = new ThreadViewModel(this, rootEventId, Chat);
        _threadsByRootId.Add(rootEventId, thread);
        if (Timeline.Messages.Find(rootEventId) is { } root)
            LinkThread(root, thread);
        else
            _ = LoadThreadRootAsync(thread);
        return thread;
    }

    /// <summary>Shows an edit or deletion wherever the message appears.</summary>
    internal void ApplyMessageUpdate(ChatMessage message)
    {
        Timeline.Messages.ApplyUpdate(message);
        if (_threadsByRootId.TryGetValue(message.EventId, out var thread) && thread.Root is { } root)
        {
            // A thread root loaded on its own isn't in the room's messages.
            if (root != Timeline.Messages.Find(message.EventId))
                root.ApplyContent(message);
            thread.RefreshTitle();
        }
        if (message.EventId == _previewEventId)
            SetPreview(message);
    }

    private async Task LoadReplyTargetAsync(string eventId)
    {
        if (await LoadMessageAsync(eventId) is { } target && !Timeline.Messages.Contains(eventId))
            Timeline.Messages.AddLoadedReplyTarget(CreateMessageViewModel(target));
    }

    private async Task LoadThreadRootAsync(ThreadViewModel thread)
    {
        if (await LoadMessageAsync(thread.RootEventId) is { } root && thread.Root == null)
            thread.Root = CreateMessageViewModel(root);
    }

    /// <summary>A message outside the loaded history. Null when it can't be loaded; the preview then says so.</summary>
    private async Task<ChatMessage?> LoadMessageAsync(string eventId)
    {
        try
        {
            return await Chat.Session.GetMessageAsync(RoomId, eventId, Chat.Lifetime);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Adds a message to the main timeline or its thread. Returns false for duplicates.</summary>
    internal bool AddReceivedMessage(ChatMessage message)
        => message.ThreadRootId is { } rootId
            ? GetOrCreateThread(rootId).AddLiveMessage(message)
            : AddLiveMessage(message);

    public void RefreshTimes()
    {
        foreach (var thread in _threadsByRootId.Values)
            thread.RefreshTimes();
    }

    protected override async Task LoadOlderAsync(CancellationToken cancellationToken)
    {
        // Pages can come back without text messages for the main timeline, so keep going until something new shows up.
        var added = 0;
        while (added == 0 && HasMoreHistory)
        {
            var page = await Chat.Session.LoadHistoryAsync(RoomId, _oldestLoadedEventId, HistoryPageSize, cancellationToken);
            if (page.Messages.Count > 0)
                _oldestLoadedEventId = page.Messages[0].EventId;
            HasMoreHistory = page.HasMore;

            var mainMessages = page.Messages.Where(m => m.ThreadRootId == null).ToList();
            var mainViewModels = mainMessages.Select(CreateMessageViewModel).ToList();
            added = Timeline.Prepend(mainViewModels);
            foreach (var message in mainViewModels)
                OnMessageShown(message);
            if (mainMessages.Count > 0)
                OnMessageAdded(mainMessages[^1]);

            foreach (var threadMessages in page.Messages.Where(m => m.ThreadRootId != null).GroupBy(m => m.ThreadRootId!))
                GetOrCreateThread(threadMessages.Key).AddOlderMessages(threadMessages.ToList());
        }
        Chat.RefreshSidebar();
    }

    protected override void OnMessageAdded(ChatMessage message)
    {
        if (message.Timestamp < LastActivity)
            return;
        LastActivity = message.Timestamp;
        SetPreview(message);
    }

    private void SetPreview(ChatMessage message)
    {
        _previewEventId = message.EventId;
        var preview = message.IsDeleted ? "Message deleted"
            : message.Kind == ChatMessageKind.Image ? "Image"
            : PlainTextParser.ToPreview(message.Body);
        var isMine = message.Sender.UserId == Chat.CurrentUser.UserId;
        LastMessagePreview = IsDirect && !isMine ? preview : $"{(isMine ? "You" : message.Sender.DisplayName)}: {preview}";
    }

    protected override void OnMessageShown(MessageViewModel message)
    {
        if (_threadsByRootId.TryGetValue(message.EventId, out var thread))
            LinkThread(message, thread);
    }

    private static void LinkThread(MessageViewModel root, ThreadViewModel thread)
    {
        root.Thread = thread;
        thread.Root = root;
    }
}
