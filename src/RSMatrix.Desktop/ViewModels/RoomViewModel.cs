using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class RoomViewModel : ConversationViewModel
{
    private const int HistoryPageSize = 30;
    // Further back, the room opens at the newest message even with the setting to open at the first unread one.
    private const int MaxMessagesToFirstUnread = 300;
    private readonly Dictionary<string, ThreadViewModel> _threadsByRootId = new(StringComparer.Ordinal);
    private Message? _oldestLoadedMessage;
    private Message? _newestLoadedMessage;
    // Thread replies loaded while the timeline ends before the newest message. They go to their threads once it reaches it.
    private readonly List<ChatMessage> _threadRepliesWhileAway = [];
    // Messages not sent yet, set aside while the timeline shows messages far back.
    private readonly List<MessageViewModel> _unsentWhileAway = [];
    private int _jumpRequest;
    private int _reloadCount;
    private string? _previewEventId;
    private ChatMessage? _previewMessage;
    private bool _isSeen;
    private MessageViewModel? _newestSeenWhileScrolledUp;

    public RoomViewModel(Room model, ChatViewModel chat)
        : base(chat, new RoomMessages(chat.CurrentUser.UserId))
    {
        Model = model;
        HasMoreHistory = true;
        MoreThreads = new MoreThreadsViewModel(this);
        Refresh();
        Timeline.Messages.ReplyTargetMissing += eventId => _ = LoadReplyTargetAsync(eventId);
    }

    public Room Model { get; }
    public string RoomId => Model.RoomId.Full;

    public override RoomViewModel Room => this;

    public override string? ThreadRootId => null;

    public override string Title => Name;

    public override string? TitleColorUserId => DirectPartnerUserId;

    public override string ComposerPlaceholder => IsDirect ? $"Message {Name}" : $"Message #{Name}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(DirectChatNote), nameof(ComposerPlaceholder))]
    public partial string Name { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CardDetailText), nameof(CanEnableEncryption), nameof(ShowEnableEncryption),
        nameof(HasEncryptionWarning), nameof(ShowNormalEncryptedShield), nameof(EncryptionShieldToolTip))]
    public partial bool IsEncrypted { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEncryptionWarning), nameof(ShowNormalEncryptedShield), nameof(EncryptionShieldToolTip))]
    public partial IReadOnlyList<ChatUser> FlaggedMembers { get; private set; } = [];

    [ObservableProperty]
    public partial bool HasSevereEncryptionNotice { get; private set; }

    public bool HasEncryptionWarning => IsEncrypted && FlaggedMembers.Count > 0;

    public bool ShowNormalEncryptedShield => IsEncrypted && FlaggedMembers.Count == 0;

    public string EncryptionShieldToolTip => FlaggedMembers.Count switch
    {
        0 => "End-to-end encrypted",
        1 => $"Encryption warning for {FlaggedMembers[0].DisplayName}. Click to review.",
        _ => $"Encryption warnings for {string.Join(", ", FlaggedMembers.Select(u => u.DisplayName))}. Click to review.",
    };

    [RelayCommand]
    private void ReviewEncryptionWarning() => Chat.ReviewRoomEncryptionWarnings(this);

    /// <summary>The other person in a 1-on-1 direct chat, when known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DirectPartnerUserId), nameof(TitleColorUserId), nameof(CanSetDirectPartnerColor),
        nameof(HasCustomDirectPartnerColor), nameof(CanVerifyDirectPartner))]
    public partial ChatUser? DirectPartner { get; private set; }

    public string? DirectPartnerUserId => IsDirect ? DirectPartner?.UserId : null;

    public bool CanSetDirectPartnerColor => IsDirect && DirectPartner != null;

    public bool HasCustomDirectPartnerColor => DirectPartnerUserId is { } userId && Chat.UserColors.ContainsKey(userId);

    internal void RefreshDirectPartnerColor() => OnPropertyChanged(nameof(HasCustomDirectPartnerColor));

    [RelayCommand]
    private void SetDirectPartnerColor()
    {
        if (IsDirect && DirectPartner is { } partner)
            Chat.OpenUserColorDialog(partner);
    }

    [RelayCommand]
    private void ResetDirectPartnerColor()
    {
        if (DirectPartnerUserId is { } userId)
            Chat.SetUserColor(userId, null);
    }

    public bool CanVerifyDirectPartner
    {
        get
        {
            if (!IsDirect || DirectPartner is not { } partner || Chat.IsUserIgnored(partner.UserId))
                return false;
            var encryption = Chat.GetUserEncryption(partner.UserId);
            var isVerified = encryption is { IsVerified: true, Notice: null };
            var isSevere = encryption?.Notice?.Kind == ChatUserEncryptionNoticeKind.VerifiedIdentityChanged;
            return !isVerified && !isSevere;
        }
    }

    internal void RefreshDirectPartnerVerification() => OnPropertyChanged(nameof(CanVerifyDirectPartner));

    [RelayCommand]
    private void VerifyDirectPartner()
    {
        if (DirectPartner is { } partner && CanVerifyDirectPartner)
            Chat.StartUserVerification(partner);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTopic))]
    public partial string? Topic { get; private set; }

    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);

    /// <summary>The room's main address, else its room ID, for people to look up and copy.</summary>
    [ObservableProperty]
    public partial string Address { get; private set; } = "";

    /// <summary>The room's canonical address (#room:server), or null when none is set.</summary>
    [ObservableProperty]
    public partial string? CanonicalAlias { get; private set; }

    /// <summary>Alternative addresses from <c>m.room.canonical_alias</c>.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> AltAliases { get; private set; } = [];

    /// <summary>The room's explicit name from <c>m.room.name</c>, or empty when unnamed.</summary>
    [ObservableProperty]
    public partial string ExplicitName { get; private set; } = "";

    /// <summary>The room's own picture from <c>m.room.avatar</c>, distinct from a DM peer's avatar.</summary>
    [ObservableProperty]
    public partial string? RoomAvatarUrl { get; private set; }

    [ObservableProperty]
    public partial string RoomVersion { get; private set; } = "1";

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
    [NotifyPropertyChangedFor(nameof(DirectChatNote), nameof(DirectPartnerUserId), nameof(TitleColorUserId), nameof(ComposerPlaceholder),
        nameof(CanSetDirectPartnerColor), nameof(HasCustomDirectPartnerColor), nameof(CanVerifyDirectPartner))]
    public partial bool IsDirect { get; private set; }

    [ObservableProperty]
    public partial bool IsFavourite { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinnedCount), nameof(HasPinnedMessages), nameof(PinnedCountToolTip))]
    public partial bool IsServerNoticeRoom { get; private set; }

    /// <summary>Event IDs pinned in the room, oldest pinned first (newest last).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinnedCount), nameof(HasPinnedMessages), nameof(PinnedCountToolTip))]
    public partial IReadOnlyList<string> PinnedMessageIds { get; private set; } = [];

    private HashSet<string> _serverNoticeIds = new(StringComparer.Ordinal);

    /// <summary>Number of normal pinned messages in this room (active server notices are shown in a banner instead).</summary>
    public int PinnedCount => IsServerNoticeRoom
        ? PinnedMessageIds.Count(id => !_serverNoticeIds.Contains(id))
        : PinnedMessageIds.Count;

    public bool HasPinnedMessages => PinnedCount > 0;

    public string PinnedCountToolTip => PinnedCount switch
    {
        0 => "Pinned messages",
        1 => "1 pinned message",
        var count => $"{count} pinned messages",
    };

    public bool IsPinned(string eventId) => PinnedMessageIds.Contains(eventId, StringComparer.Ordinal);

    internal void SetServerNoticeIds(IEnumerable<string> eventIds)
    {
        var updated = new HashSet<string>(eventIds, StringComparer.Ordinal);
        if (_serverNoticeIds.SetEquals(updated))
            return;
        _serverNoticeIds = updated;
        OnPropertyChanged(nameof(PinnedCount));
        OnPropertyChanged(nameof(HasPinnedMessages));
        OnPropertyChanged(nameof(PinnedCountToolTip));
    }

    internal async Task PinMessageAsync(string eventId)
    {
        try
        {
            await Model.PinMessageAsync(eventId, Chat.Lifetime);
        }
        catch (OperationCanceledException) when (Chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Chat.ReportIssue($"Couldn't pin the message: {ex.Message}", this);
        }
    }

    internal async Task UnpinMessageAsync(string eventId)
    {
        try
        {
            await Model.UnpinMessageAsync(eventId, Chat.Lifetime);
        }
        catch (OperationCanceledException) when (Chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Chat.ReportIssue($"Couldn't unpin the message: {ex.Message}", this);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDefaultNotificationMode), nameof(IsAllMessagesMode), nameof(IsMentionsOnlyMode), nameof(IsMuted))]
    public partial RoomNotificationMode NotificationMode { get; private set; }

    /// <summary>What <see cref="RoomNotificationMode.Default"/> means here: all messages or mentions only.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultNotificationModeText))]
    public partial RoomNotificationMode DefaultNotificationMode { get; private set; } = RoomNotificationMode.AllMessages;

    public bool IsDefaultNotificationMode => NotificationMode == RoomNotificationMode.Default;
    public bool IsAllMessagesMode => NotificationMode == RoomNotificationMode.AllMessages;
    public bool IsMentionsOnlyMode => NotificationMode == RoomNotificationMode.MentionsOnly;
    public bool IsMuted => NotificationMode == RoomNotificationMode.Mute;

    public string DefaultNotificationModeText
        => DefaultNotificationMode == RoomNotificationMode.MentionsOnly ? "Mentions only" : "All messages";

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
    [NotifyPropertyChangedFor(nameof(CanSendMessages), nameof(IsReadOnly), nameof(CanEnableEncryption), nameof(ShowJoinRequestBanner))]
    public partial RoomPermissions Permissions { get; private set; } = null!;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowJoinRequestBanner), nameof(JoinRequestBannerText))]
    public partial int PendingJoinRequestCount { get; private set; }

    private string? _singleJoinRequesterName;

    public bool ShowJoinRequestBanner => Permissions.Invite && PendingJoinRequestCount > 0;

    public string JoinRequestBannerText => PendingJoinRequestCount switch
    {
        1 when !string.IsNullOrWhiteSpace(_singleJoinRequesterName) => $"{_singleJoinRequesterName} asked to join this room.",
        1 => "1 person asked to join this room.",
        var count => $"{count} people asked to join this room.",
    };

    internal void SetPendingJoinRequests(int count, string? singleRequesterName)
    {
        _singleJoinRequesterName = count == 1 ? singleRequesterName : null;
        PendingJoinRequestCount = Math.Max(0, count);
        OnPropertyChanged(nameof(JoinRequestBannerText));
    }

    /// <summary>Which messages new members can read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorldReadable))]
    public partial HistoryVisibility HistoryVisibility { get; private set; }

    /// <summary>Anyone can read the room's messages without joining. The room card says so.</summary>
    public bool IsWorldReadable => HistoryVisibility == HistoryVisibility.WorldReadable;

    /// <summary>Who can join the room.</summary>
    [ObservableProperty]
    public partial JoinRule JoinRule { get; private set; } = JoinRule.Invite;

    /// <summary>For restricted rooms, the spaces or rooms whose members may join directly.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> AllowedRoomIds { get; private set; } = [];

    /// <summary>Server-counted unread notifications per thread, keyed by thread root event ID.</summary>
    public IReadOnlyDictionary<string, UnreadCount> ThreadUnreadCounts { get; private set; } = null!;

    public int UnreadThreadCount => ThreadUnreadCounts.Count;

    public bool HasUnreadThreads => UnreadThreadCount > 0;

    public string ThreadsButtonToolTip => UnreadThreadCount switch
    {
        0 => "Threads",
        1 => "Threads (1 unread)",
        var count => $"Threads ({count} unread)",
    };

    /// <summary>The room was upgraded; the conversation continues in a new room the user can join.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendMessages), nameof(IsReadOnly), nameof(CanEnableEncryption), nameof(ShowEnableEncryption))]
    public partial bool IsUpgraded { get; private set; }

    /// <summary>Whether the composer shows. Upgraded rooms point to the new room instead.</summary>
    public bool CanSendMessages => Permissions.SendMessages && !IsUpgraded;

    public bool IsReadOnly => !Permissions.SendMessages && !IsUpgraded;

    public bool ShowEnableEncryption => !IsEncrypted && !IsUpgraded;

    public bool CanEnableEncryption => ShowEnableEncryption && Permissions.EnableEncryption;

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
    private void ReviewJoinRequests() => Chat.OpenRoomSettings(this, RoomSettingsPage.JoinRequests);

    [RelayCommand]
    private void AskToEnableEncryption() => Chat.AskToEnableEncryption(this);

    public bool CanMarkAsRead => HasUnread || _threadsByRootId.Values.Any(thread => thread.HasUnread);

    internal void RefreshCanMarkAsRead() => OnPropertyChanged(nameof(CanMarkAsRead));

    internal void ClearThreadsUnread()
    {
        foreach (var thread in _threadsByRootId.Values)
            thread.ClearUnread();
        OnPropertyChanged(nameof(CanMarkAsRead));
    }

    [RelayCommand]
    private Task MarkAsRead() => Chat.MarkRoomAsReadAsync(this);

    [RelayCommand]
    private Task ToggleFavourite() => Chat.SetFavouriteAsync(this, !IsFavourite);

    [RelayCommand]
    private Task SetNotificationMode(RoomNotificationMode mode) => Chat.SetNotificationModeAsync(this, mode);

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

    internal void Refresh(RoomChange? change = null)
    {
        if (change is null or RoomChange.Unread)
        {
            ApplyReadState();
            RefreshThreadCounts();
        }
        if (change is null or RoomChange.Name or RoomChange.CanonicalAlias or RoomChange.Members)
        {
            Name = Model.DisplayName;
            ExplicitName = Model.Name ?? "";
        }
        if (change is null or RoomChange.Topic)
            Topic = Model.Topic;
        if (change is null or RoomChange.CanonicalAlias)
        {
            CanonicalAlias = Model.CanonicalAlias?.Full;
            AltAliases = Model.AltAliases.Select(alias => alias.Full).ToList();
            Address = CanonicalAlias ?? RoomId;
        }
        if (change is null or RoomChange.Encryption)
            IsEncrypted = Model.IsEncrypted;
        if (change is null or RoomChange.Direct)
            IsDirect = Model.IsDirect;
        if (change is null or RoomChange.Members or RoomChange.Direct or RoomChange.Avatar or RoomChange.Encryption)
            RefreshMembers();
        if (change is null or RoomChange.Priority)
            IsFavourite = Model.Priority == RoomPriority.Favourite;
        if (change is null or RoomChange.ServerNotice)
            IsServerNoticeRoom = Model.IsServerNoticeRoom;
        if (change is null or RoomChange.Members or RoomChange.Encryption)
            RefreshNotificationMode();
        if (change is null or RoomChange.PowerLevels or RoomChange.Encryption)
            Permissions = Model.Permissions;
        if (change is null or RoomChange.Replaced)
        {
            RoomVersion = Model.RoomVersion;
            IsUpgraded = Model.ReplacementRoomId != null;
        }
        if (change is null or RoomChange.HistoryVisibility)
            HistoryVisibility = Model.HistoryVisibility;
        if (change is null or RoomChange.JoinRule)
        {
            JoinRule = Model.JoinRule;
            AllowedRoomIds = Model.AllowedRoomIds.Select(id => id.Full).ToList();
        }
        if (change is null or RoomChange.PinnedMessages)
            PinnedMessageIds = Model.PinnedMessageIds;
    }

    internal void RefreshNotificationMode()
    {
        NotificationMode = Model.NotificationMode;
        DefaultNotificationMode = Model.DefaultNotificationMode;
    }

    internal void RefreshMembers()
    {
        JoinedMemberCount = Model.JoinedMemberCount;
        InvitedMemberCount = Model.InvitedMemberCount;
        RoomAvatarUrl = Model.AvatarUrl;
        var avatar = RoomAvatarUrl;
        var pendingRequests = 0;
        List<ChatUser> flagged = [];
        var severe = false;
        RoomUser? partner = null;
        var others = 0;
        var ownId = Chat.CurrentUser.UserId;
        foreach (var member in Model.Users.Values)
        {
            var membership = member.Membership;
            if (membership == Membership.Knock)
                pendingRequests++;
            if (membership is not (Membership.Join or Membership.Invite))
                continue;
            if (IsEncrypted && member.User.EncryptionNotice is { } notice)
            {
                flagged.Add(ChatUser.From(member));
                severe |= notice.Kind == UserEncryptionNoticeKind.VerifiedIdentityChanged;
            }
            if (IsDirect && member.User.UserId.Full != ownId)
            {
                others++;
                partner = member;
                if (membership == Membership.Join)
                    avatar ??= member.AvatarUrl;
            }
        }
        AvatarUrl = avatar;
        DirectPartner = others == 1 && partner != null ? ChatUser.From(partner) : null;
        PendingJoinRequestCount = pendingRequests;
        FlaggedMembers = flagged;
        HasSevereEncryptionNotice = severe;
    }

    private void RefreshThreadCounts()
    {
        var counts = Model.ThreadUnreadCounts;
        if (ReferenceEquals(ThreadUnreadCounts, counts))
            return;
        ThreadUnreadCounts = counts;
        foreach (var (rootId, thread) in _threadsByRootId)
        {
            if (Chat.SelectedConversation == thread && Chat.CanSeeChat)
                continue;
            thread.ApplyServerUnread(counts.GetValueOrDefault(rootId));
        }
        OnPropertyChanged(nameof(ThreadUnreadCounts));
        OnPropertyChanged(nameof(UnreadThreadCount));
        OnPropertyChanged(nameof(HasUnreadThreads));
        OnPropertyChanged(nameof(ThreadsButtonToolTip));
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
    /// The user opens the room or returns to it: shows the "New" line and, with <paramref name="atFirstUnread"/>, loads
    /// history up to it and opens there. Holds marking the room as read until the unread lookup finishes.
    /// </summary>
    internal async Task OpenAsync(bool atFirstUnread, bool keepLine = false)
    {
        var request = ++_openRequest;
        IsOpening = true;
        try
        {
            await ShowUnreadLineAsync(keepLine);
            // After jumping to a message far back, the room opens where the reader left it.
            if (!atFirstUnread || HasNewerMessages || Timeline.FirstUnreadEventId is not { } eventId)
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
        UnreadCount = _isSeen ? 0 : Model.NotificationCount;
        HasUnread = !_isSeen && Model.HasUnread;
        HasMention = !_isSeen && Model.MentionCount > 0;
        OnPropertyChanged(nameof(CanMarkAsRead));
    }

    public ThreadViewModel GetOrCreateThread(string rootEventId)
    {
        if (_threadsByRootId.TryGetValue(rootEventId, out var thread))
            return thread;
        thread = new ThreadViewModel(this, rootEventId, Chat);
        _threadsByRootId.Add(rootEventId, thread);
        if (ThreadUnreadCounts.TryGetValue(rootEventId, out var unread))
            thread.ApplyServerUnread(unread);
        if (Timeline.Messages.Find(rootEventId) is { } root)
            LinkThread(root, thread);
        else
            _ = LoadThreadRootAsync(thread);
        return thread;
    }

    /// <summary>Opens a thread from the threads popup, reusing the loaded root message right away.</summary>
    internal ThreadViewModel OpenThreadFromSummary(ChatMessage rootMessage)
    {
        var thread = GetOrCreateThread(rootMessage.EventId);
        if (thread.Root == null)
            thread.Root = CreateMessageViewModel(rootMessage);
        return thread;
    }

    /// <summary>Shows an edit or deletion wherever the message appears.</summary>
    internal void ApplyMessageUpdate(ChatMessage message)
    {
        var timeline = message.ThreadRootId is { } rootId && _threadsByRootId.TryGetValue(rootId, out var threadForReply)
            ? threadForReply.Timeline : Timeline;
        timeline.ApplyUpdate(message, Chat.MessageFilters);
        if (_threadsByRootId.TryGetValue(message.EventId, out var thread) && thread.Root is { } root)
        {
            // A thread root loaded on its own isn't in the room's messages.
            if (root != Timeline.Messages.Find(message.EventId))
            {
                root.ApplyContent(message);
                root.ApplyFilter(Chat.MessageFilters);
            }
            thread.RefreshTitle();
        }
        if (message.EventId == _previewEventId)
            SetPreview(message);
    }

    /// <summary>Re-evaluates loaded messages, threads and the room preview against updated message filters.</summary>
    internal void ReapplyFilters(MessageFilterSettings filters)
    {
        Timeline.ReapplyFilters(filters);
        Timeline.Messages.ReapplyFiltersToLoadedTargets(filters);
        foreach (var thread in _threadsByRootId.Values)
        {
            thread.Timeline.ReapplyFilters(filters);
            if (thread.Root is { } root && root != Timeline.Messages.Find(root.EventId))
                root.ApplyFilter(filters);
            thread.RefreshTitle();
        }
        if (_previewMessage != null)
            SetPreview(_previewMessage);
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
            var currentUserId = Chat.CurrentUser.UserId;
            return await LoadMessageCoreAsync(eventId, currentUserId, Chat.Lifetime);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<ChatMessage?> LoadMessageCoreAsync(string eventId, string currentUserId, CancellationToken cancellationToken)
        => await Model.GetMessageAsync(eventId, cancellationToken).ConfigureAwait(false) is { } message
            ? ChatMessage.From(message, currentUserId)
            : null;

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
    /// Shows a message of the main timeline, like a search result: scrolls to it when it's loaded, otherwise replaces
    /// the loaded messages with the ones around it. Newer messages then load as the reader scrolls down.
    /// </summary>
    internal override async Task JumpToMessageAsync(string eventId)
    {
        var request = ++_jumpRequest;
        if (Timeline.Messages.Find(eventId) is { } loaded && Timeline.Items.Contains(loaded))
        {
            ScrollTo(loaded);
            return;
        }
        var currentUserId = Chat.CurrentUser.UserId;
        IReadOnlyList<Message> raw;
        List<ChatMessage> messages;
        try
        {
            (raw, messages) = await LoadMessagesAroundAsync(eventId, currentUserId, Chat.Lifetime);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Chat.ReportIssue($"Couldn't load the message: {ex.Message}", this);
            return;
        }
        if (request != _jumpRequest)
            return;

        _reloadCount++;
        _openRequest++;
        _unsentWhileAway.AddRange(Timeline.RemoveAll());
        _threadRepliesWhileAway.Clear();
        _newestSeenWhileScrolledUp = null;
        HistoryError = null;
        HasMoreHistory = true;
        HasNewerMessages = true;
        _oldestLoadedMessage = raw.FirstOrDefault();
        _newestLoadedMessage = raw.LastOrDefault();
        var mainViewModels = messages.Where(m => m.ThreadRootId == null).Select(CreateMessageViewModel).ToList();
        Timeline.Prepend(mainViewModels);
        foreach (var message in mainViewModels)
            OnMessageShown(message);
        _threadRepliesWhileAway.AddRange(messages.Where(m => m.ThreadRootId != null));
        if (Timeline.Messages.Find(eventId) is { } target)
            ScrollTo(target);
    }

    internal override void ShowNewest()
    {
        if (HasNewerMessages)
            ReloadMessages();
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
        _oldestLoadedMessage = null;
        _newestLoadedMessage = null;
        _newestSeenWhileScrolledUp = null;
        _threadRepliesWhileAway.Clear();
        AppendUnsentWhileAway();
        HasNewerMessages = false;
        HasMoreHistory = true;
        HistoryError = null;
        if (Chat.SelectedConversation?.Room == this && LoadOlderMessagesCommand.CanExecute(null))
            LoadOlderMessagesCommand.Execute(null);
    }

    protected override async Task LoadOlderAsync(CancellationToken cancellationToken)
    {
        // Pages can come back without text messages for the main timeline, so keep going until something new shows up.
        var currentUserId = Chat.CurrentUser.UserId;
        var added = 0;
        while (added == 0 && HasMoreHistory)
        {
            var reloadCount = _reloadCount;
            var (raw, messages) = await LoadOlderPageAsync(_oldestLoadedMessage, currentUserId, cancellationToken);
            // The messages were reloaded meanwhile, so the page may not fit to them. Load the newest page instead.
            if (reloadCount != _reloadCount)
                continue;
            if (raw.Count > 0)
                _oldestLoadedMessage = raw[0];
            HasMoreHistory = raw.Count == HistoryPageSize;

            var mainMessages = messages.Where(m => m.ThreadRootId == null).ToList();
            var mainViewModels = mainMessages.Select(CreateMessageViewModel).ToList();
            added = Timeline.Prepend(mainViewModels);
            foreach (var message in mainViewModels)
                OnMessageShown(message);
            if (mainMessages.Count > 0)
                OnMessageAdded(mainMessages[^1]);

            var threadReplies = messages.Where(m => m.ThreadRootId != null).ToList();
            if (HasNewerMessages)
                _threadRepliesWhileAway.InsertRange(0, threadReplies);
            else
                AddOlderThreadReplies(threadReplies);
        }
        Chat.RefreshSidebar();
    }

    // How often loading newer messages tries again to catch messages that arrived while it reached the newest one.
    private const int MaxNewestChecks = 3;

    protected override async Task LoadNewerAsync(CancellationToken cancellationToken)
    {
        var currentUserId = Chat.CurrentUser.UserId;
        var newestChecks = 0;
        while (HasNewerMessages && _newestLoadedMessage is { } after)
        {
            var reloadCount = _reloadCount;
            var (raw, messages) = await LoadNewerPageAsync(after, currentUserId, cancellationToken);
            if (reloadCount != _reloadCount)
                return;
            if (raw.Count > 0)
                _newestLoadedMessage = raw[^1];
            var hasMore = raw.Count == HistoryPageSize;

            var added = 0;
            var mainMessages = messages.Where(m => m.ThreadRootId == null).ToList();
            foreach (var message in mainMessages)
            {
                var viewModel = CreateMessageViewModel(message);
                if (!Timeline.Append(viewModel))
                    continue;
                added++;
                OnMessageShown(viewModel);
            }
            if (mainMessages.Count > 0)
                OnMessageAdded(mainMessages[^1]);
            _threadRepliesWhileAway.AddRange(messages.Where(m => m.ThreadRootId != null));

            // Live messages that came while the page loaded weren't added, so make sure the newest one is here.
            if (!hasMore && (IsNewestLoaded() || ++newestChecks >= MaxNewestChecks))
            {
                ReachNewest();
                break;
            }
            if (added > 0 && hasMore)
                break;
        }
        Chat.RefreshSidebar();
    }

    private async Task<(IReadOnlyList<Message> Raw, List<ChatMessage> Converted)> LoadMessagesAroundAsync(
        string eventId, string currentUserId, CancellationToken cancellationToken)
    {
        var messages = await Model.GetMessagesAroundAsync(eventId, HistoryPageSize, cancellationToken).ConfigureAwait(false);
        return (messages, messages.Select(m => ChatMessage.From(m, currentUserId)).ToList());
    }

    private async Task<(IReadOnlyList<Message> Raw, List<ChatMessage> Converted)> LoadOlderPageAsync(
        Message? before, string currentUserId, CancellationToken cancellationToken)
    {
        var messages = await Model.GetMessagesAsync(HistoryPageSize, before, cancellationToken).ConfigureAwait(false);
        return (messages, messages.Select(m => ChatMessage.From(m, currentUserId)).ToList());
    }

    private async Task<(IReadOnlyList<Message> Raw, List<ChatMessage> Converted)> LoadNewerPageAsync(
        Message after, string currentUserId, CancellationToken cancellationToken)
    {
        var messages = await Model.GetNewerMessagesAsync(HistoryPageSize, after, cancellationToken).ConfigureAwait(false);
        return (messages, messages.Select(m => ChatMessage.From(m, currentUserId)).ToList());
    }

    private bool IsNewestLoaded()
        => Model.LatestMessage is not { IsDeleted: false } latest || Timeline.Messages.Contains(latest.Id)
            || _threadRepliesWhileAway.Any(m => m.EventId == latest.Id);

    /// <summary>The loaded messages reach the newest one again; live messages show from now on.</summary>
    private void ReachNewest()
    {
        HasNewerMessages = false;
        AddOlderThreadReplies(_threadRepliesWhileAway);
        _threadRepliesWhileAway.Clear();
        AppendUnsentWhileAway();
    }

    private void AddOlderThreadReplies(IEnumerable<ChatMessage> replies)
    {
        foreach (var threadMessages in replies.GroupBy(m => m.ThreadRootId!))
            GetOrCreateThread(threadMessages.Key).AddOlderMessages(threadMessages.ToList());
    }

    /// <summary>Messages that were sent meanwhile come with the loaded ones; the others go below them again.</summary>
    private void AppendUnsentWhileAway()
    {
        foreach (var message in _unsentWhileAway.Where(m => !m.IsSent))
            Timeline.Append(message);
        _unsentWhileAway.Clear();
    }

    internal override void RemovePending(MessageViewModel pending)
    {
        base.RemovePending(pending);
        _unsentWhileAway.Remove(pending);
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
        if (Model.LatestMessage is { IsDeleted: false } latest && latest.Id != _previewEventId)
            SetPreview(ChatMessage.From(latest, Chat.CurrentUser.UserId));
    }

    private void SetPreview(ChatMessage message)
    {
        _previewEventId = message.EventId;
        _previewMessage = message;
        var isMine = message.Sender.UserId == Chat.CurrentUser.UserId;
        if (!isMine && !message.IsDeleted && Chat.MessageFilters.Matches(message.Body, message.Sender.UserId))
        {
            if (Chat.MessageFilters.Mode == MessageFilterMode.Hide)
            {
                LastMessagePreview = "";
                return;
            }
            LastMessagePreview = IsDirect
                ? MessageViewModel.FilteredPreviewText
                : $"{message.Sender.DisplayName}: {MessageViewModel.FilteredPreviewText}";
            return;
        }
        var preview = message.IsDeleted ? "Message deleted"
            : message.Kind == ChatMessageKind.Image ? "Image"
            : message.Kind == ChatMessageKind.Video ? "Video"
            : message.Kind == ChatMessageKind.Sticker ? (string.IsNullOrWhiteSpace(message.Body) ? "Sticker" : message.Body)
            : PlainTextParser.ToPreview(message.Body);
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
