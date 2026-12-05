using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class RoomViewModel : ConversationViewModel
{
    private const int HistoryPageSize = 30;
    // Further back, the room opens at the newest message even with the setting to open at the first unread one.
    private const int MaxMessagesToFirstUnread = 300;
    private readonly Dictionary<string, ThreadViewModel> _threadsByRootId = new(StringComparer.Ordinal);
    private string? _oldestLoadedEventId;
    private int _reloadCount;
    private string? _previewEventId;
    private ChatRoomInfo _info;
    private bool _isSeen;
    private MessageViewModel? _newestSeenWhileScrolledUp;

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
    [NotifyPropertyChangedFor(nameof(Title), nameof(DirectChatNote))]
    public partial string Name { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CardDetailText))]
    public partial bool IsEncrypted { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTopic))]
    public partial string? Topic { get; private set; }

    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);

    /// <summary>The room's main address, else its room ID, for people to look up and copy.</summary>
    [ObservableProperty]
    public partial string Address { get; private set; } = "";

    /// <summary>The line below the name in the room card, like "Encrypted · 3 members".</summary>
    public string? CardDetailText
    {
        get
        {
            var parts = new[] { IsEncrypted ? "Encrypted" : null, HasMemberCount ? MemberCountToolTip : null }.OfType<string>().ToList();
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DirectChatNote))]
    public partial bool IsDirect { get; private set; }

    [ObservableProperty]
    public partial bool IsFavourite { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDefaultNotificationMode), nameof(IsAllMessagesMode), nameof(IsMentionsOnlyMode), nameof(IsMuted))]
    public partial ChatNotificationMode NotificationMode { get; private set; }

    /// <summary>What <see cref="ChatNotificationMode.Default"/> means here: all messages or mentions only.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultNotificationModeText))]
    public partial ChatNotificationMode DefaultNotificationMode { get; private set; } = ChatNotificationMode.AllMessages;

    public bool IsDefaultNotificationMode => NotificationMode == ChatNotificationMode.Default;
    public bool IsAllMessagesMode => NotificationMode == ChatNotificationMode.AllMessages;
    public bool IsMentionsOnlyMode => NotificationMode == ChatNotificationMode.MentionsOnly;
    public bool IsMuted => NotificationMode == ChatNotificationMode.Mute;

    public string DefaultNotificationModeText
        => DefaultNotificationMode == ChatNotificationMode.MentionsOnly ? "Mentions only" : "All messages";

    /// <summary>The room's picture as an mxc:// URI, or null for the letter badge.</summary>
    [ObservableProperty]
    public partial string? AvatarUrl { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMemberCount), nameof(MemberCountToolTip), nameof(DirectChatNote), nameof(CardDetailText))]
    public partial int JoinedMemberCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MemberCountToolTip), nameof(DirectChatNote), nameof(CardDetailText))]
    public partial int InvitedMemberCount { get; private set; }

    public bool HasMemberCount => JoinedMemberCount > 0;

    /// <summary>Tells the user in a direct chat that nobody else has joined yet, or that everyone else left. Null otherwise.</summary>
    public string? DirectChatNote => IsDirect && JoinedMemberCount == 1
        ? InvitedMemberCount > 0 ? $"{Name} hasn't accepted your invite yet. They'll see your messages once they join."
            : "Nobody else is in this chat anymore. Your messages won't reach anyone."
        : null;

    /// <summary>What the current user may do here. Actions they may not take are hidden.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendMessages), nameof(IsReadOnly))]
    public partial ChatRoomPermissions Permissions { get; private set; } = ChatRoomPermissions.All;

    /// <summary>The room was upgraded; the conversation continues in a new room the user can join.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendMessages), nameof(IsReadOnly))]
    public partial bool IsUpgraded { get; private set; }

    /// <summary>Whether the composer shows. Upgraded rooms point to the new room instead.</summary>
    public bool CanSendMessages => Permissions.SendMessages && !IsUpgraded;

    public bool IsReadOnly => !Permissions.SendMessages && !IsUpgraded;

    public string MemberCountToolTip
    {
        get
        {
            var joined = JoinedMemberCount == 1 ? "1 member" : $"{JoinedMemberCount} members";
            return InvitedMemberCount > 0 ? $"{joined}, {InvitedMemberCount} invited" : joined;
        }
    }

    [RelayCommand]
    private void AskToLeave() => Chat.AskToLeave(this);

    [RelayCommand]
    private Task JoinReplacementRoom() => Chat.JoinReplacementRoomAsync(this);

    [RelayCommand]
    private void AskToInvite() => Chat.AskToInvite(this);

    [RelayCommand]
    private void OpenRoomSettings() => Chat.OpenRoomSettings(this);

    [RelayCommand]
    private Task ToggleFavourite() => Chat.SetFavouriteAsync(this, !IsFavourite);

    [RelayCommand]
    private Task SetNotificationMode(ChatNotificationMode mode) => Chat.SetNotificationModeAsync(this, mode);

    /// <summary>The latest problem with this room, shown while it is open, until dismissed.</summary>
    public string? Issue { get; internal set; }

    /// <summary>Who else is typing, like "Alice is typing…", or null.</summary>
    [ObservableProperty]
    public partial string? TypingText { get; internal set; }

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
        Topic = info.Topic;
        Address = info.Alias ?? info.RoomId;
        IsDirect = info.IsDirect;
        IsFavourite = info.IsFavourite;
        NotificationMode = info.NotificationMode;
        DefaultNotificationMode = info.DefaultNotificationMode;
        AvatarUrl = info.AvatarUrl;
        JoinedMemberCount = info.JoinedMemberCount;
        InvitedMemberCount = info.InvitedMemberCount;
        Permissions = info.Permissions;
        IsUpgraded = info.IsUpgraded;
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

    internal override void ReportSeen(MessageViewModel message)
    {
        if (!message.IsSent || !_isSeen)
            return;
        if (_newestSeenWhileScrolledUp is not { } newest || Timeline.Items.IndexOf(message) > Timeline.Items.IndexOf(newest))
            _newestSeenWhileScrolledUp = message;
    }

    /// <summary>
    /// Marks the room as read up to the newest message the user saw while scrolled up, when they leave the room or the
    /// window. At the bottom, the whole room is marked as read already.
    /// </summary>
    internal void MarkSeenAsRead()
    {
        var newest = _newestSeenWhileScrolledUp;
        _newestSeenWhileScrolledUp = null;
        if (newest != null && !IsAtNewest)
            _ = Chat.MarkAsReadUpToAsync(this, newest.EventId);
    }

    private int _openRequest;

    /// <summary>The room looks for its first unread message to open at. It isn't marked as read meanwhile.</summary>
    internal bool IsOpening { get; private set; }

    /// <summary>
    /// The user opens the room: shows the "New" line and, with <paramref name="atFirstUnread"/>, loads history up to it
    /// and opens there. When it's further back than <see cref="MaxMessagesToFirstUnread"/>, the room opens at the newest
    /// message.
    /// </summary>
    internal async Task OpenAsync(bool atFirstUnread)
    {
        var request = ++_openRequest;
        IsOpening = atFirstUnread;
        try
        {
            await ShowUnreadLineAsync(keepLine: false);
            if (!atFirstUnread || Timeline.FirstUnreadEventId is not { } eventId)
                return;
            while (request == _openRequest && Chat.SelectedConversation == this && !Timeline.Messages.Contains(eventId) &&
                   HasMoreHistory && HistoryError == null && Timeline.MessageCount < MaxMessagesToFirstUnread)
            {
                // The view or the chat may have started loading already.
                if (LoadOlderMessagesCommand.ExecutionTask is { IsCompleted: false } running)
                    await running;
                else
                    await LoadOlderMessagesCommand.ExecuteAsync(null);
            }
            if (request == _openRequest && Chat.SelectedConversation == this && Timeline.Messages.Find(eventId) is { } message &&
                Timeline.Items.Contains(message))
            {
                IsAtNewest = false;
                OpenAt = message;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (request == _openRequest && IsOpening)
            {
                IsOpening = false;
                Chat.MarkSelectedRoomAsReadIfSeen();
            }
        }
    }

    private int _unreadLineRequest;

    /// <summary>
    /// The user comes to the room: the "New" line moves above the first message they haven't read. Call it before marking
    /// the room as read.
    /// </summary>
    /// <param name="keepLine">Keeps a line the user is still looking at when nothing new arrived.</param>
    internal async Task ShowUnreadLineAsync(bool keepLine)
    {
        var request = ++_unreadLineRequest;
        string? eventId;
        try
        {
            eventId = await Chat.Session.GetFirstUnreadEventIdAsync(RoomId, Chat.Lifetime);
        }
        catch (Exception)
        {
            return;
        }
        if (request == _unreadLineRequest && (eventId != null || !keepLine))
            Timeline.FirstUnreadEventId = eventId;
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

    /// <summary>
    /// The session missed messages after the loaded ones. Drops what's loaded here and in the threads, and loads the
    /// newest messages again while the room is open.
    /// </summary>
    internal void ReloadMessages()
    {
        _reloadCount++;
        Timeline.Messages.Clear();
        Timeline.Clear();
        foreach (var thread in _threadsByRootId.Values)
            thread.ClearMessages();
        _oldestLoadedEventId = null;
        _newestSeenWhileScrolledUp = null;
        HasMoreHistory = true;
        HistoryError = null;
        if (Chat.SelectedConversation?.Room == this && LoadOlderMessagesCommand.CanExecute(null))
            LoadOlderMessagesCommand.Execute(null);
    }

    protected override async Task LoadOlderAsync(CancellationToken cancellationToken)
    {
        // Pages can come back without text messages for the main timeline, so keep going until something new shows up.
        var added = 0;
        while (added == 0 && HasMoreHistory)
        {
            var reloadCount = _reloadCount;
            var page = await Chat.Session.LoadHistoryAsync(RoomId, _oldestLoadedEventId, HistoryPageSize, cancellationToken);
            // The messages were reloaded meanwhile, so the page may not fit to them. Load the newest page instead.
            if (reloadCount != _reloadCount)
                continue;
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

    /// <summary>Shows the newest message the session holds, after ignoring someone or no longer ignoring them.</summary>
    internal void RefreshPreview()
    {
        if (Chat.Session.GetLatestMessage(RoomId) is { } latest && latest.EventId != _previewEventId)
            SetPreview(latest);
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
