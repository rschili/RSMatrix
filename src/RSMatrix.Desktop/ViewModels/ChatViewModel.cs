using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ChatViewModel : ObservableObject, IAsyncDisposable
{
    private const int ThreadsShownPerRoom = 3;
    private readonly IChatSession _session;
    private readonly Action<string?> _onSessionEnded;
    private readonly Action? _onSettingsRequested;
    private readonly Action? _onAboutRequested;
    private readonly Func<DateTimeOffset> _getNow;
    private readonly Action _playNotificationSound;
    private readonly Action<Uri>? _openBrowser;
    private DateTimeOffset _lastNotificationSound;
    private readonly Dictionary<string, RoomViewModel> _roomsById = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private bool _disposed;
    private bool _isInitialSyncDone;
    private RoomViewModel? _membersRoom;
    private int _membersLoadGeneration;
    // A room selected while the window wasn't active or was behind the security screen, opened once visible.
    private RoomViewModel? _roomToOpen;
    private readonly RoomGroupViewModel _directMessages = new(RoomGroupKind.DirectMessages, "direct-messages", "Direct messages");
    private readonly RoomGroupViewModel _roomsWithoutSpace = new(RoomGroupKind.RoomsWithoutSpace, "rooms-without-space", "Rooms");
    private List<RoomGroupViewModel> _spaces = [];
    private List<ChatSpaceInfo> _allSpaces = [];
    private Dictionary<string, ChatSpaceInfo> _spacesById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedSubspaces = new(StringComparer.Ordinal);
    private readonly Dictionary<(string ParentId, string SpaceId, int Depth), SubspaceHeaderViewModel> _subspaceHeaders = new();
    private HashSet<string> _roomIdsInSpaces = new(StringComparer.Ordinal);
    private string? _spaceToBrowseOnJoin;

    /// <param name="onSessionEnded">Called with an error message, or null when the user signed out.</param>
    public ChatViewModel(IChatSession session, Action<string?> onSessionEnded, Action? onSettingsRequested = null,
        Action? onAboutRequested = null, Func<DateTimeOffset>? getNow = null, AvatarCache? avatarCache = null,
        Action? playNotificationSound = null, Action<Uri>? openBrowser = null)
    {
        _playNotificationSound = playNotificationSound ?? (() => { });
        _openBrowser = openBrowser;
        _session = session;
        _onSessionEnded = onSessionEnded;
        _onSettingsRequested = onSettingsRequested;
        _onAboutRequested = onAboutRequested;
        _getNow = getNow ?? (() => DateTimeOffset.Now);
        _lifetimeToken = _lifetime.Token;
        Media = new MediaLoader(session, avatarCache);
        Presence = new OwnPresenceViewModel(session, _getNow, message => ReportIssue(message), _lifetimeToken);
        Search = new SearchViewModel(this);
        PinnedMessages = new PinnedMessagesViewModel(this);
        Threads = new ThreadsPopupViewModel(this);
        _knockedRooms = session.KnockedRooms.ToList();
        _security = session.Security;
        KeyBackupState = session.KeyBackupState;
        ShowSecurityScreen(null);
    }

    private DeviceSecurity _security;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeyBackupWarning))]
    public partial ChatKeyBackupState KeyBackupState { get; private set; }

    public bool HasKeyBackupWarning => KeyBackupState == ChatKeyBackupState.Mismatched;

    internal void RefreshKeyBackupState()
    {
        KeyBackupState = _session.KeyBackupState;
        AccountSettings?.Devices.RefreshKeyBackupState();
    }

    /// <summary>Covers the chats until this device can take part in them. Null when it can.</summary>
    [ObservableProperty]
    public partial DeviceSecurityViewModel? SecurityScreen { get; private set; }

    partial void OnSecurityScreenChanged(DeviceSecurityViewModel? value) => OnChatVisibilityChanged();

    internal bool CanOpenBrowser => _openBrowser != null;

    internal void OpenBrowser(Uri url) => _openBrowser?.Invoke(url);

    private void ShowSecurityScreen(string? notice)
    {
        if (_security == DeviceSecurity.Verified)
        {
            if (SecurityScreen?.Page != DeviceSecurityPage.RecoveryKey)
                CloseSecurityScreen();
            return;
        }
        CloseSecurityScreen();
        DeviceSecurityViewModel? screen = null;
        screen = new DeviceSecurityViewModel(_session, _security, notice, () =>
        {
            if (SecurityScreen != screen)
                return;
            _security = DeviceSecurity.Verified;
            RefreshKeyBackupState();
            SecurityScreen = null;
        }, SignOutAsync, _openBrowser);
        SecurityScreen = screen;
        if (_security == DeviceSecurity.EncryptionNotSetUp)
            screen.SetUpCommand.Execute(null);
    }

    private void CloseSecurityScreen()
    {
        SecurityScreen?.CancelReset();
        _ = SecurityScreen?.StopEmojiVerificationAsync();
        SecurityScreen = null;
    }

    private async Task SignOutAsync()
    {
        await _session.SignOutAsync(_lifetimeToken);
        await DisposeAsync();
        _onSessionEnded(null);
    }

    public ChatUser CurrentUser => _session.CurrentUser;

    /// <summary>The current user's presence and status text.</summary>
    public OwnPresenceViewModel Presence { get; }

    internal IChatSession Session => _session;

    /// <summary>Canceled when the chat closes.</summary>
    internal CancellationToken Lifetime => _lifetimeToken;

    internal DateOnly GetToday() => DateOnly.FromDateTime(_getNow().LocalDateTime);

    public RecentReactions RecentReactions { get; } = new();

    /// <summary>The search box above the selected room and its results.</summary>
    public SearchViewModel Search { get; }

    /// <summary>The pinned messages popup for the selected room.</summary>
    public PinnedMessagesViewModel PinnedMessages { get; }

    /// <summary>The threads popup for the selected room.</summary>
    public ThreadsPopupViewModel Threads { get; }

    /// <summary>Asks the view to put the keyboard focus into the composer.</summary>
    public event Action? ComposerFocusRequested;

    internal void RequestComposerFocus() => ComposerFocusRequested?.Invoke();

    /// <summary>Shows a problem. One that concerns a room shows only while that room is open.</summary>
    internal void ReportIssue(string message, RoomViewModel? room = null)
    {
        if (room != null)
            room.Issue = message;
        else
            _generalIssue = message;
        OnPropertyChanged(nameof(Issue));
    }

    public string ServerName => _session.ServerName;

    public MediaLoader Media { get; }

    /// <summary>Most recent activity first.</summary>
    public ObservableCollection<RoomViewModel> Rooms { get; } = [];

    /// <summary>The space bar: direct messages, the spaces, and rooms in no space when there are any.</summary>
    public ObservableCollection<RoomGroupViewModel> RoomGroups { get; } = [];

    /// <summary>The group whose rooms the room list shows. Follows the selected conversation.</summary>
    [ObservableProperty]
    public partial RoomGroupViewModel? SelectedRoomGroup { get; set; }

    /// <summary>
    /// The rooms of the selected group, each followed by its most recently active threads and, when there are more,
    /// a <see cref="MoreThreadsViewModel"/>. The selected thread is always listed.
    /// </summary>
    public ObservableCollection<object> SidebarEntries { get; } = [];

    /// <summary>Opened once the first sync is done, if the user is still in it. Otherwise the room with the newest message is.</summary>
    public string? RoomIdToOpenAtStart { get; init; }

    /// <summary>The room or thread shown on the right.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle), nameof(SelectedSidebarEntry), nameof(Issue), nameof(ServerNotices))]
    public partial ConversationViewModel? SelectedConversation { get; set; }

    /// <summary>
    /// The room list's selection. Ignores the null the list sets when the selected entry leaves it, which happens while
    /// the list switches to another group.
    /// </summary>
    public object? SelectedSidebarEntry
    {
        get => SelectedConversation;
        set
        {
            if (value is ConversationViewModel conversation)
                SelectedConversation = conversation;
            else if (value is SubspaceHeaderViewModel header)
            {
                ToggleSubspaceCollapsed(header.SpaceId);
                OnPropertyChanged(nameof(SelectedSidebarEntry));
            }
        }
    }

    /// <summary>
    /// The selected room's name, or the server name when no room is selected. Starts with "* " while there are
    /// <see cref="HasMessagesWhileAway">messages from while the window was in the background</see>.
    /// </summary>
    public string WindowTitle
    {
        get
        {
            var title = SelectedConversation?.Room.Name is { Length: > 0 } roomName ? roomName
                : string.IsNullOrEmpty(ServerName) ? MainWindowViewModel.DefaultWindowTitle : ServerName;
            return HasMessagesWhileAway ? $"* {title}" : title;
        }
    }

    /// <summary>Someone else sent a message while the window was in the background. Cleared when it comes to the front.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial bool HasMessagesWhileAway { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionText), nameof(IsOnline), nameof(IsStopped))]
    public partial ConnectionState ConnectionState { get; private set; } = ConnectionState.Connecting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionText))]
    public partial string? ConnectionDetail { get; private set; }

    public bool IsOnline => ConnectionState == ConnectionState.Online;

    public bool IsStopped => ConnectionState == ConnectionState.Stopped;

    public string ConnectionText => ConnectionState switch
    {
        ConnectionState.Connecting => "Connecting…",
        ConnectionState.Online => "Online",
        ConnectionState.Reconnecting => "Reconnecting…",
        _ => ConnectionDetail == null ? "Disconnected" : $"Disconnected: {ConnectionDetail}",
    };

    /// <summary>Plays a sound for messages that notify, from the app settings.</summary>
    public bool PlaySound { get; set; } = true;

    /// <summary>Opens rooms at the "New" line instead of the newest message, from the app settings.</summary>
    public bool OpenRoomsAtFirstUnread { get; set; }

    /// <summary>Client-side message filters from the app settings.</summary>
    public MessageFilterSettings MessageFilters { get; private set; } = new();

    /// <summary>Applies updated message filters to every loaded room, thread and preview.</summary>
    public void ApplyMessageFilters(MessageFilterSettings filters)
    {
        MessageFilters = filters.Normalized();
        foreach (var room in Rooms)
            room.ReapplyFilters(MessageFilters);
    }

    /// <summary>
    /// Whether a new message from someone else alerts the user (sound and the "*" in the window title). Follows the
    /// account's and room's notification settings, leaving out muted users and filtered messages.
    /// </summary>
    internal bool ShouldAlert(RoomViewModel room, ChatMessage message)
    {
        var settings = _session.NotificationSettings;
        if (!settings.Enabled)
            return false;
        if (IsUserMuted(message.Sender.UserId))
            return false;
        if (message.Kind == ChatMessageKind.Notice && !settings.BotMessagesNotify)
            return false;
        if (!message.IsDeleted && MessageFilters.Matches(message.Body, message.Sender.UserId))
            return false;
        return room.NotificationMode switch
        {
            ChatNotificationMode.Mute => false,
            ChatNotificationMode.AllMessages => true,
            ChatNotificationMode.MentionsOnly => message.MentionsCurrentUser,
            // The server's defaults ask for a sound in direct chats and for mentions, not for other messages.
            _ => message.MentionsCurrentUser || (room.IsDirect && room.DefaultNotificationMode == ChatNotificationMode.AllMessages),
        };
    }

    /// <summary>
    /// Whether a new message from someone else gets a sound. Like Element: the user's notification settings decide, the
    /// same ones their other apps use, and nothing sounds for the room or thread the user is looking at.
    /// </summary>
    internal bool ShouldPlaySound(RoomViewModel room, ChatMessage message)
        => PlaySound && !(IsWindowActive && IsShowing(room, message.ThreadRootId)) && ShouldAlert(room, message);

    private bool IsUserMuted(string userId)
        => _session.MutedUsers.Any(u => u.UserId == userId);

    private bool IsShowing(RoomViewModel room, string? threadRootId) => threadRootId == null
        ? SelectedConversation == room
        : SelectedConversation is ThreadViewModel thread && thread.Room == room && thread.ThreadRootId == threadRootId;

    /// <summary>At most one sound a second, so a pile of messages after a sleep or a reconnect sounds once.</summary>
    private void PlayNotificationSound()
    {
        var now = _getNow();
        if (now - _lastNotificationSound < TimeSpan.FromSeconds(1))
            return;
        _lastNotificationSound = now;
        _playNotificationSound();
    }

    internal async Task SetNotificationModeAsync(RoomViewModel room, ChatNotificationMode mode)
    {
        try
        {
            await _session.SetNotificationModeAsync(room.RoomId, mode, _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Changing the notifications of {room.Name} failed: {ex.Message}", room);
        }
    }

    internal bool CanSeeChat => IsWindowActive && SecurityScreen == null;

    /// <summary>The window has the keyboard focus. Set by the view.</summary>
    [ObservableProperty]
    public partial bool IsWindowActive { get; set; } = true;

    partial void OnIsWindowActiveChanged(bool value)
    {
        if (value)
            HasMessagesWhileAway = false;
        if (!value)
            (SelectedConversation as RoomViewModel)?.MarkSeenAsRead();
        OnChatVisibilityChanged();
    }

    private void OnChatVisibilityChanged()
    {
        UpdateSeenRoom();
        if (!CanSeeChat || SelectedConversation is not RoomViewModel room)
            return;
        if (_roomToOpen == room)
        {
            _roomToOpen = null;
            _ = room.OpenAsync(atFirstUnread: OpenRoomsAtFirstUnread);
        }
        else
        {
            _ = room.OpenAsync(atFirstUnread: false, keepLine: true);
        }
    }

    /// <summary>
    /// Marks the selected room as read while the user can see its newest message: the room's main timeline is open,
    /// scrolled to the bottom, and the window has focus.
    /// </summary>
    internal void MarkSelectedRoomAsReadIfSeen()
    {
        if (!CanSeeChat)
            return;
        if (SelectedConversation is RoomViewModel { IsAtNewest: true, IsOpening: false } room)
            _ = MarkAsReadAsync(room);
        else if (SelectedConversation is ThreadViewModel { IsAtNewest: true } thread)
            _ = MarkThreadAsReadAsync(thread.Room, thread.RootEventId);
    }

    private async Task MarkAsReadAsync(RoomViewModel room)
    {
        try
        {
            await _session.MarkAsReadAsync(room.RoomId, _lifetimeToken);
        }
        catch (Exception)
        {
            // The next message or the next time the user looks at the room tries again; a banner each time would be noise.
        }
    }

    private async Task MarkThreadAsReadAsync(RoomViewModel room, string threadRootId)
    {
        try
        {
            await _session.MarkThreadAsReadAsync(room.RoomId, threadRootId, _lifetimeToken);
        }
        catch (Exception)
        {
        }
    }

    internal async Task MarkRoomAsReadAsync(RoomViewModel room)
    {
        var unreadThreads = room.ThreadUnreadCounts.Keys.ToList();
        room.ClearThreadsUnread();
        await MarkAsReadAsync(room);
        foreach (var threadRootId in unreadThreads)
            await MarkThreadAsReadAsync(room, threadRootId);
        RefreshSidebar();
    }

    [RelayCommand]
    private async Task MarkGroupAsReadAsync(RoomGroupViewModel? group)
    {
        if (group == null)
            return;
        var unreadRooms = RoomsOf(group).Where(room => room.CanMarkAsRead).ToList();
        foreach (var room in unreadRooms)
            room.ClearThreadsUnread();
        RefreshSidebar();
        foreach (var room in unreadRooms)
            await MarkAsReadAsync(room);
        RefreshSidebar();
    }

    internal async Task MarkAsReadUpToAsync(RoomViewModel room, string eventId)
    {
        try
        {
            await _session.MarkAsReadUpToAsync(room.RoomId, eventId, _lifetimeToken);
        }
        catch (Exception)
        {
            // Like above: the room stays unread until the user reads it again.
        }
    }

    internal async Task SetTypingAsync(RoomViewModel room, bool isTyping)
    {
        try
        {
            await _session.SetTypingAsync(room.RoomId, isTyping, _lifetimeToken);
        }
        catch (Exception)
        {
            // Others miss a typing line at worst; the next keystroke tries again.
        }
    }

    internal static string? FormatTyping(IReadOnlyList<ChatUser> users) => users.Count switch
    {
        0 => null,
        1 => $"{users[0].DisplayName} is typing…",
        2 => $"{users[0].DisplayName} and {users[1].DisplayName} are typing…",
        3 => $"{users[0].DisplayName}, {users[1].DisplayName} and {users[2].DisplayName} are typing…",
        _ => "Several people are typing…",
    };

    private void UpdateSeenRoom()
    {
        foreach (var room in Rooms)
            room.IsSeen = CanSeeChat && room == SelectedConversation;
        RefreshSidebar();
    }

    /// <summary>Shows the members of the selected room on the right.</summary>
    [ObservableProperty]
    public partial bool IsMemberListOpen { get; set; }

    /// <summary>The room list's width after the user dragged its edge. Null uses the default of the appearance settings.</summary>
    [ObservableProperty]
    public partial double? RoomListWidth { get; set; }

    /// <summary>Members of the selected room while the member list is open: joined by name, then invited.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MemberViewModel> Members { get; private set; } = [];

    /// <summary>The open upload dialog, if any.</summary>
    [ObservableProperty]
    public partial UploadViewModel? Upload { get; private set; }

    /// <summary>
    /// Opens the upload dialog for files to send to the selected room or thread, one file after another. Cancelling
    /// skips that file.
    /// </summary>
    public void OpenUploads(IReadOnlyList<UploadSource> sources)
    {
        if (SelectedConversation is not { } conversation || !conversation.Room.CanSendMessages || sources.Count == 0)
            return;
        OpenUpload(conversation, sources, 0);
    }

    private void OpenUpload(ConversationViewModel conversation, IReadOnlyList<UploadSource> sources, int index)
    {
        UploadViewModel? upload = null;
        upload = new UploadViewModel(sources[index], _session.MaxUploadSize, conversation.SendFileAsync, () =>
        {
            if (Upload != upload)
                return;
            Upload = null;
            if (index + 1 < sources.Count)
                OpenUpload(conversation, sources, index + 1);
        });
        Upload = upload;
        _ = upload.LoadAsync();
    }

    /// <summary>The open Account settings dialog, if any.</summary>
    [ObservableProperty]
    public partial AccountSettingsViewModel? AccountSettings { get; private set; }

    /// <summary>Opens Account settings on the Profile page.</summary>
    [RelayCommand]
    private void OpenAccountSettings() => OpenAccountSettings(initialPageIndex: 0);

    /// <summary>Opens Account settings directly on the Devices page.</summary>
    [RelayCommand]
    private void OpenDevicesSettings() => OpenAccountSettings(initialPageIndex: 3);

    private void OpenAccountSettings(int initialPageIndex)
    {
        AccountSettingsViewModel? settings = null;
        settings = new AccountSettingsViewModel(this, () =>
        {
            if (AccountSettings == settings)
                AccountSettings = null;
            RequestComposerFocus();
        }, initialPageIndex);
        AccountSettings = settings;
        _ = settings.Devices.LoadAsync();
    }

    /// <summary>The open Server info dialog, if any.</summary>
    [ObservableProperty]
    public partial ServerInfoViewModel? ServerInfo { get; private set; }

    [RelayCommand]
    private void OpenServerInfo()
    {
        ServerInfoViewModel? info = null;
        info = new ServerInfoViewModel(this, () =>
        {
            if (ServerInfo == info)
                ServerInfo = null;
            RequestComposerFocus();
        });
        ServerInfo = info;
    }

    /// <summary>The open message source dialog, if any.</summary>
    [ObservableProperty]
    public partial MessageSourceViewModel? MessageSource { get; private set; }

    internal async Task ShowSourceAsync(string roomId, MessageViewModel message)
    {
        string json;
        try
        {
            json = await _session.GetMessageSourceAsync(roomId, message.EventId, _lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ReportIssue($"Couldn't load the message source: {ex.Message}");
            return;
        }
        MessageSourceViewModel? source = null;
        source = new MessageSourceViewModel(message.EventId, json, () =>
        {
            if (MessageSource == source)
                MessageSource = null;
            RequestComposerFocus();
        });
        MessageSource = source;
    }

    internal void OnProfileSaved() => OnPropertyChanged(nameof(CurrentUser));

    /// <summary>The open Room settings dialog, if any.</summary>
    [ObservableProperty]
    public partial RoomSettingsViewModel? RoomSettings { get; private set; }

    partial void OnRoomSettingsChanged(RoomSettingsViewModel? oldValue, RoomSettingsViewModel? newValue) => oldValue?.Dispose();

    internal void OpenRoomSettings(RoomViewModel room, RoomSettingsPage initialPage = RoomSettingsPage.General)
    {
        RoomSettingsViewModel? settings = null;
        settings = new RoomSettingsViewModel(this, room, () =>
        {
            if (RoomSettings == settings)
                RoomSettings = null;
            RequestComposerFocus();
        }, initialPage: initialPage);
        RoomSettings = settings;
        _ = settings.LoadAsync();
    }

    /// <summary>The open room preview dialog, if any.</summary>
    [ObservableProperty]
    public partial RoomPreviewViewModel? RoomPreview { get; private set; }

    partial void OnRoomPreviewChanged(RoomPreviewViewModel? oldValue, RoomPreviewViewModel? newValue) => oldValue?.Dispose();

    internal void OpenRoomPreview(string target, ChatRoomPreview? initialPreview = null)
    {
        RoomPreviewViewModel? preview = null;
        preview = new RoomPreviewViewModel(this, target, () =>
        {
            if (RoomPreview == preview)
                RoomPreview = null;
            RequestComposerFocus();
        }, initialPreview);
        RoomPreview = preview;
        _ = preview.LoadAsync();
    }

    /// <summary>The open Manage rooms dialog, if any.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManageRoomsOpen))]
    public partial ManageRoomsViewModel? ManageRooms { get; private set; }

    public bool IsManageRoomsOpen => ManageRooms != null;

    partial void OnManageRoomsChanged(ManageRoomsViewModel? oldValue, ManageRoomsViewModel? newValue) => oldValue?.Dispose();

    [RelayCommand]
    private void OpenManageRooms() => OpenManageRooms(ManageRoomsPage.MyRooms);

    internal void OpenManageRooms(ManageRoomsPage initialPage)
    {
        if (ManageRooms is { } existing)
        {
            existing.SelectedPageIndex = (int)initialPage;
            return;
        }
        ManageRoomsViewModel? dialog = null;
        dialog = new ManageRoomsViewModel(this, () =>
        {
            if (ManageRooms == dialog)
                ManageRooms = null;
            RequestComposerFocus();
        }, initialPage);
        ManageRooms = dialog;
    }

    /// <summary>The open dialog for leaving a space and optionally its rooms, if any.</summary>
    [ObservableProperty]
    public partial LeaveSpaceViewModel? LeaveSpace { get; private set; }

    internal void OpenLeaveSpace(string spaceId)
    {
        if (!_spacesById.TryGetValue(spaceId, out var info))
            return;
        var children = CollectLeaveSpaceChildren(spaceId);
        LeaveSpace?.Dispose();
        LeaveSpaceViewModel? dialog = null;
        dialog = new LeaveSpaceViewModel(this, spaceId, info.Name, children, () =>
        {
            if (LeaveSpace == dialog)
            {
                dialog?.Dispose();
                LeaveSpace = null;
            }
            RequestComposerFocus();
        });
        LeaveSpace = dialog;
    }

    private List<(string Id, string Name, string? AvatarUrl, bool IsSpace)> CollectLeaveSpaceChildren(string spaceId)
    {
        var result = new List<(string Id, string Name, string? AvatarUrl, bool IsSpace)>();
        var visitedSpaces = new HashSet<string>(StringComparer.Ordinal) { spaceId };
        var seenRooms = new HashSet<string>(StringComparer.Ordinal);
        void Walk(string currentId)
        {
            if (!_spacesById.TryGetValue(currentId, out var current))
                return;
            foreach (var roomId in current.RoomIds)
            {
                if (seenRooms.Add(roomId) && _roomsById.TryGetValue(roomId, out var room))
                    result.Add((room.RoomId, room.Name, room.AvatarUrl, false));
            }
            foreach (var subId in current.Subspaces)
            {
                if (!visitedSpaces.Add(subId) || !_spacesById.TryGetValue(subId, out var sub))
                    continue;
                result.Add((sub.SpaceId, sub.Name, sub.AvatarUrl, true));
                Walk(subId);
            }
        }
        Walk(spaceId);
        return result;
    }

    internal void OpenSpaceSettings(string spaceId, RoomSettingsPage initialPage = RoomSettingsPage.General)
    {
        if (!_spacesById.TryGetValue(spaceId, out var info))
            return;
        RoomSettingsViewModel? settings = null;
        settings = RoomSettingsViewModel.ForSpace(this, info, () =>
        {
            if (RoomSettings == settings)
                RoomSettings = null;
            RequestComposerFocus();
        }, initialPage: initialPage);
        RoomSettings = settings;
        _ = settings.LoadAsync();
    }

    internal RoomViewModel? FindRoom(string roomId) => _roomsById.GetValueOrDefault(roomId);
    internal ChatSpaceInfo? FindSpace(string spaceId) => _spacesById.GetValueOrDefault(spaceId);
    internal IReadOnlyList<ChatSpaceInfo> GetAllSpaces() => _allSpaces;
    internal IReadOnlyList<ChatSpaceInfo> GetRootSpaces() => _spaces.Select(g => g.SpaceInfo).OfType<ChatSpaceInfo>().ToList();

    internal IReadOnlyList<string> GetRestrictionSpaceIdsForRoom(string roomId)
    {
        // Prefer root spaces containing this room (directly or through a subspace) so all space members can join.
        var roots = new List<string>();
        foreach (var root in _spaces)
        {
            if (ContainsRoomInSubtree(root.Id, roomId) && !roots.Contains(root.Id, StringComparer.Ordinal))
                roots.Add(root.Id);
        }
        if (roots.Count > 0)
            return roots;
        return _allSpaces.Where(s => s.RoomIds.Contains(roomId)).Select(s => s.SpaceId).ToList();
    }

    private string FindRootSpaceId(string spaceId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { spaceId };
        var current = spaceId;
        while (_spacesById.TryGetValue(current, out var info) && info.ParentSpaces.Count > 0)
        {
            var next = info.ParentSpaces.FirstOrDefault(p => _spacesById.ContainsKey(p) && visited.Add(p));
            if (next == null)
                break;
            current = next;
        }
        return current;
    }

    internal void ToggleSubspaceCollapsed(string spaceId)
    {
        if (!_collapsedSubspaces.Add(spaceId))
            _collapsedSubspaces.Remove(spaceId);
        RefreshSidebar();
    }

    [RelayCommand]
    private void InviteToSpace(RoomGroupViewModel? group)
    {
        if (group is { IsSpace: true })
            AskToInviteToSpace(group.Id);
    }

    [RelayCommand]
    private void OpenSpaceSettingsForGroup(RoomGroupViewModel? group)
    {
        if (group is { IsSpace: true })
            OpenSpaceSettings(group.Id);
    }

    [RelayCommand]
    private void LeaveSpaceForGroup(RoomGroupViewModel? group)
    {
        if (group is { IsSpace: true })
            OpenLeaveSpace(group.Id);
    }

    internal void AskToInviteToSpace(string spaceId)
    {
        if (!_spacesById.TryGetValue(spaceId, out var space) || !space.Permissions.Invite)
            return;
        QuestionViewModel? question = null;
        question = new QuestionViewModel($"Invite to {space.Name}", "Enter their Matrix ID.",
            [QuestionChoice.Cancel(), new("Invite", () => InviteToSpaceAsync(spaceId, question!.InputText), IsAccent: true)],
            inputPlaceholder: "@alice:example.org");
        Ask(question);
    }

    private async Task InviteToSpaceAsync(string spaceId, string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return;
        try
        {
            await _session.InviteAsync(spaceId, userId.Trim(), _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Inviting {userId.Trim()} failed: {ex.Message}");
        }
    }

    internal void AskToRemoveFromSpace(string spaceId, string childId, string childName, bool isSubspace)
    {
        if (!_spacesById.TryGetValue(spaceId, out var space))
            return;
        var kind = isSubspace ? "subspace" : "room";
        Ask(new QuestionViewModel($"Remove {childName} from {space.Name}?",
            $"The {kind} stays on the server; it just won't be listed in {space.Name} anymore.",
            [QuestionChoice.Cancel(), new("Remove", () => RemoveChildFromSpaceAsync(spaceId, childId, childName), IsAccent: true)]));
    }

    private async Task RemoveChildFromSpaceAsync(string spaceId, string childId, string childName)
    {
        try
        {
            await _session.RemoveSpaceChildAsync(spaceId, childId, _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Removing {childName} failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void RemoveRoomFromSelectedSpace(RoomViewModel? room)
    {
        if (room == null || SelectedRoomGroup is not { IsSpace: true } group)
            return;
        // Find the direct parent space inside the selected root space where we can manage children.
        var parentId = FindDirectParentInSubtree(group.Id, room.RoomId);
        if (parentId != null && _spacesById.TryGetValue(parentId, out var parent) && parent.Permissions.ManageSpaceChildren)
            AskToRemoveFromSpace(parentId, room.RoomId, room.Name, isSubspace: false);
    }

    private string? FindDirectParentInSubtree(string rootSpaceId, string roomId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? Walk(string currentId)
        {
            if (!visited.Add(currentId) || !_spacesById.TryGetValue(currentId, out var info))
                return null;
            if (info.RoomIds.Contains(roomId))
                return currentId;
            foreach (var subId in info.Subspaces)
            {
                if (Walk(subId) is { } found)
                    return found;
            }
            return null;
        }
        return Walk(rootSpaceId);
    }

    /// <summary>The open dialog for another device that asks to be verified, if any.</summary>
    [ObservableProperty]
    public partial DeviceVerificationRequestViewModel? DeviceVerificationRequest { get; private set; }

    /// <summary>Non-modal top banner for an incoming user verification request, if any.</summary>
    [ObservableProperty]
    public partial UserVerificationBannerViewModel? IncomingUserVerification { get; private set; }

    /// <summary>The open dialog for an interactive user-to-user emoji verification, if any.</summary>
    [ObservableProperty]
    public partial UserVerificationViewModel? UserVerification { get; private set; }

    /// <summary>Requests that come while one is open are ignored; the other device can ask again.</summary>
    private void AskAboutDeviceVerification(IDeviceVerificationRequest request)
    {
        if (DeviceVerificationRequest != null || request.Expired.IsCancellationRequested)
            return;
        DeviceVerificationRequestViewModel? dialog = null;
        dialog = new DeviceVerificationRequestViewModel(request, () =>
        {
            if (DeviceVerificationRequest != dialog)
                return;
            DeviceVerificationRequest = null;
            RequestComposerFocus();
        });
        DeviceVerificationRequest = dialog;
    }

    private void OfferUserVerification(IUserVerificationRequest request)
    {
        if (IncomingUserVerification != null || UserVerification != null || request.Expired.IsCancellationRequested)
            return;
        UserVerificationBannerViewModel? banner = null;
        banner = new UserVerificationBannerViewModel(request, AcceptUserVerification, () =>
        {
            if (IncomingUserVerification == banner)
                IncomingUserVerification = null;
        });
        IncomingUserVerification = banner;
    }

    private void AcceptUserVerification(IUserVerificationRequest request)
    {
        UserVerificationViewModel? dialog = null;
        dialog = new UserVerificationViewModel(request, () =>
        {
            if (UserVerification != dialog)
                return;
            UserVerification = null;
            RequestComposerFocus();
        });
        UserVerification = dialog;
    }

    internal void StartUserVerification(ChatUser user)
    {
        if (user.UserId == CurrentUser.UserId)
            return;
        if (UserVerification is { IsDone: false, IsFailed: false, IsIntro: false })
            return;
        UserVerificationViewModel? dialog = null;
        dialog = new UserVerificationViewModel(user, ct => _session.VerifyUserAsync(user.UserId, ct), () =>
        {
            if (UserVerification != dialog)
                return;
            UserVerification = null;
            RequestComposerFocus();
        });
        UserVerification = dialog;
    }

    /// <summary>The dialog showing a new recovery key created or reset from settings, if any.</summary>
    [ObservableProperty]
    public partial RecoveryKeyViewModel? RecoveryKey { get; private set; }

    internal void ShowRecoveryKey(string recoveryKey)
    {
        RecoveryKeyViewModel? dialog = null;
        dialog = new RecoveryKeyViewModel(recoveryKey, () =>
        {
            if (RecoveryKey != dialog)
                return;
            RecoveryKey = null;
            RequestComposerFocus();
        });
        RecoveryKey = dialog;
    }

    /// <summary>The open Change password dialog, if any.</summary>
    [ObservableProperty]
    public partial ChangePasswordViewModel? ChangePassword { get; private set; }

    internal void OpenChangePassword()
    {
        ChangePasswordViewModel? dialog = null;
        dialog = new ChangePasswordViewModel(_session, _lifetimeToken, signedOutOthers =>
        {
            if (signedOutOthers && AccountSettings != null)
                _ = AccountSettings.Devices.LoadAsync();
        }, () =>
        {
            if (ChangePassword != dialog)
                return;
            ChangePassword = null;
            if (AccountSettings == null)
                RequestComposerFocus();
        });
        ChangePassword = dialog;
    }

    /// <summary>The open Add email dialog, if any.</summary>
    [ObservableProperty]
    public partial AddEmailViewModel? AddEmail { get; private set; }

    internal void OpenAddEmail()
    {
        AddEmailViewModel? dialog = null;
        dialog = new AddEmailViewModel(_session, _lifetimeToken, () =>
        {
            if (AccountSettings != null)
                _ = AccountSettings.Profile.LoadContactAddressesAsync();
        }, () =>
        {
            if (AddEmail != dialog)
                return;
            AddEmail = null;
            if (AccountSettings == null)
                RequestComposerFocus();
        });
        AddEmail = dialog;
    }

    /// <summary>The open Deactivate account dialog, if any.</summary>
    [ObservableProperty]
    public partial DeactivateAccountViewModel? DeactivateAccount { get; private set; }

    internal void OpenDeactivateAccount()
    {
        DeactivateAccountViewModel? dialog = null;
        dialog = new DeactivateAccountViewModel(_session, _lifetimeToken, () => _ = FinishDeactivationAsync(), () =>
        {
            if (DeactivateAccount != dialog)
                return;
            DeactivateAccount = null;
            if (AccountSettings == null)
                RequestComposerFocus();
        });
        DeactivateAccount = dialog;
    }

    private async Task FinishDeactivationAsync()
    {
        await DisposeAsync();
        _onSessionEnded(null);
    }

    /// <summary>The question shown over the chat, if any. Further questions wait until it is answered.</summary>
    [ObservableProperty]
    public partial QuestionViewModel? Question { get; private set; }

    private readonly Queue<QuestionViewModel> _waitingQuestions = new();

    internal void Ask(QuestionViewModel question)
    {
        question.OnAnswer = AnswerAsync;
        if (Question == null)
            Question = question;
        else
            _waitingQuestions.Enqueue(question);
    }

    [RelayCommand]
    private async Task AnswerAsync(QuestionChoice? choice)
    {
        if (choice == null || Question?.Choices.Contains(choice) != true)
            return;
        Question = _waitingQuestions.TryDequeue(out var next) ? next : null;
        if (Question == null)
            RequestComposerFocus();
        await choice.Pick();
    }

    /// <summary>Withdraws a question that is shown or waiting.</summary>
    private void Withdraw(QuestionViewModel question)
    {
        if (Question == question)
        {
            Question = _waitingQuestions.TryDequeue(out var next) ? next : null;
            if (Question == null)
                RequestComposerFocus();
            return;
        }
        var waiting = _waitingQuestions.Where(q => q != question).ToList();
        _waitingQuestions.Clear();
        foreach (var q in waiting)
            _waitingQuestions.Enqueue(q);
    }

    // Pending invites kept even when the user clicks "Later" on the popup, shown in Manage rooms → Invites.
    private readonly List<InviteReceived> _pendingInvites = [];
    // Open invite questions by room ID. One answered here or in another app goes away when handled or joined.
    private readonly Dictionary<string, QuestionViewModel> _inviteQuestions = new(StringComparer.Ordinal);
    // Pending incoming join requests by (roomId, userId), also kept when the user clicks "Later".
    private readonly Dictionary<(string RoomId, string UserId), JoinRequestReceived> _pendingJoinRequests = new();
    // Open join request questions by (roomId, userId).
    private readonly Dictionary<(string RoomId, string UserId), QuestionViewModel> _joinRequestQuestions = new();
    // Pending outgoing join requests (knocked rooms), shown in Manage rooms → Invites and Discover.
    private List<ChatKnockedRoom> _knockedRooms = [];
    // The room of an invite the user accepted here, opened once it is joined.
    private string? _roomToOpenOnJoin;

    public IReadOnlyList<InviteReceived> PendingInvites => _pendingInvites;
    public int PendingInviteCount => _pendingInvites.Count;
    public bool HasPendingInvites => _pendingInvites.Count > 0;
    public IReadOnlyList<ChatKnockedRoom> KnockedRooms => _knockedRooms;

    internal bool IsRoomKnocked(string roomId) => _knockedRooms.Any(k => k.RoomId == roomId);

    internal IReadOnlyList<JoinRequestReceived> GetPendingJoinRequests(string roomId)
        => _pendingJoinRequests.Values.Where(r => r.RoomId == roomId).ToList();

    private void NotifyPendingInvitesChanged()
    {
        OnPropertyChanged(nameof(PendingInvites));
        OnPropertyChanged(nameof(PendingInviteCount));
        OnPropertyChanged(nameof(HasPendingInvites));
        ManageRooms?.RefreshInvites();
    }

    private void RemovePendingInvite(string roomId)
    {
        var removed = _pendingInvites.RemoveAll(i => i.RoomId == roomId) > 0;
        if (_inviteQuestions.Remove(roomId, out var question))
            Withdraw(question);
        if (removed)
            NotifyPendingInvitesChanged();
    }

    private void AskAboutInvite(InviteReceived invite)
    {
        if (_roomsById.ContainsKey(invite.RoomId) || _spacesById.ContainsKey(invite.RoomId))
            return;
        var existingIndex = _pendingInvites.FindIndex(i => i.RoomId == invite.RoomId);
        if (existingIndex >= 0)
            _pendingInvites[existingIndex] = invite;
        else
            _pendingInvites.Add(invite);
        NotifyPendingInvitesChanged();

        if (_inviteQuestions.ContainsKey(invite.RoomId))
            return;
        var from = invite.From.DisplayName;
        var title = invite.IsDirect ? $"{from} wants to chat with you"
            : invite.IsSpace ? $"{from} invited you to the space {invite.Name}"
            : $"{from} invited you to {invite.Name}";
        var question = new QuestionViewModel(title, $"Sent by {invite.From.UserId}", [
            new("Later", () => AnswerInviteAsync(invite, null)),
            new("Decline", () => AnswerInviteAsync(invite, accept: false)),
            new("Accept", () => AnswerInviteAsync(invite, accept: true), IsAccent: true),
        ], quote: invite.Topic);
        _inviteQuestions[invite.RoomId] = question;
        Ask(question);
        if (_isInitialSyncDone && _session.NotificationSettings.Enabled && !IsUserMuted(invite.From.UserId))
        {
            if (!IsWindowActive)
                HasMessagesWhileAway = true;
            if (PlaySound)
                PlayNotificationSound();
        }
    }

    /// <param name="accept">Null to answer later; the invite stays in Manage rooms → Invites.</param>
    private async Task AnswerInviteAsync(InviteReceived invite, bool? accept)
    {
        _inviteQuestions.Remove(invite.RoomId);
        if (accept == null)
            return;
        try
        {
            if (accept == false)
                await DeclinePendingInviteAsync(invite);
            else
                await AcceptPendingInviteAsync(invite, openDiscoverForSpace: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue(accept == true ? $"Joining {invite.Name} failed: {ex.Message}" : $"Declining the invite failed: {ex.Message}");
        }
    }

    internal async Task AcceptPendingInviteAsync(InviteReceived invite, bool openDiscoverForSpace)
    {
        await _session.AcceptInviteAsync(invite.RoomId, _lifetimeToken);
        RemovePendingInvite(invite.RoomId);
        if (invite.IsSpace)
        {
            if (openDiscoverForSpace)
            {
                if (_spacesById.ContainsKey(invite.RoomId))
                    SelectSpaceAndBrowse(invite.RoomId);
                else
                    _spaceToBrowseOnJoin = invite.RoomId;
            }
        }
        else
        {
            OpenWhenJoined(invite.RoomId);
        }
    }

    internal async Task DeclinePendingInviteAsync(InviteReceived invite)
    {
        await _session.DeclineInviteAsync(invite.RoomId, _lifetimeToken);
        RemovePendingInvite(invite.RoomId);
    }

    private void OnInvitedRoomJoined(string roomId)
    {
        RemovePendingInvite(roomId);
        if (_roomToOpenOnJoin == roomId && _roomsById.TryGetValue(roomId, out var room))
        {
            _roomToOpenOnJoin = null;
            SelectedConversation = room;
        }
        ManageRooms?.OnRoomJoined(roomId);
    }

    private void AskAboutJoinRequest(JoinRequestReceived request)
    {
        var key = (request.RoomId, request.From.UserId);
        _pendingJoinRequests[key] = request;
        if (_roomsById.TryGetValue(request.RoomId, out var room))
        {
            var tracked = GetPendingJoinRequests(request.RoomId);
            var count = Math.Max(room.PendingJoinRequestCount, tracked.Count);
            room.SetPendingJoinRequests(count, tracked.Count == 1 ? tracked[0].From.DisplayName : null);
        }
        if (RoomSettings?.Room.RoomId == request.RoomId)
            _ = RoomSettings.RefreshJoinRequestsAsync();

        if (_joinRequestQuestions.ContainsKey(key))
            return;
        var question = new QuestionViewModel($"{request.From.DisplayName} asks to join {request.RoomName}",
            $"Sent by {request.From.UserId}", [
                new("Later", () => AnswerJoinRequestAsync(request, null)),
                new("Decline", () => AnswerJoinRequestAsync(request, accept: false)),
                new("Accept", () => AnswerJoinRequestAsync(request, accept: true), IsAccent: true),
            ], quote: request.Reason);
        _joinRequestQuestions[key] = question;
        Ask(question);
        if (_isInitialSyncDone && _session.NotificationSettings.Enabled && !IsUserMuted(request.From.UserId))
        {
            if (!IsWindowActive)
                HasMessagesWhileAway = true;
            if (PlaySound)
                PlayNotificationSound();
        }
    }

    private async Task AnswerJoinRequestAsync(JoinRequestReceived request, bool? accept)
    {
        _joinRequestQuestions.Remove((request.RoomId, request.From.UserId));
        if (accept == null)
            return;
        try
        {
            await HandleJoinRequestAsync(request.RoomId, request.From.UserId, accept == true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue(accept == true
                ? $"Accepting {request.From.DisplayName}'s request failed: {ex.Message}"
                : $"Declining {request.From.DisplayName}'s request failed: {ex.Message}");
        }
    }

    internal async Task HandleJoinRequestAsync(string roomId, string userId, bool accept)
    {
        if (accept)
            await _session.AcceptJoinRequestAsync(roomId, userId, _lifetimeToken);
        else
            await _session.DeclineJoinRequestAsync(roomId, userId, reason: null, _lifetimeToken);

        var key = (roomId, userId);
        _pendingJoinRequests.Remove(key);
        if (_joinRequestQuestions.Remove(key, out var question))
            Withdraw(question);

        if (_roomsById.TryGetValue(roomId, out var room))
        {
            var tracked = GetPendingJoinRequests(roomId);
            var nextCount = Math.Max(tracked.Count, room.PendingJoinRequestCount - 1);
            room.SetPendingJoinRequests(nextCount, tracked.Count == 1 ? tracked[0].From.DisplayName : null);
        }
    }

    private void SyncRoomJoinRequestCountFromServer(RoomViewModel room, int serverCount)
    {
        if (serverCount == 0)
        {
            foreach (var key in _pendingJoinRequests.Keys.Where(k => k.RoomId == room.RoomId).ToList())
            {
                _pendingJoinRequests.Remove(key);
                if (_joinRequestQuestions.Remove(key, out var question))
                    Withdraw(question);
            }
            room.SetPendingJoinRequests(0, null);
        }
        else
        {
            var tracked = GetPendingJoinRequests(room.RoomId);
            room.SetPendingJoinRequests(serverCount, serverCount == 1 && tracked.Count == 1 ? tracked[0].From.DisplayName : null);
        }
    }

    internal void CloseManageRooms()
    {
        if (ManageRooms != null)
            ManageRooms = null;
    }

    internal void OpenJoinedRoom(string roomId)
    {
        if (_roomsById.TryGetValue(roomId, out var room))
        {
            SelectedConversation = room;
            CloseManageRooms();
        }
    }

    /// <summary>Opens the room now if it is here already, else once it is joined. For a space, selects it and opens its room browser.</summary>
    internal void OpenWhenJoined(string roomId)
    {
        if (_roomsById.TryGetValue(roomId, out var room))
            SelectedConversation = room;
        else if (_spacesById.ContainsKey(roomId))
            SelectSpaceAndBrowse(roomId);
        else
        {
            _roomToOpenOnJoin = roomId;
            _spaceToBrowseOnJoin = roomId;
        }
    }

    private void SelectSpaceAndBrowse(string spaceId)
    {
        var rootId = FindRootSpaceId(spaceId);
        if (_spaces.FirstOrDefault(s => s.Id == rootId) is { } group)
            SelectedRoomGroup = group;
        OpenManageRooms(ManageRoomsPage.JoinRooms);
    }

    internal bool TryOpenJoinedRoomLink(string target)
    {
        if (_session.ReadRoomLink(target) is { JoinedRoomId: { } roomId } && _roomsById.TryGetValue(roomId, out var room))
        {
            SelectedConversation = room;
            return true;
        }
        return false;
    }

    [ObservableProperty]
    public partial CreateRoomViewModel? CreateRoom { get; private set; }

    internal void OpenCreateRoomDialog() => OpenCreateDialog(isSpace: false, parentSpaceId: null);

    internal void AskToCreateRoomInSpace(string spaceId)
        => OpenCreateDialog(isSpace: false, parentSpaceId: spaceId);

    internal void AskToCreateSpace(string? ParentSpaceIdOverride = null)
        => OpenCreateDialog(isSpace: true, parentSpaceId: ParentSpaceIdOverride);

    private void OpenCreateDialog(bool isSpace, string? parentSpaceId)
    {
        string? parentName = null;
        string? restrictedSpaceId = null;
        string? restrictedSpaceName = null;
        if (parentSpaceId != null && _spacesById.TryGetValue(parentSpaceId, out var parent))
        {
            parentName = parent.Name;
            if (!isSpace)
            {
                restrictedSpaceId = FindRootSpaceId(parentSpaceId);
                restrictedSpaceName = _spacesById.TryGetValue(restrictedSpaceId, out var root) ? root.Name : parent.Name;
            }
        }
        CreateRoomViewModel? dialog = null;
        dialog = new CreateRoomViewModel(_session, _lifetimeToken, createdId =>
        {
            if (isSpace)
            {
                var rootId = parentSpaceId != null ? FindRootSpaceId(parentSpaceId) : createdId;
                if (_spaces.FirstOrDefault(s => s.Id == rootId) is { } group)
                    SelectedRoomGroup = group;
            }
            else
            {
                OpenWhenJoined(createdId);
            }
        }, () =>
        {
            if (CreateRoom == dialog)
                CreateRoom = null;
        }, isSpace: isSpace, parentSpaceId: parentSpaceId, parentSpaceName: parentName,
            restrictedSpaceId: restrictedSpaceId, restrictedSpaceName: restrictedSpaceName);
        CreateRoom = dialog;
    }

    [RelayCommand]
    private void AskToOpenDirectChat()
    {
        QuestionViewModel? question = null;
        question = new QuestionViewModel("New direct message", "Enter their Matrix ID.",
            [QuestionChoice.Cancel(), new("Start chat", () => OpenDirectChatAsync(question!.InputText), IsAccent: true)],
            inputPlaceholder: "@alice:example.org");
        Ask(question);
    }

    /// <summary>Opens the direct chat with the user. If there is none yet, creates it and invites them.</summary>
    internal async Task OpenDirectChatAsync(string userId)
    {
        userId = userId.Trim();
        if (userId.Length == 0)
            return;
        if (userId == CurrentUser.UserId)
        {
            ReportIssue("You can't start a direct chat with yourself.");
            return;
        }
        try
        {
            OpenWhenJoined(await _session.OpenDirectChatAsync(userId, _lifetimeToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Starting a chat with {userId} failed: {ex.Message}");
        }
    }

    /// <summary>Opens the room a clicked link points at, or shows its preview to join or knock. False when it isn't a link to a room.</summary>
    internal bool OpenRoomLink(string link)
    {
        if (_session.ReadRoomLink(link) is not { } roomLink)
            return false;
        if (roomLink.JoinedRoomId is { } roomId && _roomsById.TryGetValue(roomId, out var room))
        {
            SelectedConversation = room;
            return true;
        }
        OpenRoomPreview(link);
        return true;
    }

    internal async Task JoinReplacementRoomAsync(RoomViewModel room)
    {
        try
        {
            OpenWhenJoined(await _session.JoinReplacementRoomAsync(room.RoomId, _lifetimeToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Joining the new room failed: {ex.Message}", room);
        }
    }

    internal void AskToLeave(RoomViewModel room)
        => Ask(new QuestionViewModel($"Leave {room.Name}?", "You can come back if the room is public or someone invites you again.",
            [QuestionChoice.Cancel(), new("Leave", () => LeaveRoomAsync(room), IsAccent: true)]));

    internal void AskToEnableEncryption(RoomViewModel room, Func<Task>? onConfirm = null)
    {
        if (!room.CanEnableEncryption)
            return;
        var warning = room.JoinRule == ChatJoinRule.Public
            ? "Anyone can join this room, so encryption isn't recommended here."
            : null;
        Ask(new QuestionViewModel(
            "Enable encryption?",
            "Once enabled, encryption can never be turned off. Earlier messages stay unencrypted, message search stops working in this room, and bots or members without a verified device won't be able to read new messages.",
            [QuestionChoice.Cancel(), new("Enable encryption", onConfirm ?? (() => EnableEncryptionAsync(room)), IsAccent: true)],
            warning: warning));
    }

    private async Task EnableEncryptionAsync(RoomViewModel room)
    {
        try
        {
            await _session.EnableEncryptionAsync(room.RoomId, _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Enabling encryption failed: {ex.Message}", room);
        }
    }

    private async Task LeaveRoomAsync(RoomViewModel room)
    {
        try
        {
            await _session.LeaveRoomAsync(room.RoomId, _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Leaving {room.Name} failed: {ex.Message}");
        }
    }

    internal async Task SetFavouriteAsync(RoomViewModel room, bool isFavourite)
    {
        try
        {
            await _session.SetFavouriteAsync(room.RoomId, isFavourite, _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue(isFavourite ? $"Adding {room.Name} to favourites failed: {ex.Message}" : $"Removing {room.Name} from favourites failed: {ex.Message}", room);
        }
    }

    internal void AskToInvite(RoomViewModel room)
    {
        if (!room.Permissions.Invite)
            return;
        QuestionViewModel? question = null;
        question = new QuestionViewModel($"Invite to {room.Name}", "Enter their Matrix ID.",
            [QuestionChoice.Cancel(), new("Invite", () => InviteAsync(room, question!.InputText), IsAccent: true)],
            inputPlaceholder: "@alice:example.org");
        Ask(question);
    }

    private async Task InviteAsync(RoomViewModel room, string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return;
        try
        {
            await _session.InviteAsync(room.RoomId, userId.Trim(), _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Inviting {userId.Trim()} failed: {ex.Message}", room);
        }
    }

    [ObservableProperty]
    public partial Dictionary<string, string> UserColors { get; internal set; } = [];

    [ObservableProperty]
    public partial UserColorViewModel? UserColorDialog { get; private set; }

    internal void OpenUserColorDialog(ChatUser user)
    {
        UserColorDialog = new UserColorViewModel(user.DisplayName, UserColors.GetValueOrDefault(user.UserId),
            AppThemes.Saved, color => SetUserColor(user.UserId, color),
            () =>
            {
                UserColorDialog = null;
                RequestComposerFocus();
            });
    }

    internal void SetUserColor(string userId, string? color)
    {
        var updated = new Dictionary<string, string>(UserColors);
        if (color == null)
            updated.Remove(userId);
        else
            updated[userId] = color;
        UserColors = updated;
        Members.FirstOrDefault(m => m.User.UserId == userId)?.RefreshColor();
        foreach (var room in _roomsById.Values)
        {
            if (room.DirectPartner?.UserId == userId)
                room.RefreshDirectPartnerColor();
        }
    }

    internal async Task SetMutedAsync(ChatUser user, bool mute)
    {
        try
        {
            if (mute)
                await _session.MuteUserAsync(user.UserId, _lifetimeToken);
            else
                await _session.UnmuteUserAsync(user.UserId, _lifetimeToken);
            OnNotificationSettingsChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue(mute ? $"Muting {user.DisplayName} failed: {ex.Message}" : $"Unmuting {user.DisplayName} failed: {ex.Message}");
        }
    }

    private void OnNotificationSettingsChanged()
    {
        if (IsMemberListOpen)
            _ = LoadMembersAsync();
        AccountSettings?.RefreshNotifications();
    }

    internal void AskToIgnore(ChatUser user)
        => Ask(new QuestionViewModel($"Ignore {user.DisplayName}?",
            "You won't see their messages, reactions or invites in any room. You can stop ignoring them in Account settings.",
            [QuestionChoice.Cancel(), new("Ignore", () => SetIgnoredAsync(user, ignore: true), IsAccent: true)], quote: user.UserId));

    internal async Task SetIgnoredAsync(ChatUser user, bool ignore)
    {
        try
        {
            if (ignore)
                await _session.IgnoreUserAsync(user.UserId, _lifetimeToken);
            else
                await _session.UnignoreUserAsync(user.UserId, _lifetimeToken);
            OnIgnoredUsersChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue(ignore ? $"Ignoring {user.DisplayName} failed: {ex.Message}" : $"Unignoring {user.DisplayName} failed: {ex.Message}");
        }
    }

    /// <summary>Loads the timelines again, which leaves out ignored people's messages or brings them back.</summary>
    private void OnIgnoredUsersChanged()
    {
        foreach (var room in Rooms)
        {
            room.ReloadMessages();
            room.RefreshPreview();
            if (room.IsDirect)
                room.RefreshDirectPartnerVerification();
        }
        if (IsMemberListOpen)
            _ = LoadMembersAsync();
        AccountSettings?.RefreshIgnoredUsers();
    }

    internal bool IsUserIgnored(string userId) => _session.IgnoredUsers.Any(u => u.UserId == userId);

    internal void AskToKick(RoomViewModel room, MemberViewModel member)
    {
        var name = member.User.DisplayName;
        if (member.IsInvited)
        {
            Ask(new QuestionViewModel($"Cancel {name}'s invite?", $"They won't be able to join {room.Name} with it.",
                [QuestionChoice.Cancel("Keep invite"), new("Cancel invite", () => KickAsync(room, member.User, null), IsAccent: true)]));
            return;
        }
        QuestionViewModel? question = null;
        question = new QuestionViewModel($"Remove {name} from {room.Name}?", "They can come back if the room is public or someone invites them again.",
            [QuestionChoice.Cancel(), new("Remove", () => KickAsync(room, member.User, question!.InputText), IsAccent: true)],
            inputPlaceholder: "Reason (optional)");
        Ask(question);
    }

    internal void AskToBan(RoomViewModel room, MemberViewModel member)
    {
        QuestionViewModel? question = null;
        question = new QuestionViewModel($"Ban {member.User.DisplayName} from {room.Name}?",
            "They can't come back until someone unbans them in Room settings.",
            [QuestionChoice.Cancel(), new("Ban", () => BanAsync(room, member.User, question!.InputText), IsAccent: true)],
            inputPlaceholder: "Reason (optional)");
        Ask(question);
    }

    private async Task KickAsync(RoomViewModel room, ChatUser user, string? reason)
    {
        try
        {
            await _session.KickAsync(room.RoomId, user.UserId, NullIfBlank(reason), _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Removing {user.DisplayName} failed: {ex.Message}", room);
        }
    }

    private async Task BanAsync(RoomViewModel room, ChatUser user, string? reason)
    {
        try
        {
            await _session.BanAsync(room.RoomId, user.UserId, NullIfBlank(reason), _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Banning {user.DisplayName} failed: {ex.Message}", room);
        }
    }

    private static string? NullIfBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    internal void AskToDelete(ConversationViewModel conversation, MessageViewModel message)
        => Ask(new QuestionViewModel(message.IsOwn ? "Delete message?" : $"Delete {message.Sender.DisplayName}'s message?",
            "Others will see that a message was deleted here.",
            [QuestionChoice.Cancel(), new("Delete", () => conversation.DeleteAsync(message), IsAccent: true)],
            quote: message.PreviewText));

    [RelayCommand]
    private void AskToSignOut()
    {
        var question = new QuestionViewModel("Sign out?",
            "Signing out removes this device from your account. You'll need your password to sign in again.",
            [QuestionChoice.Cancel(), new("Sign out", SignOutFromMenuAsync, IsAccent: true)]);
        Ask(question);
        _ = WarnIfLastVerifiedDeviceAsync(question);
    }

    private async Task WarnIfLastVerifiedDeviceAsync(QuestionViewModel question)
    {
        if (_security != DeviceSecurity.Verified)
            return;
        try
        {
            var devices = await _session.GetDevicesAsync(_lifetimeToken);
            if (Question == question && devices.Any(d => d.IsCurrent && d.IsVerified) && !devices.Any(d => !d.IsCurrent && d.IsVerified))
                question.Warning = "You'll need your recovery key to read encrypted chats after signing in again.";
        }
        catch (Exception)
        {
        }
    }

    private async Task SignOutFromMenuAsync()
    {
        try
        {
            await SignOutAsync();
        }
        catch (Exception ex)
        {
            ReportIssue($"Signing out failed: {ex.Message}");
        }
    }

    private string? _generalIssue;
    private readonly Dictionary<string, List<ServerNoticeBanner>> _serverNoticesByRoom = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dismissedServerNoticeIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _serverNoticeLoadGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string RoomId, string EventId), int> _messageReloadGenerations = new();
    private readonly Dictionary<(string RoomId, string EventId), int> _reactionReloadGenerations = new();

    /// <summary>The latest problem of the open room, or else the latest one that concerns no room, until dismissed.</summary>
    public string? Issue => SelectedConversation?.Room.Issue ?? _generalIssue;

    /// <summary>Active notices pinned in the user's server notices room, shown across all rooms until unpinned or dismissed.</summary>
    public IReadOnlyList<ServerNoticeBanner> ServerNotices
    {
        get
        {
            var selectedRoomId = SelectedConversation?.Room.RoomId;
            return _serverNoticesByRoom.Values
                .SelectMany(list => list)
                .Where(notice => !_dismissedServerNoticeIds.Contains(notice.EventId))
                .Select(notice => notice with { ShowOpenRoom = selectedRoomId != notice.RoomId })
                .ToList();
        }
    }

    private WeakReference<MemberViewModel>? _standaloneUserCard;

    internal ChatUserEncryption? GetUserEncryption(string userId) => _session.GetUserEncryption(userId);

    internal async Task AcceptUserEncryptionChangeAsync(string userId)
    {
        try
        {
            await _session.AcceptUserEncryptionChangeAsync(userId, _lifetimeToken);
            var updated = _session.GetUserEncryption(userId) ?? new ChatUserEncryption(IsVerified: false, Notice: null);
            ApplyUserEncryption(userId, updated);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Accepting new encryption keys failed: {ex.Message}");
        }
    }

    internal void AskToReviewEncryptionNotice(ChatUser user, ChatUserEncryptionNotice? notice, RoomViewModel? continueRoom = null)
    {
        notice ??= _session.GetUserEncryption(user.UserId)?.Notice;
        if (notice == null)
            return;

        var title = notice.Kind == ChatUserEncryptionNoticeKind.VerifiedIdentityChanged
            ? $"{user.DisplayName}'s verified keys changed"
            : $"{user.DisplayName}'s encryption keys changed";
        var body = notice.Kind == ChatUserEncryptionNoticeKind.VerifiedIdentityChanged
            ? $"{notice.Message}\n\nAccepting clears this warning and marks {user.DisplayName} as unverified on this device. You can verify them again afterwards."
            : $"{notice.Message}\n\nAccepting marks {user.DisplayName}'s new keys as expected on this device.";
        List<QuestionChoice> choices = [QuestionChoice.Cancel()];
        if (notice.Kind == ChatUserEncryptionNoticeKind.IdentityChanged && user.UserId != CurrentUser.UserId)
        {
            choices.Add(new QuestionChoice("Verify", () =>
            {
                StartUserVerification(user);
                return Task.CompletedTask;
            }));
        }
        choices.Add(new QuestionChoice("Accept new keys", async () =>
        {
            await AcceptUserEncryptionChangeAsync(user.UserId);
            if (continueRoom != null)
                ReviewRoomEncryptionWarnings(continueRoom, skipUserId: user.UserId);
        }, IsAccent: true));
        Ask(new QuestionViewModel(title, body, choices));
    }

    internal void ReviewRoomEncryptionWarnings(RoomViewModel room, string? skipUserId = null)
    {
        var next = room.FlaggedMembers.FirstOrDefault(u => u.UserId != skipUserId);
        if (next == null)
            return;
        AskToReviewEncryptionNotice(next, _session.GetUserEncryption(next.UserId)?.Notice, continueRoom: room);
    }

    private void ApplyUserEncryption(string userId, ChatUserEncryption encryption)
    {
        foreach (var member in Members.Where(m => m.User.UserId == userId))
            member.Encryption = encryption;
        if (_standaloneUserCard?.TryGetTarget(out var card) == true && card.User.UserId == userId)
            card.Encryption = encryption;
        foreach (var room in _roomsById.Values)
        {
            room.Timeline.Messages.ApplyUserEncryption(userId, encryption);
            if (room.DirectPartner?.UserId == userId)
                room.RefreshDirectPartnerVerification();
        }
    }

    /// <summary>Reads session events until the session ends. Runs on the UI thread.</summary>
    public async Task RunAsync()
    {
        using var clock = new PeriodicTimer(TimeSpan.FromMinutes(1));
        _ = RefreshTimesAsync(clock);
        try
        {
            await foreach (var chatEvent in _session.ReadEventsAsync(_lifetimeToken))
                Apply(chatEvent);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
    }

    public void Apply(ChatEvent chatEvent)
    {
        switch (chatEvent)
        {
            case RoomJoined joined:
                AddRoom(joined.Room, joined.LatestMessage);
                OnInvitedRoomJoined(joined.Room.RoomId);
                break;
            case InviteReceived invite:
                AskAboutInvite(invite);
                break;
            case JoinRequestReceived joinRequest:
                AskAboutJoinRequest(joinRequest);
                break;
            case KnockedRoomsChanged knocked:
                ApplyKnockedRooms(knocked.Rooms);
                break;
            case DeviceVerificationRequested requested:
                AskAboutDeviceVerification(requested.Request);
                break;
            case UserVerificationRequested userRequested:
                OfferUserVerification(userRequested.Request);
                break;
            case RoomUpdated updated when _roomsById.TryGetValue(updated.Room.RoomId, out var room):
                var (wasDirect, hadUnread, wasFavourite, wasMuted, wasEncrypted) = (room.IsDirect, room.HasUnread, room.IsFavourite, room.IsMuted, room.IsEncrypted);
                var (wasName, wasTopic, wasUpgraded) = (room.Name, room.Topic, room.IsUpgraded);
                var wasPendingRequests = room.PendingJoinRequestCount;
                var memberCounts = (room.JoinedMemberCount, room.InvitedMemberCount);
                var wasPinned = room.PinnedMessageIds;
                var wasPinPermission = room.Permissions.PinMessages;
                var wasServerNotice = room.IsServerNoticeRoom;
                GetOrAddRoom(updated.Room);
                SyncRoomJoinRequestCountFromServer(room, updated.Room.PendingJoinRequestCount);
                if (room == SelectedConversation?.Room && !wasEncrypted && room.IsEncrypted)
                    Search.Close();
                if (room.IsDirect != wasDirect || room.HasUnread != hadUnread || room.IsFavourite != wasFavourite || room.IsMuted != wasMuted)
                    RefreshSidebar();
                if (room.Name != wasName || room.Topic != wasTopic || room.IsEncrypted != wasEncrypted || room.IsUpgraded != wasUpgraded || room.IsDirect != wasDirect)
                    ManageRooms?.RefreshMyRooms();
                if (room == _membersRoom && memberCounts != (room.JoinedMemberCount, room.InvitedMemberCount))
                    _ = LoadMembersAsync();
                if (RoomSettings?.Room == room && room.PendingJoinRequestCount != wasPendingRequests)
                    _ = RoomSettings.RefreshJoinRequestsAsync();
                var pinsChanged = !room.PinnedMessageIds.SequenceEqual(wasPinned, StringComparer.Ordinal);
                if (pinsChanged || room.Permissions.PinMessages != wasPinPermission)
                    PinnedMessages.OnRoomUpdated(room);
                Threads.OnRoomUpdated(room);
                if (room.IsServerNoticeRoom != wasServerNotice || (room.IsServerNoticeRoom && pinsChanged))
                    _ = RefreshServerNoticesAsync(room);
                break;
            case RoomLeft left when _roomsById.TryGetValue(left.RoomId, out var room):
                RemoveRoom(room);
                if (left.Removal is { } removal)
                    ReportIssue(DescribeRemoval(room.Name, removal));
                break;
            case RoomLeft left when _spacesById.TryGetValue(left.RoomId, out var space):
                if (left.Removal is { } spaceRemoval)
                    ReportIssue(DescribeRemoval(space.Name, spaceRemoval));
                break;
            case IgnoredUsersChanged:
                OnIgnoredUsersChanged();
                break;
            case NotificationSettingsChanged:
                OnNotificationSettingsChanged();
                break;
            case InvitesBlockedChanged:
                AccountSettings?.RefreshInvitesBlocked();
                break;
            case SpacesChanged changed:
                ApplySpaces(changed.Spaces);
                break;
            case PowerLevelsChanged changed:
                if (RoomSettings?.Room.RoomId == changed.RoomId)
                    RoomSettings.RefreshPowerLevels();
                if (_membersRoom?.RoomId == changed.RoomId)
                    _ = LoadMembersAsync();
                break;
            case MessageReceived received:
                AddMessage(received.Room, received.Message);
                break;
            case MessagesSkipped skipped when _roomsById.TryGetValue(skipped.RoomId, out var room):
                room.ReloadMessages();
                RefreshSidebar();
                break;
            case ConnectionChanged { State: ConnectionState.Locked } locked:
                ConnectionState = locked.State;
                ConnectionDetail = locked.Detail;
                // Nothing in the chat works anymore; the sign-in screen tells why and lets the user try again later.
                _ = ReturnToLoginAsync();
                break;
            case ConnectionChanged changed:
                ConnectionState = changed.State;
                ConnectionDetail = changed.Detail;
                if (changed.State == ConnectionState.Online && !_isInitialSyncDone)
                {
                    _isInitialSyncDone = true;
                    SelectedConversation ??= (RoomIdToOpenAtStart is { } roomId ? _roomsById.GetValueOrDefault(roomId) : null)
                        ?? Rooms.FirstOrDefault();
                }
                break;
            case MessageUpdated { Message: { } message } updated when _roomsById.TryGetValue(updated.RoomId, out var room):
                room.ApplyMessageUpdate(message);
                break;
            case MessageUpdated updated when _roomsById.TryGetValue(updated.RoomId, out var room) &&
                                             room.Timeline.Messages.Contains(updated.EventId):
                _ = ReloadMessageAsync(room, updated.EventId);
                break;
            case ReactionReceived reaction when _roomsById.TryGetValue(reaction.RoomId, out var room):
                room.Timeline.Messages.AddReaction(reaction.TargetEventId, reaction.Key, reaction.Sender);
                break;
            case ReactionRemoved reaction when _roomsById.TryGetValue(reaction.RoomId, out var room):
                room.Timeline.Messages.RemoveReaction(reaction.TargetEventId, reaction.Key, reaction.Sender);
                break;
            case ReactionsChanged { Reactions: { } reactions } changed when _roomsById.TryGetValue(changed.RoomId, out var room):
                room.Timeline.Messages.SetReactions(changed.TargetEventId, reactions);
                break;
            case ReactionsChanged changed when _roomsById.TryGetValue(changed.RoomId, out var room) &&
                                                room.Timeline.Messages.Contains(changed.TargetEventId):
                _ = ReloadReactionsAsync(room, changed.TargetEventId);
                break;
            case TypingChanged typing when _roomsById.TryGetValue(typing.RoomId, out var room):
                room.TypingText = FormatTyping(typing.Users);
                break;
            case ReceiptReceived receipt when _roomsById.TryGetValue(receipt.RoomId, out var room):
                room.Timeline.Messages.ApplyReceipt(receipt.EventId, receipt.User, receipt.ThreadRootId);
                break;
            case UserEncryptionChanged changed:
                ApplyUserEncryption(changed.UserId, changed.Encryption);
                break;
            case IssueReported issue:
                ReportIssue(issue.Message, issue.RoomId is { } issueRoomId ? _roomsById.GetValueOrDefault(issueRoomId) : null);
                break;
            case DeviceSecurityChanged changed:
                KeyBackupState = changed.KeyBackupState;
                AccountSettings?.Devices.RefreshKeyBackupState();
                if (_security != changed.Security)
                {
                    var notice = changed.Security == DeviceSecurity.IdentityChanged
                        ? null
                        : _security == DeviceSecurity.EncryptionNotSetUp
                            ? "Encryption was set up for your account in another app."
                            : "Your encryption was reset in another app.";
                    _security = changed.Security;
                    ShowSecurityScreen(notice);
                }
                break;
            case PresenceChanged changed:
                if (changed.UserId == CurrentUser.UserId)
                    Presence.ApplyReported(changed.Presence);
                foreach (var member in Members.Where(m => m.User.UserId == changed.UserId))
                    member.Presence = changed.Presence;
                break;
            case ProfileChanged:
                OnPropertyChanged(nameof(CurrentUser));
                break;
        }
    }

    private static string DescribeRemoval(string name, ChatRemoval removal)
    {
        var text = $"{removal.By.DisplayName} {(removal.IsBanned ? "banned" : "removed")} you from {name}";
        return removal.Reason is { } reason ? $"{text}: {reason}" : $"{text}.";
    }

    partial void OnSelectedConversationChanged(ConversationViewModel? oldValue, ConversationViewModel? newValue)
    {
        if (oldValue is RoomViewModel left && CanSeeChat)
            left.MarkSeenAsRead();
    }

    partial void OnSelectedConversationChanged(ConversationViewModel? value)
    {
        UpdateSeenRoom();
        if (value is ThreadViewModel thread)
        {
            _roomToOpen = null;
            thread.ClearUnread();
            if (CanSeeChat)
                _ = MarkThreadAsReadAsync(thread.Room, thread.RootEventId);
        }
        else if (value is RoomViewModel room)
        {
            if (CanSeeChat)
            {
                _roomToOpen = null;
                _ = room.OpenAsync(atFirstUnread: OpenRoomsAtFirstUnread);
            }
            else
            {
                _roomToOpen = room;
            }
        }
        else
        {
            _roomToOpen = null;
        }
        Search.OnRoomSelected(value?.Room);
        PinnedMessages.OnRoomSelected(value?.Room);
        Threads.OnRoomSelected(value?.Room);
        if (IsMemberListOpen && value?.Room != _membersRoom)
            _ = LoadMembersAsync();
        if (value == null)
            return;
        SelectedRoomGroup?.LastSelected = value;
        // Fill the view with some history if the sync delivered only a few messages.
        if (value.Timeline.MessageCount < 20 && value.HasMoreHistory && value.LoadOlderMessagesCommand.CanExecute(null))
            value.LoadOlderMessagesCommand.Execute(null);
        RequestComposerFocus();
    }

    /// <summary>Shows the conversation the user had open in the group, else its first room.</summary>
    partial void OnSelectedRoomGroupChanged(RoomGroupViewModel? value)
    {
        // The space bar clears its selection while its items change; RefreshSidebar picks a group again.
        if (value == null)
            return;
        var rooms = RoomsOf(value).ToList();
        // Before the initial sync, nothing is selected yet; a room is selected after it.
        if ((SelectedConversation == null && !_isInitialSyncDone) || (SelectedConversation != null && rooms.Contains(SelectedConversation.Room)))
        {
            RefreshSidebar();
            return;
        }
        var target = value.LastSelected is { } last && rooms.Contains(last.Room) ? last : rooms.FirstOrDefault();
        if (target != SelectedConversation)
            SelectedConversation = target;
        else
            RefreshSidebar();
    }

    private void ApplySpaces(IReadOnlyList<ChatSpaceInfo> spaces)
    {
        _allSpaces = spaces.ToList();
        _spacesById = spaces.ToDictionary(space => space.SpaceId, StringComparer.Ordinal);

        // Root spaces have no joined parent space. If spaces form a cycle without an outside parent, list them too so none disappear.
        var roots = spaces.Where(s => !s.ParentSpaces.Any(p => _spacesById.ContainsKey(p))).ToList();
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        void MarkReachable(string id)
        {
            if (!reachable.Add(id) || !_spacesById.TryGetValue(id, out var info))
                return;
            foreach (var sub in info.Subspaces)
                MarkReachable(sub);
        }
        foreach (var root in roots)
            MarkReachable(root.SpaceId);
        foreach (var space in spaces)
        {
            if (!reachable.Contains(space.SpaceId))
            {
                roots.Add(space);
                MarkReachable(space.SpaceId);
            }
        }

        var known = _spaces.ToDictionary(space => space.Id, StringComparer.Ordinal);
        _spaces = roots.Select(info =>
        {
            var space = known.GetValueOrDefault(info.SpaceId) ?? new RoomGroupViewModel(RoomGroupKind.Space, info.SpaceId, info.Name);
            space.Update(info);
            return space;
        }).ToList();
        _roomIdsInSpaces = new HashSet<string>(spaces.SelectMany(space => space.RoomIds), StringComparer.Ordinal);

        if (RoomSettings is { IsSpace: true } openSpaceSettings)
        {
            if (_spacesById.TryGetValue(openSpaceSettings.Room.RoomId, out var updatedSpace))
                openSpaceSettings.RefreshFromSpace(updatedSpace);
            else
                RoomSettings = null;
        }
        foreach (var info in spaces)
            RemovePendingInvite(info.SpaceId);

        RefreshSidebar();
        ManageRooms?.OnSpacesChanged();

        if (_spaceToBrowseOnJoin is { } targetSpaceId && _spacesById.ContainsKey(targetSpaceId))
        {
            _spaceToBrowseOnJoin = null;
            if (_roomToOpenOnJoin == targetSpaceId)
                _roomToOpenOnJoin = null;
            SelectSpaceAndBrowse(targetSpaceId);
        }
    }

    private bool ContainsRoomInSubtree(string spaceId, string roomId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        bool Walk(string currentId)
        {
            if (!visited.Add(currentId) || !_spacesById.TryGetValue(currentId, out var info))
                return false;
            if (info.RoomIds.Contains(roomId))
                return true;
            return info.Subspaces.Any(Walk);
        }
        return Walk(spaceId);
    }

    private List<RoomViewModel> RoomsInSpaceSubtree(string spaceId)
    {
        var result = new List<RoomViewModel>();
        var visitedSpaces = new HashSet<string>(StringComparer.Ordinal);
        var seenRooms = new HashSet<string>(StringComparer.Ordinal);
        void Walk(string currentId)
        {
            if (!visitedSpaces.Add(currentId) || !_spacesById.TryGetValue(currentId, out var info))
                return;
            foreach (var roomId in info.RoomIds)
            {
                if (seenRooms.Add(roomId) && _roomsById.TryGetValue(roomId, out var room))
                    result.Add(room);
            }
            foreach (var subId in info.Subspaces)
                Walk(subId);
        }
        Walk(spaceId);
        return result;
    }

    /// <summary>
    /// Favourites first. Within those and the others, direct messages and rooms without a space by latest activity, a
    /// space's rooms in the space's order (including rooms in its subspaces).
    /// </summary>
    private IEnumerable<RoomViewModel> RoomsOf(RoomGroupViewModel group) => (group.Kind switch
    {
        RoomGroupKind.DirectMessages => Rooms.Where(room => room.IsDirect),
        RoomGroupKind.Space => RoomsInSpaceSubtree(group.Id),
        _ => Rooms.Where(room => !room.IsDirect && !_roomIdsInSpaces.Contains(room.RoomId)),
    }).OrderByDescending(room => room.IsFavourite);

    /// <summary>Where a room is shown when the user opens it from outside its group. A room can be in several spaces.</summary>
    private RoomGroupViewModel GroupOf(RoomViewModel room)
    {
        if (room.IsDirect)
            return _directMessages;
        return _spaces.FirstOrDefault(space => ContainsRoomInSubtree(space.Id, room.RoomId)) ?? _roomsWithoutSpace;
    }

    private void ApplyKnockedRooms(IReadOnlyList<ChatKnockedRoom> rooms)
    {
        _knockedRooms = rooms.ToList();
        ManageRooms?.RefreshSentRequests();
    }

    internal void RefreshSidebar()
    {
        List<RoomGroupViewModel> groups = [_directMessages, .. _spaces];
        if (RoomsOf(_roomsWithoutSpace).Any())
            groups.Add(_roomsWithoutSpace);
        CollectionSync.Apply(RoomGroups, groups, pinned: SelectedRoomGroup);
        foreach (var room in Rooms)
            room.RefreshCanMarkAsRead();
        foreach (var group in groups)
        {
            var groupRooms = RoomsOf(group).ToList();
            group.HasUnread = groupRooms.Any(room => !room.IsMuted && (room.HasUnread || room.ActiveThreads.Any(thread => thread.HasUnread)));
            group.CanMarkAsRead = groupRooms.Any(room => room.CanMarkAsRead);
        }

        var selectedRoom = SelectedConversation?.Room;
        if (SelectedRoomGroup is not { } selectedGroup || !groups.Contains(selectedGroup) ||
            (selectedRoom != null && !RoomsOf(selectedGroup).Contains(selectedRoom)))
        {
            var wanted = selectedRoom != null ? GroupOf(selectedRoom)
                : groups.FirstOrDefault(g => RoomsOf(g).Any()) ?? _directMessages;
            if (wanted != SelectedRoomGroup)
            {
                // Refreshes the room list through OnSelectedRoomGroupChanged.
                SelectedRoomGroup = wanted;
                return;
            }
            selectedGroup = wanted;
        }

        var entries = new List<object>();
        if (selectedGroup.IsSpace)
        {
            var visitedSpaces = new HashSet<string>(StringComparer.Ordinal) { selectedGroup.Id };
            AppendDirectRoomsOfSpace(selectedGroup.Id, entries);
            AppendSubspacesOfSpace(selectedGroup.Id, depth: 0, visitedSpaces, entries);
        }
        else
        {
            foreach (var room in RoomsOf(selectedGroup))
                AppendRoomAndThreads(room, entries);
        }
        CollectionSync.Apply(SidebarEntries, entries, pinned: SelectedConversation);
    }

    private void AppendDirectRoomsOfSpace(string spaceId, List<object> entries)
    {
        if (!_spacesById.TryGetValue(spaceId, out var info))
            return;
        var directRooms = info.RoomIds
            .Select(id => _roomsById.GetValueOrDefault(id))
            .OfType<RoomViewModel>()
            .OrderByDescending(room => room.IsFavourite);
        foreach (var room in directRooms)
            AppendRoomAndThreads(room, entries);
    }

    private void AppendSubspacesOfSpace(string parentSpaceId, int depth, HashSet<string> visitedSpaces, List<object> entries)
    {
        if (!_spacesById.TryGetValue(parentSpaceId, out var parent))
            return;
        foreach (var subId in parent.Subspaces)
        {
            if (!visitedSpaces.Add(subId) || !_spacesById.TryGetValue(subId, out var sub))
                continue;
            var key = (parentSpaceId, subId, depth);
            if (!_subspaceHeaders.TryGetValue(key, out var header))
                _subspaceHeaders[key] = header = new SubspaceHeaderViewModel(this, subId, parentSpaceId, depth);
            header.Name = sub.Name;
            header.Permissions = sub.Permissions;
            header.CanRemoveFromParent = parent.Permissions.ManageSpaceChildren;
            header.IsCollapsed = _collapsedSubspaces.Contains(subId);
            header.HasUnread = RoomsInSpaceSubtree(subId)
                .Any(r => !r.IsMuted && (r.HasUnread || r.ActiveThreads.Any(t => t.HasUnread)));
            entries.Add(header);
            if (!header.IsCollapsed)
            {
                AppendDirectRoomsOfSpace(subId, entries);
                AppendSubspacesOfSpace(subId, depth + 1, visitedSpaces, entries);
            }
        }
    }

    private void AppendRoomAndThreads(RoomViewModel room, List<object> entries)
    {
        entries.Add(room);
        var active = room.ActiveThreads.ToList();
        var shown = active.Take(ThreadsShownPerRoom).ToList();
        if (SelectedConversation is ThreadViewModel selected && selected.Room == room && !shown.Contains(selected))
            shown.Add(selected);
        entries.AddRange(shown);
        room.MoreThreads.Threads = active.Except(shown).ToList();
        if (room.MoreThreads.Threads.Count > 0)
            entries.Add(room.MoreThreads);
    }

    [RelayCommand]
    private void DismissIssue()
    {
        if (SelectedConversation?.Room is { Issue: not null } room)
            room.Issue = null;
        else
            _generalIssue = null;
        OnPropertyChanged(nameof(Issue));
    }

    [RelayCommand]
    private void DismissServerNotice(ServerNoticeBanner? notice)
    {
        if (notice == null)
            return;
        _dismissedServerNoticeIds.Add(notice.EventId);
        OnPropertyChanged(nameof(ServerNotices));
    }

    [RelayCommand]
    private void OpenServerNoticeRoom(ServerNoticeBanner? notice)
    {
        if (notice == null || !_roomsById.TryGetValue(notice.RoomId, out var room))
            return;
        SelectedRoomGroup = GroupOf(room);
        SelectedConversation = room;
    }

    private async Task RefreshServerNoticesAsync(RoomViewModel room)
    {
        var generation = _serverNoticeLoadGenerations.GetValueOrDefault(room.RoomId) + 1;
        _serverNoticeLoadGenerations[room.RoomId] = generation;
        if (!room.IsServerNoticeRoom || room.PinnedMessageIds.Count == 0)
        {
            room.SetServerNoticeIds([]);
            if (_serverNoticesByRoom.Remove(room.RoomId))
                OnPropertyChanged(nameof(ServerNotices));
            return;
        }

        try
        {
            var notices = new List<ServerNoticeBanner>();
            var noticeIds = new List<string>();
            foreach (var eventId in room.PinnedMessageIds.Reverse())
            {
                var message = await _session.GetMessageAsync(room.RoomId, eventId, _lifetimeToken);
                if (_serverNoticeLoadGenerations.GetValueOrDefault(room.RoomId) != generation || !_roomsById.ContainsKey(room.RoomId))
                    return;
                if (message is not { Kind: ChatMessageKind.ServerNotice, IsDeleted: false })
                    continue;
                noticeIds.Add(message.EventId);
                var adminContact = string.IsNullOrWhiteSpace(message.ServerNotice?.AdminContact)
                    ? null : message.ServerNotice.AdminContact.Trim();
                notices.Add(new ServerNoticeBanner(room.RoomId, message.EventId, message.Body, adminContact));
            }
            if (_serverNoticeLoadGenerations.GetValueOrDefault(room.RoomId) != generation || !_roomsById.ContainsKey(room.RoomId))
                return;
            room.SetServerNoticeIds(noticeIds);
            if (notices.Count > 0)
                _serverNoticesByRoom[room.RoomId] = notices;
            else
                _serverNoticesByRoom.Remove(room.RoomId);
            OnPropertyChanged(nameof(ServerNotices));
            PinnedMessages.OnRoomUpdated(room);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportIssue($"Server notices could not be loaded: {ex.Message}", room);
        }
    }

    [RelayCommand]
    private void ToggleMemberList() => IsMemberListOpen = !IsMemberListOpen;

    partial void OnIsMemberListOpenChanged(bool value)
    {
        // Load again on every opening, since the list doesn't follow membership changes.
        _membersRoom = null;
        Members = [];
        if (value)
            _ = LoadMembersAsync();
    }

    private async Task ReloadMessageAsync(RoomViewModel room, string eventId)
    {
        var key = (room.RoomId, eventId);
        var generation = _messageReloadGenerations.GetValueOrDefault(key) + 1;
        _messageReloadGenerations[key] = generation;
        try
        {
            if (await _session.GetMessageAsync(room.RoomId, eventId, _lifetimeToken) is { } message &&
                _messageReloadGenerations.GetValueOrDefault(key) == generation &&
                _roomsById.ContainsKey(room.RoomId))
            {
                room.ApplyMessageUpdate(message);
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_messageReloadGenerations.GetValueOrDefault(key) == generation && _roomsById.ContainsKey(room.RoomId))
                ReportIssue($"An edited message could not be loaded: {ex.Message}", room);
        }
        finally
        {
            if (_messageReloadGenerations.GetValueOrDefault(key) == generation)
                _messageReloadGenerations.Remove(key);
        }
    }

    private async Task ReloadReactionsAsync(RoomViewModel room, string eventId)
    {
        var key = (room.RoomId, eventId);
        var generation = _reactionReloadGenerations.GetValueOrDefault(key) + 1;
        _reactionReloadGenerations[key] = generation;
        try
        {
            if (await _session.GetReactionsAsync(room.RoomId, eventId, _lifetimeToken) is { } reactions &&
                _reactionReloadGenerations.GetValueOrDefault(key) == generation &&
                _roomsById.ContainsKey(room.RoomId))
            {
                room.Timeline.Messages.SetReactions(eventId, reactions);
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_reactionReloadGenerations.GetValueOrDefault(key) == generation && _roomsById.ContainsKey(room.RoomId))
                ReportIssue($"The reactions of a message could not be loaded: {ex.Message}", room);
        }
        finally
        {
            if (_reactionReloadGenerations.GetValueOrDefault(key) == generation)
                _reactionReloadGenerations.Remove(key);
        }
    }

    private async Task LoadMembersAsync()
    {
        var generation = ++_membersLoadGeneration;
        var room = SelectedConversation?.Room;
        // A reload for the same room keeps the old list until the new one is there.
        if (room != _membersRoom)
        {
            _membersRoom = room;
            Members = [];
        }
        if (room == null)
            return;
        try
        {
            var members = await _session.GetMembersAsync(room.RoomId, _lifetimeToken);
            if (generation != _membersLoadGeneration || _membersRoom != room)
                return;
            Members = members.OrderBy(m => m.IsInvited)
                .ThenBy(m => m.User.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(m => new MemberViewModel(m, _getNow, this, room))
                .ToList();
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (generation == _membersLoadGeneration && _membersRoom == room)
                ReportIssue($"The members of this room could not be loaded: {ex.Message}", room);
        }
    }

    /// <summary>
    /// The card for a user of the open conversation: their entry in the member list when it is loaded, else one that
    /// fills in once the room's members are.
    /// </summary>
    internal MemberViewModel? GetUserCard(ChatUser user)
    {
        if (SelectedConversation?.Room is not { } room)
            return null;
        if (room == _membersRoom && Members.FirstOrDefault(m => m.User.UserId == user.UserId) is { } listed)
            return listed;
        var card = new MemberViewModel(new ChatMember(user, IsInvited: false), _getNow, this, room);
        _standaloneUserCard = new WeakReference<MemberViewModel>(card);
        _ = LoadUserCardAsync(card, room);
        return card;
    }

    /// <summary>The card for the user's own badge, without a room.</summary>
    internal MemberViewModel GetOwnCard()
        => new(new ChatMember(CurrentUser, IsInvited: false, _session.CurrentUserPresence), _getNow, this);

    /// <summary>The preview card for a referenced message. Null when hidden by a filter or there's no open conversation.</summary>
    internal ReplyCardViewModel? GetReplyCard(MessageViewModel target)
    {
        if (SelectedConversation is not { } conversation || target.IsCollapsedByFilter || target.IsHiddenCompletely)
            return null;
        return new ReplyCardViewModel(target, GetToday(), () => _ = conversation.JumpToMessageAsync(target.EventId));
    }

    private async Task LoadUserCardAsync(MemberViewModel card, RoomViewModel room)
    {
        try
        {
            var members = await _session.GetMembersAsync(room.RoomId, _lifetimeToken);
            if (members.FirstOrDefault(m => m.User.UserId == card.User.UserId) is { } member)
                card.Update(member);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The card keeps showing what the message told about the sender.
        }
    }

    [RelayCommand]
    private void OpenSettings() => _onSettingsRequested?.Invoke();

    [RelayCommand]
    private void OpenAbout() => _onAboutRequested?.Invoke();

    [RelayCommand]
    private async Task ReturnToLoginAsync()
    {
        await DisposeAsync();
        _onSessionEnded(ConnectionDetail);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        RoomSettings?.Dispose();
        RoomPreview?.Dispose();
        ManageRooms?.Dispose();
        LeaveSpace?.Dispose();
        await _lifetime.CancelAsync();
        await _session.DisposeAsync();
        Media.Dispose();
        _lifetime.Dispose();
    }

    private RoomViewModel GetOrAddRoom(ChatRoomInfo info)
    {
        if (!_roomsById.TryGetValue(info.RoomId, out var room))
        {
            room = new RoomViewModel(info, this);
            _roomsById.Add(info.RoomId, room);
            Rooms.Add(room);
            return room;
        }
        room.Update(info);
        if (room == SelectedConversation?.Room)
            OnPropertyChanged(nameof(WindowTitle));
        return room;
    }

    private void AddRoom(ChatRoomInfo info, ChatMessage? latestMessage)
    {
        var room = GetOrAddRoom(info);
        if (latestMessage != null)
            room.AddReceivedMessage(latestMessage);
        MoveToSortedPosition(room);
        RefreshSidebar();
        if (room.IsServerNoticeRoom && room.PinnedMessageIds.Count > 0)
            _ = RefreshServerNoticesAsync(room);
    }

    private void RemoveRoom(RoomViewModel room)
    {
        if (RoomSettings?.Room == room)
            RoomSettings = null;
        PinnedMessages.OnRoomRemoved(room);
        Threads.OnRoomRemoved(room);
        _serverNoticeLoadGenerations.Remove(room.RoomId);
        foreach (var key in _messageReloadGenerations.Keys.Where(k => k.RoomId == room.RoomId).ToList())
            _messageReloadGenerations.Remove(key);
        foreach (var key in _reactionReloadGenerations.Keys.Where(k => k.RoomId == room.RoomId).ToList())
            _reactionReloadGenerations.Remove(key);
        if (_serverNoticesByRoom.Remove(room.RoomId))
            OnPropertyChanged(nameof(ServerNotices));
        _roomsById.Remove(room.RoomId);
        Rooms.Remove(room);
        foreach (var key in _pendingJoinRequests.Keys.Where(k => k.RoomId == room.RoomId).ToList())
        {
            _pendingJoinRequests.Remove(key);
            if (_joinRequestQuestions.Remove(key, out var question))
                Withdraw(question);
        }
        if (SelectedConversation?.Room == room)
            SelectedConversation = (SelectedRoomGroup is { } group ? RoomsOf(group).FirstOrDefault() : null) ?? Rooms.FirstOrDefault();
        RefreshSidebar();
        ManageRooms?.RefreshMyRooms();
    }

    private void AddMessage(ChatRoomInfo info, ChatMessage message)
    {
        var room = GetOrAddRoom(info);
        if (!room.AddReceivedMessage(message))
            return;
        if (message.ThreadRootId is { } rootId && room.GetOrCreateThread(rootId) is var thread &&
            _isInitialSyncDone && message.Sender.UserId != CurrentUser.UserId)
        {
            if (thread == SelectedConversation && CanSeeChat)
                _ = MarkThreadAsReadAsync(room, rootId);
            else if (!room.ThreadUnreadCounts.ContainsKey(rootId))
                thread.CountUnread();
        }
        if (room == SelectedConversation)
            MarkSelectedRoomAsReadIfSeen();
        if (_isInitialSyncDone && message.Sender.UserId != CurrentUser.UserId)
        {
            if (!IsWindowActive && ShouldAlert(room, message))
                HasMessagesWhileAway = true;
            if (ShouldPlaySound(room, message))
                PlayNotificationSound();
        }
        MoveToSortedPosition(room);
        RefreshSidebar();
    }

    private void MoveToSortedPosition(RoomViewModel room)
    {
        var oldIndex = Rooms.IndexOf(room);
        var newIndex = Rooms.Count(r => r != room && r.LastActivity >= room.LastActivity);
        if (newIndex != oldIndex)
            Rooms.Move(oldIndex, newIndex);
    }

    private async Task RefreshTimesAsync(PeriodicTimer clock)
    {
        try
        {
            while (await clock.WaitForNextTickAsync(_lifetimeToken))
            {
                foreach (var room in Rooms)
                    room.RefreshTimes();
                Presence.CheckIdle();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>An active server notice pinned in the server notices room, shown in a banner until unpinned or dismissed.</summary>
public sealed record ServerNoticeBanner(string RoomId, string EventId, string Text, string? AdminContact, bool ShowOpenRoom = true)
{
    public bool HasAdminContact => AdminContact != null;
}
