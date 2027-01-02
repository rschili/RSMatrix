using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using EncryptionState = RSMatrix.Models.EncryptionState;
using JoinRule = RSMatrix.Models.JoinRule;
using Models = RSMatrix.Models;
using RoomChange = RSMatrix.Models.RoomChange;
using RoomNotificationMode = RSMatrix.Models.RoomNotificationMode;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ChatViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly TimeSpan VerificationCancelTimeout = TimeSpan.FromSeconds(1);
    private readonly Action<string?> _onSessionEnded;
    private readonly Action _onAlert;
    private readonly Action<Uri>? _openBrowser;
    private readonly Dictionary<string, RoomViewModel> _roomsById = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private bool _disposed;
    private Dictionary<string, ChatSpaceInfo> _spacesById = new(StringComparer.Ordinal);
    private HashSet<string> _roomIdsInSpaces = new(StringComparer.Ordinal);

    /// <param name="onSessionEnded">Called with an error message, or null when the user signed out.</param>
    public ChatViewModel(MatrixClient client, Action<string?> onSessionEnded, Func<DateTimeOffset>? getNow = null,
        AvatarCache? avatarCache = null, Action? onAlert = null, Action<Uri>? openBrowser = null,
        string? recoveryKeyFile = null, ILogger? logger = null, bool isWindowActive = true,
        IReadOnlyDictionary<string, bool>? collapsedGroups = null)
    {
        _onAlert = onAlert ?? (() => { });
        _openBrowser = openBrowser;
        Client = client;
        CollapsedGroups = collapsedGroups;
        OpenRoomsGroup = new RoomGroupViewModel(this, "open", "Open rooms");
        PendingGroup = new RoomGroupViewModel(this, "pending", "Pending");
        JoinedRoomsGroup = new RoomGroupViewModel(this, "all", "Joined rooms");
        _recoveryKeyFile = recoveryKeyFile;
        _logger = logger;
        ServerName = Client.CurrentUser.UserId.Domain.ToString();
        _onSessionEnded = onSessionEnded;
        GetNow = getNow ?? (() => DateTimeOffset.Now);
        _lifetimeToken = _lifetime.Token;
        Media = new MediaLoader(Client, avatarCache);
        Presence = new OwnPresenceViewModel(Client, GetNow, message => ReportIssue(message),
            message => ShowIssueBanner(message, null), _lifetimeToken);
        Presence.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OwnPresenceViewModel.IsUnavailable))
                OnPropertyChanged(nameof(ShowPresence));
        };
        MainPane = new ConversationPaneViewModel(this) { IsWindowActive = isWindowActive };
        RefreshKnockedRooms();
        _security = client.EncryptionState;
        KeyBackupState = client.KeyBackupState;
        ShowSecurityScreen(null);
    }

    private EncryptionState _security;
    private EncryptionState? _pendingSecurity;
    private readonly string? _recoveryKeyFile;
    private readonly ILogger? _logger;

    internal async Task KeepRecoveryKeyAsync(string key)
    {
        if (_recoveryKeyFile == null)
            return;
        try
        {
            await File.WriteAllTextAsync(_recoveryKeyFile, key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportIssue($"Couldn't save the recovery key file: {ex.Message}");
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeyBackupWarning), nameof(ShowKeyBackupWarning))]
    public partial Models.KeyBackupState KeyBackupState { get; private set; }

    public bool HasKeyBackupWarning => KeyBackupState == Models.KeyBackupState.Mismatched;
    public bool ShowKeyBackupWarning => HasKeyBackupWarning && SecurityScreen == null;

    internal void RefreshKeyBackupState()
    {
        KeyBackupState = Client.KeyBackupState;
        AccountSettings?.Devices.RefreshKeyBackupState();
    }

    /// <summary>Pending setup for this device, including any unacknowledged recovery key.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecurityReminder), nameof(ShowAccountWarning), nameof(ShowKeyBackupWarning))]
    public partial DeviceSecurityViewModel? SecurityScreen { get; private set; }

    public bool ShowAccountWarning => !IsOnline || SecurityReminder != null;

    public string? SecurityReminder => SecurityScreen != null ? "Encryption needs attention"
        : DeviceVerificationRequest != null ? "Device verification requested"
        : IncomingUserVerification != null ? "User verification requested" : null;

    partial void OnSecurityScreenChanged(DeviceSecurityViewModel? value)
    {
        if (value == null)
            Dialogs.ShowNext();
        else
            CloseDetachedPanes();
        OnChatVisibilityChanged();
        RestoreConversation();
    }

    internal bool CanOpenBrowser => _openBrowser != null;

    internal void OpenBrowser(Uri url) => _openBrowser?.Invoke(url);

    private void ShowSecurityScreen(string? notice)
    {
        SecurityScreen?.CancelReset();
        _ = SecurityScreen?.StopEmojiVerificationAsync();
        if (_security is EncryptionState.Operational or EncryptionState.NoStore)
        {
            SecurityScreen = null;
            return;
        }
        DeviceSecurityViewModel? screen = null;
        screen = new DeviceSecurityViewModel(this, _security, notice, () =>
        {
            if (SecurityScreen != screen)
                return;
            _security = EncryptionState.Operational;
            RefreshKeyBackupState();
            ApplyPendingSecurityChange();
            if (SecurityScreen == screen)
                SecurityScreen = null;
        });
        SecurityScreen = screen;
    }

    internal void ApplyPendingSecurityChange()
    {
        if (_pendingSecurity is not { } state)
            return;
        _pendingSecurity = null;
        UpdateSecurityScreen(state);
    }

    internal async Task SignOutAsync()
    {
        await Client.LogoutAsync(_lifetimeToken);
        await DisposeAsync();
        _onSessionEnded(null);
    }

    public ChatUser CurrentUser => ChatUser.From(Client.CurrentUser);

    /// <summary>The current user's presence and status text.</summary>
    public OwnPresenceViewModel Presence { get; }

    internal MatrixClient Client { get; }

    /// <summary>Canceled when the chat closes.</summary>
    internal CancellationToken Lifetime => _lifetimeToken;

    internal Func<DateTimeOffset> GetNow { get; }

    internal DateOnly GetToday() => DateOnly.FromDateTime(GetNow().LocalDateTime);

    public ConversationPaneViewModel MainPane { get; }

    private IEnumerable<ConversationPaneViewModel> DisplayedPanes => _openRooms.Select(room => room.Pane).OfType<ConversationPaneViewModel>();

    private void OnChatVisibilityChanged()
    {
        MainPane.OnChatVisibilityChanged();
        foreach (var pane in DisplayedPanes)
            if (pane != MainPane)
                pane.OnChatVisibilityChanged();
    }

    public RecentReactions RecentReactions { get; } = new();

    internal void ReportIssue(string message, RoomViewModel? room = null)
    {
        var bannerVisible = room != null
            ? room.Pane != null
            : DisplayedPanes.Any() || !Dialogs.HasMultipleAccounts && !NavigationState.SeparateChatWindows;
        if (bannerVisible)
            ShowIssueBanner(message, room);
        else
            AskIncoming(new QuestionViewModel(room?.Name ?? CurrentUser.DisplayName, message, [QuestionChoice.Cancel("Close")]));
    }

    // Sync can report the same issue for many messages. Keep it on the affected room.
    private void ShowIssueBanner(string message, RoomViewModel? room)
    {
        if (room != null)
            room.Issue = message;
        else
            GeneralIssue = message;
        RefreshBanners();
    }

    public string ServerName { get; }

    public MediaLoader Media { get; }

    public ObservableCollection<RoomViewModel> Rooms { get; } = [];

    [ObservableProperty]
    public partial bool IsInitialSyncDone { get; private set; }

    /// <summary>Reopen the last selected room after the first sync if it is still joined.</summary>
    public string? RoomIdToOpenAtStart { get; init; }

    private bool _restoredConversations;

    private void RestoreConversation()
    {
        if (_restoredConversations || !IsInitialSyncDone || SecurityScreen != null)
            return;
        _restoredConversations = true;
        if (NavigationState.SeparateChatWindows)
            OpenFavouriteWindows();
        else if (!NavigationState.HasNavigated && RoomIdToOpenAtStart is { } roomId)
            SelectedConversation = FindRoom(roomId);
    }

    internal void OpenFavouriteWindows()
    {
        if (!IsInitialSyncDone || SecurityScreen != null)
            return;
        foreach (var room in _openRooms.Where(room => room.IsFavourite))
            NavigationState.Detach(room, activate: false);
    }

    public string WindowTitle => SelectedConversation?.Room.Name is { Length: > 0 } roomName ? roomName
        : string.IsNullOrEmpty(ServerName) ? MainWindowViewModel.DefaultWindowTitle : ServerName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionText), nameof(IsOnline), nameof(IsStopped), nameof(ShowAccountWarning), nameof(ShowPresence))]
    public partial ConnectionState ConnectionState { get; private set; } = ConnectionState.Connecting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionText))]
    public partial string? ConnectionDetail { get; private set; }

    public bool IsOnline => ConnectionState == ConnectionState.Online;

    public bool ShowPresence => IsOnline && !Presence.IsUnavailable;

    public bool IsStopped => ConnectionState == ConnectionState.Stopped;

    public string ConnectionText => ConnectionState switch
    {
        ConnectionState.Connecting => "Connecting…",
        ConnectionState.Online => "Connected",
        ConnectionState.Reconnecting => "Reconnecting…",
        ConnectionState.Locked => "Account locked",
        _ => ConnectionDetail == null ? "Disconnected" : $"Disconnected: {ConnectionDetail}",
    };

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
    private bool ShouldAlert(RoomViewModel room, Models.Message message)
    {
        if (room.Pane is { CanSeeChat: true } pane && pane.SelectedConversation?.ThreadRootId == message.ThreadRoot?.Id)
            return false;
        var settings = Client.NotificationSettings;
        if (!settings.Enabled)
            return false;
        if (IsMutedOrFiltered(message))
            return false;
        if (MessageDocument.DisplayKind(message) == Models.MessageKind.Notice && !settings.BotMessagesNotify)
            return false;
        var mentionsCurrentUser = message.Mentions.Any(user => user.User.UserId == Client.CurrentUser.UserId);
        return room.NotificationMode switch
        {
            RoomNotificationMode.Mute => false,
            RoomNotificationMode.AllMessages => true,
            RoomNotificationMode.MentionsOnly => mentionsCurrentUser,
            // The server's defaults ask for a sound in direct chats and for mentions, not for other messages.
            _ => mentionsCurrentUser || (room.Model.IsDirect && room.DefaultNotificationMode == RoomNotificationMode.AllMessages),
        };
    }

    private bool IsMutedOrFiltered(Models.Message message)
    {
        var senderId = message.Sender.User.UserId;
        return Client.NotificationSettings.MutedUsers.Contains(senderId)
            || !message.IsDeleted && MessageFilters.Matches(MessageDocument.DisplayBody(message), senderId.Full);
    }

    internal async Task SetNotificationModeAsync(RoomViewModel room, RoomNotificationMode mode)
    {
        try
        {
            await room.Model.SetNotificationModeAsync(mode, _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Changing the notifications of {room.Name} failed: {ex.Message}", room);
        }
    }

    internal async Task MarkAsReadAsync(RoomViewModel room, string? threadRootId = null)
    {
        try
        {
            if (threadRootId == null)
                await room.Model.MarkAsReadAsync(_lifetimeToken);
            else
                await room.Model.MarkThreadAsReadAsync(threadRootId, _lifetimeToken);
        }
        catch (Exception)
        {
            // The next message or the next time the user looks at the room tries again.
        }
    }

    internal async Task MarkRoomsAsReadAsync(IEnumerable<RoomViewModel> rooms)
    {
        var targets = rooms.Select(room => (Room: room, Threads: room.ClearThreadsUnread())).ToList();
        RefreshSidebar();
        foreach (var (room, threads) in targets)
        {
            await MarkAsReadAsync(room);
            foreach (var rootId in threads)
                await MarkAsReadAsync(room, rootId);
        }
    }

    internal static string? FormatTyping(IReadOnlyList<ChatUser> users) => users.Count switch
    {
        0 => null,
        1 => $"{users[0].DisplayName} is typing",
        2 => $"{users[0].DisplayName} and {users[1].DisplayName} are typing",
        3 => $"{users[0].DisplayName}, {users[1].DisplayName} and {users[2].DisplayName} are typing",
        _ => "Several people are typing",
    };

    internal void OnProfileSaved()
    {
        OnPropertyChanged(nameof(CurrentUser));
        RefreshDirectProfiles(Client.CurrentUser);
    }

    private readonly HashSet<Models.MatrixId> _requestedProfiles = [];

    internal async Task LoadDirectProfileAsync(RoomViewModel room)
    {
        if (room.Pane?.CanSeeChat != true || room.DirectPartner is not { } partner)
            return;
        var id = partner.MatrixId;
        if (!string.IsNullOrWhiteSpace(Client.GetKnownUser(id)?.ProfileName) || !_requestedProfiles.Add(id))
            return;
        try
        {
            if (await Client.GetUserAsync(id, Lifetime) is { } user && !Lifetime.IsCancellationRequested)
                RefreshDirectProfiles(user);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _requestedProfiles.Remove(id);
            _logger?.LogDebug(ex, "Could not load a direct chat profile.");
        }
    }

    private void RefreshDirectProfiles(Models.User user)
    {
        foreach (var room in _roomsById.Values)
        {
            if (room.DirectPartner == null || user != Client.CurrentUser && room.DirectPartner.UserId != user.UserId.Full)
                continue;
            if (user == Client.CurrentUser)
                room.RefreshSenders();
            else
            {
                var previous = room.DirectPartner;
                room.RefreshMembers();
                if (room.DirectPartner == previous)
                    continue;
            }
            room.Pane?.RefreshMemberList();
        }
    }

    internal RoomViewModel? FindRoom(string roomId) => _roomsById.GetValueOrDefault(roomId);
    internal ChatSpaceInfo? FindSpace(string spaceId) => _spacesById.GetValueOrDefault(spaceId);
    internal IReadOnlyList<ChatSpaceInfo> AllSpaces { get; private set; } = [];
    internal IReadOnlyList<ChatSpaceInfo> RootSpaces { get; private set; } = [];

    internal IReadOnlyList<string> GetRestrictionSpaceIdsForRoom(string roomId)
    {
        // Prefer root spaces containing this room (directly or through a subspace) so all space members can join.
        var roots = new List<string>();
        foreach (var root in _rootGroups)
        {
            if (root.SubtreeRoomIds.Contains(roomId))
                roots.Add(root.SpaceId!);
        }
        if (roots.Count > 0)
            return roots;
        return AllSpaces.Where(s => s.RoomIds.Contains(roomId)).Select(s => s.SpaceId).ToList();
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

    internal void AskToInviteToSpace(string spaceId)
    {
        if (_spacesById.TryGetValue(spaceId, out var space))
            AskToInvite(space.Space, null);
    }

    internal void AskToRemoveFromSpace(string spaceId, string childId, string childName, bool isSubspace)
    {
        if (!_spacesById.TryGetValue(spaceId, out var space))
            return;
        var kind = isSubspace ? "subspace" : "room";
        Ask(new QuestionViewModel($"Remove {childName} from {space.Name}?",
            $"The {kind} stays on the server; it just won't be listed in {space.Name} anymore.",
            [QuestionChoice.Cancel(), new("Remove", () => RemoveChildFromSpaceAsync(space.Space, childId, childName), IsAccent: true)]));
    }

    private async Task RemoveChildFromSpaceAsync(Models.Room space, string childId, string childName)
    {
        try
        {
            await space.RemoveChildAsync(Models.RoomId.Parse(childId), _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Removing {childName} failed: {ex.Message}");
        }
    }

    private readonly List<PendingRoomViewModel> _pendingInvites = [];
    private IReadOnlyList<PendingRoomViewModel> _sentRequests = [];
    // Open invite questions by room ID. One answered here or in another app goes away when handled or joined.
    private readonly Dictionary<string, QuestionViewModel> _inviteQuestions = new(StringComparer.Ordinal);
    // Pending incoming join requests by (roomId, userId), also kept when the user clicks "Later".
    private readonly Dictionary<(string RoomId, string UserId), Models.JoinRequest> _pendingJoinRequests = new();
    // Open join request questions by (roomId, userId).
    private readonly Dictionary<(string RoomId, string UserId), QuestionViewModel> _joinRequestQuestions = new();
    // The SDK may finish a join before Desktop receives the room or space.
    private string? _roomToOpenOnJoin;

    public int PendingInviteCount => _pendingInvites.Count;
    public bool HasPendingInvites => PendingInviteCount > 0;

    internal IReadOnlyList<Models.JoinRequest> GetPendingJoinRequests(string roomId)
        => _pendingJoinRequests.Values.Where(r => r.Room.RoomId.Full == roomId).ToList();

    private void NotifyPendingInvitesChanged()
    {
        OnPropertyChanged(nameof(PendingInviteCount));
        OnPropertyChanged(nameof(HasPendingInvites));
        RefreshSidebar();
    }

    private void RemovePendingInvite(string roomId)
    {
        var removed = _pendingInvites.RemoveAll(i => i.RoomId.Full == roomId) > 0;
        if (_inviteQuestions.Remove(roomId, out var question))
            Withdraw(question);
        if (removed)
            NotifyPendingInvitesChanged();
    }

    private void AskAboutInvite(Models.RoomInvite invite)
    {
        var roomId = invite.RoomId.Full;
        if (_roomsById.ContainsKey(roomId) || _spacesById.ContainsKey(roomId))
            return;
        var existingIndex = _pendingInvites.FindIndex(i => i.RoomId == invite.RoomId);
        var row = new PendingRoomViewModel(this, invite);
        if (existingIndex >= 0)
            _pendingInvites[existingIndex] = row;
        else
            _pendingInvites.Add(row);
        NotifyPendingInvitesChanged();

        if (ShowInvite(row))
            NotifyRequest(invite.From);
    }

    internal bool ShowInvite(PendingRoomViewModel row)
    {
        var roomId = row.RoomId.Full;
        if (_inviteQuestions.ContainsKey(roomId))
            return false;
        var question = new QuestionViewModel(row.Title, "", [
            new("Later", () => AnswerInviteAsync(roomId, null)),
            new("Decline", () => AnswerInviteAsync(roomId, accept: false)),
            new("Accept", () => AnswerInviteAsync(roomId, accept: true), IsAccent: true),
        ]) { PendingRoom = row };
        _inviteQuestions[roomId] = question;
        AskIncoming(question);
        return true;
    }

    private void NotifyRequest(Models.RoomUser from)
    {
        if (IsInitialSyncDone && Client.NotificationSettings.Enabled && !Client.NotificationSettings.MutedUsers.Contains(from.User.UserId))
            _onAlert();
    }

    private async Task AnswerInviteAsync(string roomId, bool? accept)
    {
        if (_inviteQuestions.Remove(roomId, out var question))
            Withdraw(question);
        if (accept == null || _pendingInvites.Find(i => i.RoomId.Full == roomId) is not { Invite: { } invite, IsBusy: false } row)
            return;
        row.IsBusy = true;
        try
        {
            if (accept.Value)
                await invite.AcceptAsync(_lifetimeToken);
            else
                await invite.DeclineAsync(cancellationToken: _lifetimeToken);
            RemovePendingInvite(roomId);
            if (accept.Value)
                OpenWhenJoined(roomId);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_CANNOT_LEAVE_SERVER_NOTICE_ROOM")
        {
            ReportIssue("You can't decline the invite to the server notices room.");
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportIssue(accept.Value ? $"Joining {invite.DisplayName} failed: {ex.Message}" : $"Declining the invite failed: {ex.Message}");
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    private void OnRoomJoined(string roomId)
    {
        RemovePendingInvite(roomId);
        if (_roomToOpenOnJoin == roomId)
            OpenWhenJoined(roomId);
        JoinRooms?.OnMembershipChanged();
        AddToSpace?.Refresh();
        RoomPreview?.RefreshAccess();
    }

    private void AskAboutJoinRequest(Models.JoinRequest request)
    {
        var key = (RoomId: request.Room.RoomId.Full, UserId: request.From.User.UserId.Full);
        _pendingJoinRequests[key] = request;
        if (_roomsById.TryGetValue(key.RoomId, out var room))
        {
            var tracked = GetPendingJoinRequests(key.RoomId);
            var count = Math.Max(room.PendingJoinRequestCount, tracked.Count);
            room.SetPendingJoinRequests(count, tracked.Count == 1 ? tracked[0].From.DisplayName : null);
        }
        if (RoomSettings?.Room.Model == request.Room)
            _ = RoomSettings.RefreshJoinRequestsAsync();

        if (_joinRequestQuestions.ContainsKey(key))
            return;
        var question = new QuestionViewModel($"{request.From.DisplayName} asks to join {request.Room.DisplayName}",
            $"Sent by {key.UserId}", [
                new("Later", () => AnswerJoinRequestAsync(request, null)),
                new("Decline", () => AnswerJoinRequestAsync(request, accept: false)),
                new("Accept", () => AnswerJoinRequestAsync(request, accept: true), IsAccent: true),
            ], quote: request.Reason);
        _joinRequestQuestions[key] = question;
        AskIncoming(question);
        NotifyRequest(request.From);
    }

    private async Task AnswerJoinRequestAsync(Models.JoinRequest request, bool? accept)
    {
        _joinRequestQuestions.Remove((request.Room.RoomId.Full, request.From.User.UserId.Full));
        if (accept == null)
            return;
        try
        {
            await HandleJoinRequestAsync(request, accept.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue(accept == true
                ? $"Accepting {request.From.DisplayName}'s request failed: {ex.Message}"
                : $"Declining {request.From.DisplayName}'s request failed: {ex.Message}");
        }
    }

    internal async Task HandleJoinRequestAsync(Models.JoinRequest request, bool accept)
    {
        var roomId = request.Room.RoomId.Full;
        var userId = request.From.User.UserId.Full;
        try
        {
            if (accept)
                await request.AcceptAsync(_lifetimeToken);
            else
                await request.DeclineAsync(cancellationToken: _lifetimeToken);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_INVITE_BLOCKED")
        {
            throw new InvalidOperationException($"{userId} doesn't accept invites.", ex);
        }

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

    internal void CloseJoinRooms() => JoinRooms?.CloseCommand.Execute(null);

    internal RoomAccess GetRoomAccess(Models.RoomPreview preview, bool? pendingKnock = null)
    {
        if (preview.Membership == Models.Membership.Join || Joined(preview.RoomId))
            return RoomAccess.Open;
        if ((pendingKnock ?? preview.Membership == Models.Membership.Knock) || _sentRequests.Any(request => request.RoomId == preview.RoomId))
            return RoomAccess.Withdraw;
        return preview.JoinRule switch
        {
            JoinRule.Public => RoomAccess.Join,
            JoinRule.Restricted or JoinRule.KnockRestricted when preview.AllowedRoomIds.Any(Joined) => RoomAccess.Join,
            JoinRule.Knock or JoinRule.KnockRestricted => RoomAccess.Knock,
            _ => RoomAccess.InviteOnly,
        };

        bool Joined(Models.MatrixId id) => _roomsById.ContainsKey(id.Full) || _spacesById.ContainsKey(id.Full);
    }

    /// <summary>Opens the room once joined. For a space, opens the room browser.</summary>
    internal void OpenWhenJoined(string roomId)
    {
        _roomToOpenOnJoin = null;
        if (_roomsById.TryGetValue(roomId, out var room))
            NavigationState.Open(room);
        else if (_spacesById.ContainsKey(roomId))
            OpenJoinRooms();
        else
            _roomToOpenOnJoin = roomId;
    }

    internal bool TryOpenJoinedRoom(Models.MatrixId target)
    {
        var room = target.Kind == Models.IdKind.Room ? FindRoom(target.Full)
            : Rooms.FirstOrDefault(r => r.Model.CanonicalAlias == target || r.Model.AltAliases?.Contains(target) == true);
        if (room == null)
            return false;
        NavigationState.Open(room);
        return true;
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
            var room = await Client.GetOrCreateDirectRoomAsync(ChatUser.ToUserId(userId), Lifetime);
            OpenWhenJoined(room.RoomId.Full);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_INVITE_BLOCKED")
        {
            ReportIssue($"{userId} doesn't accept invites.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Starting a chat with {userId} failed: {ex.Message}");
        }
    }

    /// <summary>Opens the room a clicked link points at, or shows its preview to join or knock. False when it isn't a link to a room.</summary>
    internal bool OpenRoomLink(string link)
    {
        if (!Models.RoomLink.TryParse(link, out var roomLink))
            return false;
        if (!TryOpenJoinedRoom(roomLink!.RoomIdOrAlias))
            OpenRoomPreview(link);
        return true;
    }

    internal async Task JoinReplacementRoomAsync(RoomViewModel room)
    {
        try
        {
            var replacement = await room.Model.JoinReplacementRoomAsync(_lifetimeToken);
            OpenWhenJoined(replacement.RoomId.Full);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_FORBIDDEN")
        {
            ReportIssue("Joining the new room failed: The new room needs an invite. Ask someone who is in it to invite you.", room);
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
        var warning = room.JoinRule == JoinRule.Public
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
            await room.Model.EnableEncryptionAsync(_lifetimeToken);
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
            await room.Model.LeaveAsync(_lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Leaving {room.Name} failed: {LeaveError(ex)}");
        }
    }

    internal static string LeaveError(Exception ex)
        => ex is MatrixResponseException { ErrorCode: "M_CANNOT_LEAVE_SERVER_NOTICE_ROOM" }
            ? "You can't leave the server notices room."
            : ex.Message;

    internal void AskToInvite(RoomViewModel room) => AskToInvite(room.Model, room);

    private void AskToInvite(Models.Room model, RoomViewModel? room)
    {
        if (!model.Permissions.Invite)
            return;
        QuestionViewModel? question = null;
        question = new QuestionViewModel($"Invite to {model.DisplayName}", "Enter their Matrix ID.",
            [QuestionChoice.Cancel(), new("Invite", InviteAsync, IsAccent: true)],
            inputPlaceholder: "@alice:example.org");
        Ask(question);

        async Task InviteAsync()
        {
            var userId = question!.InputText.Trim();
            if (userId.Length == 0)
                return;
            try
            {
                await model.InviteAsync(ChatUser.ToUserId(userId), cancellationToken: _lifetimeToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var reason = ex is MatrixResponseException { ErrorCode: "M_INVITE_BLOCKED" } ? $"{userId} doesn't accept invites." : ex.Message;
                ReportIssue($"Inviting {userId} failed: {reason}", room);
            }
        }
    }

    [ObservableProperty]
    public partial Dictionary<string, string> UserColors { get; internal set; } = [];

    internal void SetUserColor(string userId, string? color)
    {
        var updated = new Dictionary<string, string>(UserColors);
        if (color == null)
            updated.Remove(userId);
        else
            updated[userId] = color;
        UserColors = updated;
    }

    partial void OnUserColorsChanged(Dictionary<string, string> oldValue, Dictionary<string, string> newValue)
    {
        bool HasOverrideChanged(string id) => oldValue.ContainsKey(id) != newValue.ContainsKey(id);
        foreach (var member in DisplayedPanes.SelectMany(pane => pane.AllMembers))
            if (HasOverrideChanged(member.User.UserId))
                member.RefreshColor();
        foreach (var room in Rooms)
            if (room.DirectPartnerUserId is { } id && HasOverrideChanged(id))
                room.RefreshDirectPartnerColor();
    }

    internal async Task SetMutedAsync(ChatUser user, bool mute, Action<string> reportError)
    {
        try
        {
            if (mute)
                await Client.NotificationSettings.MuteUserAsync(user.MatrixId, _lifetimeToken);
            else
                await Client.NotificationSettings.UnmuteUserAsync(user.MatrixId, _lifetimeToken);
            OnNotificationSettingsChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reportError(mute ? $"Muting {user.DisplayName} failed: {ex.Message}" : $"Unmuting {user.DisplayName} failed: {ex.Message}");
        }
    }

    private void OnNotificationSettingsChanged()
    {
        foreach (var room in Rooms)
            room.RefreshNotificationMode();
        RefreshSidebarUnread();
        foreach (var pane in DisplayedPanes)
            pane.RefreshMemberList();
        AccountSettings?.RefreshNotifications();
    }

    internal void AskToIgnore(ChatUser user)
        => Ask(new QuestionViewModel($"Ignore {user.DisplayName}?",
            "You won't see their messages, reactions or invites in any room. You can stop ignoring them in Account settings.",
            [QuestionChoice.Cancel(), new("Ignore", () => SetIgnoredAsync(user, ignore: true, error => ReportIssue(error)), IsAccent: true)], quote: user.UserId));

    internal async Task SetIgnoredAsync(ChatUser user, bool ignore, Action<string> reportError)
    {
        try
        {
            if (ignore)
                await Client.IgnoreUserAsync(user.MatrixId, _lifetimeToken);
            else
                await Client.UnignoreUserAsync(user.MatrixId, _lifetimeToken);
            OnIgnoredUsersChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reportError(ignore ? $"Ignoring {user.DisplayName} failed: {ex.Message}" : $"Couldn't stop ignoring {user.DisplayName}: {ex.Message}");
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
        foreach (var pane in DisplayedPanes)
            pane.RefreshMemberList();
        AccountSettings?.RefreshIgnoredUsers();
    }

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
            await room.Model.KickAsync(user.MatrixId, NullIfBlank(reason), _lifetimeToken);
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
            await room.Model.BanAsync(user.MatrixId, NullIfBlank(reason), _lifetimeToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Banning {user.DisplayName} failed: {ex.Message}", room);
        }
    }

    private static string? NullIfBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    internal void AskToDelete(ConversationViewModel conversation, MessageViewModel message)
        => (conversation.Room.Pane?.Dialogs ?? Dialogs).Ask(this, new QuestionViewModel(message.IsOwn ? "Delete message?" : $"Delete {message.Sender.DisplayName}'s message?",
            "Others will see that a message was deleted here.",
            [QuestionChoice.Cancel(), new("Delete", () => conversation.DeleteAsync(message), IsAccent: true)],
            quote: message.PreviewText), incoming: false);

    [RelayCommand]
    private void AskToSignOut()
    {
        var text = "Signing out removes this device from your account.";
        if (!Client.ManagesAccountInBrowser)
            text += " You'll need your password to sign in again.";
        var question = new QuestionViewModel($"Sign out {CurrentUser.UserId}?", text,
            [QuestionChoice.Cancel(), new("Sign out", SignOutFromMenuAsync, IsAccent: true)]);
        Ask(question);
        _ = WarnIfLastVerifiedDeviceAsync(question);
    }

    private async Task WarnIfLastVerifiedDeviceAsync(QuestionViewModel question)
    {
        if (_security is not (EncryptionState.Operational or EncryptionState.NoStore))
            return;
        try
        {
            var devices = await Client.GetDevicesAsync(_lifetimeToken);
            if (Question == question && IsLastVerifiedDevice(devices))
                question.Warning = "You'll need your recovery key to read encrypted chats after signing in again.";
        }
        catch (Exception)
        {
        }
    }

    internal static bool IsLastVerifiedDevice(IReadOnlyList<Models.Device> devices)
        => devices.Any(d => d.IsCurrent && d.IsVerified) && !devices.Any(d => !d.IsCurrent && d.IsVerified);

    private async Task SignOutFromMenuAsync()
    {
        try
        {
            await SignOutAsync();
        }
        catch (Exception ex)
        {
            Ask(new QuestionViewModel($"Couldn't sign out {CurrentUser.UserId}", ex.Message, [QuestionChoice.Cancel("Close")]));
        }
    }

    internal string? GeneralIssue { get; private set; }
    private readonly Dictionary<string, List<ServerNoticeBanner>> _serverNoticesByRoom = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dismissedServerNoticeIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _serverNoticeLoadGenerations = new(StringComparer.Ordinal);

    private void RefreshBanners()
    {
        MainPane.RefreshBanners();
        foreach (var pane in DisplayedPanes)
            if (pane.IsDetached)
                pane.RefreshBanners();
    }

    internal IReadOnlyList<ServerNoticeBanner> GetServerNotices(RoomViewModel? room)
        => _serverNoticesByRoom.Values
            .SelectMany(list => list)
            .Where(notice => !_dismissedServerNoticeIds.Contains(notice.EventId))
            .Select(notice => notice with { ShowOpenRoom = room?.RoomId != notice.RoomId })
            .ToList();

    internal ChatUserEncryption? GetUserEncryption(ChatUser user)
        => Client.GetKnownUser(user.MatrixId) is { } known ? ChatUserEncryption.From(known) : null;

    private async Task AcceptUserEncryptionChangeAsync(ChatUser user)
    {
        try
        {
            if (Client.GetKnownUser(user.MatrixId) is not { } known)
                return;
            await known.AcceptEncryptionChangeAsync(Lifetime);
            ApplyUserEncryption(known);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportIssue($"Accepting new encryption keys failed: {ex.Message}");
        }
    }

    internal void AskToReviewEncryptionNotice(ChatUser user, Models.UserEncryptionNotice? notice, RoomViewModel? continueRoom = null)
    {
        notice ??= GetUserEncryption(user)?.Notice;
        if (notice == null)
            return;

        var title = notice.Kind == Models.UserEncryptionNoticeKind.VerifiedIdentityChanged
            ? $"{user.DisplayName}'s verified keys changed"
            : $"{user.DisplayName}'s encryption keys changed";
        var body = notice.Kind == Models.UserEncryptionNoticeKind.VerifiedIdentityChanged
            ? $"{notice.Message}\n\nAccepting clears this warning and marks {user.DisplayName} as unverified on this device. You can verify them again afterwards."
            : $"{notice.Message}\n\nAccepting marks {user.DisplayName}'s new keys as expected on this device.";
        List<QuestionChoice> choices = [QuestionChoice.Cancel()];
        if (notice.Kind == Models.UserEncryptionNoticeKind.IdentityChanged && user.UserId != CurrentUser.UserId)
        {
            choices.Add(new QuestionChoice("Verify", () =>
            {
                StartUserVerification(user);
                return Task.CompletedTask;
            }));
        }
        choices.Add(new QuestionChoice("Accept new keys", async () =>
        {
            await AcceptUserEncryptionChangeAsync(user);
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
        AskToReviewEncryptionNotice(next, null, continueRoom: room);
    }

    private void ApplyUserEncryption(Models.User user)
    {
        var userId = user.UserId.Full;
        var encryption = ChatUserEncryption.From(user);
        foreach (var pane in DisplayedPanes)
            pane.ApplyUserEncryption(userId, encryption);
        foreach (var room in _roomsById.Values)
        {
            if (room.IsEncrypted && room.Model.Users.ContainsKey(user.UserId))
                room.RefreshMembers();
            room.Timeline.Messages.ApplyUserEncryption(userId, encryption);
            if (room.DirectPartner?.UserId == userId)
                room.RefreshDirectPartnerVerification();
        }
    }

    private static string DescribeRemoval(string name, Models.RoomRemoval removal)
    {
        var text = $"{removal.RemovedBy.DisplayName} {(removal.IsBanned ? "banned" : "removed")} you from {name}";
        return removal.Reason is { } reason ? $"{text}: {reason}" : $"{text}.";
    }

    internal void ApplySpaces(IReadOnlyList<ChatSpaceInfo> spaces)
    {
        AllSpaces = spaces;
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

        RootSpaces = roots;
        UpdateSpaceGroups();
        _roomIdsInSpaces = new HashSet<string>(spaces.SelectMany(space => space.RoomIds), StringComparer.Ordinal);

        if (RoomSettings is { IsSpace: true } openSpaceSettings)
        {
            if (_spacesById.ContainsKey(openSpaceSettings.Room.RoomId))
                openSpaceSettings.Room.Refresh();
            else
                openSpaceSettings.CloseCommand.Execute(null);
        }
        foreach (var info in spaces)
            RemovePendingInvite(info.SpaceId);

        RefreshSidebar();
        JoinRooms?.OnSpacesChanged();
        AddToSpace?.Refresh();
        RoomPreview?.RefreshAccess();

        if (_roomToOpenOnJoin is { } id && _spacesById.ContainsKey(id))
            OpenWhenJoined(id);
    }

    internal async Task WithdrawKnockAsync(Models.MatrixId roomId, CancellationToken cancellationToken)
    {
        if (Client.KnockedRooms.FirstOrDefault(k => k.RoomId == roomId) is { } knock)
            await knock.WithdrawAsync(cancellationToken);
        RefreshKnockedRooms();
    }

    internal void RefreshKnockedRooms()
    {
        _sentRequests = Client.KnockedRooms.Select(request => new PendingRoomViewModel(this, request)).ToList();
        if (Question is { PendingRoom: { IsInvite: false } pending } question && !_sentRequests.Any(row => row.RoomId == pending.RoomId))
            Withdraw(question);
        RefreshSidebar();
        JoinRooms?.RefreshSentRequests();
        RoomPreview?.RefreshAccess(knocksChanged: true);
    }

    internal void DismissIssue(RoomViewModel? room)
    {
        if (room?.Issue != null)
            room.Issue = null;
        else
            GeneralIssue = null;
        RefreshBanners();
    }

    [RelayCommand]
    private void DismissServerNotice(ServerNoticeBanner? notice)
    {
        if (notice == null)
            return;
        _dismissedServerNoticeIds.Add(notice.EventId);
        RefreshBanners();
    }

    [RelayCommand]
    private void OpenServerNoticeRoom(ServerNoticeBanner? notice)
    {
        if (notice == null || !_roomsById.TryGetValue(notice.RoomId, out var room))
            return;
        NavigationState.Open(room);
    }

    private async Task RefreshServerNoticesAsync(RoomViewModel room)
    {
        var generation = _serverNoticeLoadGenerations.GetValueOrDefault(room.RoomId) + 1;
        _serverNoticeLoadGenerations[room.RoomId] = generation;
        if (!room.IsServerNoticeRoom || room.PinnedMessageIds.Count == 0)
        {
            room.SetServerNoticeIds([]);
            if (_serverNoticesByRoom.Remove(room.RoomId))
                RefreshBanners();
            return;
        }

        try
        {
            var notices = new List<ServerNoticeBanner>();
            var noticeIds = new List<string>();
            foreach (var eventId in room.PinnedMessageIds.Reverse())
            {
                var message = await room.Model.GetMessageAsync(eventId, _lifetimeToken);
                if (_serverNoticeLoadGenerations.GetValueOrDefault(room.RoomId) != generation || !_roomsById.ContainsKey(room.RoomId))
                    return;
                if (message is not { Kind: Models.MessageKind.ServerNotice, IsDeleted: false })
                    continue;
                noticeIds.Add(message.Id);
                var adminContact = string.IsNullOrWhiteSpace(message.ServerNotice?.AdminContact)
                    ? null : message.ServerNotice.AdminContact.Trim();
                notices.Add(new ServerNoticeBanner(room.RoomId, message.Id, message.Body, adminContact));
            }
            if (_serverNoticeLoadGenerations.GetValueOrDefault(room.RoomId) != generation || !_roomsById.ContainsKey(room.RoomId))
                return;
            room.SetServerNoticeIds(noticeIds);
            if (notices.Count > 0)
                _serverNoticesByRoom[room.RoomId] = notices;
            else
                _serverNoticesByRoom.Remove(room.RoomId);
            RefreshBanners();
            room.Pane?.PinnedMessages.OnRoomUpdated(room);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ShowIssueBanner($"Couldn't load server notices: {ex.Message}", room);
        }
    }

    private async Task ReloadMessageAsync(RoomViewModel room, MessageViewModel target, bool reactionsOnly)
    {
        var request = reactionsOnly ? ++target.ReactionRequest : ++target.ContentRequest;
        bool IsCurrent() => request == (reactionsOnly ? target.ReactionRequest : target.ContentRequest) &&
            _roomsById.GetValueOrDefault(room.RoomId) == room && room.Timeline.Messages.Find(target.EventId) == target;
        try
        {
            var loading = room.Model.GetMessageAsync(target.EventId, _lifetimeToken);
            if (reactionsOnly)
            {
                // A previously displayed message may still carry its original, complete reaction list.
                if (await loading is not { } latest || !IsCurrent())
                    return;
                var reactions = await latest.GetReactionsAsync(_lifetimeToken);
                if (IsCurrent())
                    target.SetReactions(reactions, CurrentUser.UserId);
            }
            else if (await MessageDocument.PrepareAsync(loading) is { } message && IsCurrent())
            {
                room.ApplyMessageUpdate(message);
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsCurrent())
                ShowIssueBanner($"Couldn't load {(reactionsOnly ? "reactions" : "an edited message")}: {ex.Message}", room);
        }
    }

    /// <summary>The card for the user's own badge, without a room.</summary>
    internal MemberViewModel GetOwnCard()
        => new(new ChatMember(CurrentUser, IsInvited: false, ChatPresence.From(Client.CurrentUser)), GetNow, this);

    internal ChatMember ToMember(Models.RoomUser member, Models.Room room, Models.RoomPermissions permissions)
    {
        var id = member.User.UserId;
        // Senders known only from history have no membership yet. They may still be in the room.
        var canKick = member.Membership is not (Models.Membership.Leave or Models.Membership.Ban) && permissions.CanKick(id);
        var canBan = member.Membership != Models.Membership.Ban && permissions.CanBan(id);
        return new(ChatUser.FromMember(room, member), member.Membership == Models.Membership.Invite, ChatPresence.From(member.User),
            member.Role, Client.IgnoredUsers.Contains(id), canKick, canBan,
            Client.NotificationSettings.MutedUsers.Contains(id), ChatUserEncryption.From(member.User));
    }

    [RelayCommand]
    private async Task ReturnToLoginAsync()
    {
        await DisposeAsync();
        _onSessionEnded(ConnectionDetail ?? ConnectionText);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        CloseDetachedPanes();
        Dialogs.Clear(this);
        await _lifetime.CancelAsync();
        if (SecurityScreen is { } screen)
        {
            screen.CancelReset();
            // Telling the other device retries while the server is unreachable, until the client is disposed.
            await Task.WhenAny(screen.StopEmojiVerificationAsync(), Task.Delay(VerificationCancelTimeout));
        }
        await Client.DisposeAsync();
        Media.Dispose();
        _lifetime.Dispose();
    }

    internal void OnRoomNameChanged(RoomViewModel room)
    {
        if (FindRoom(room.RoomId) != room)
            return;
        RefreshSidebar();
        AddToSpace?.Refresh();
        if (room == SelectedConversation?.Room)
            OnPropertyChanged(nameof(WindowTitle));
    }

    internal void RefreshRoom(RoomViewModel room, RoomChange? change)
    {
        var threadCounts = room.ThreadUnreadCounts;
        var pendingRequests = room.PendingJoinRequestCount;
        var wasEncrypted = room.IsEncrypted;
        room.Refresh(change);
        var threadsChanged = !ReferenceEquals(threadCounts, room.ThreadUnreadCounts);
        if (threadsChanged)
            room.Pane?.Threads.OnRoomUpdated(room);
        if (change == RoomChange.Unread && !threadsChanged)
        {
            RefreshSidebarUnread();
            return;
        }
        if (room.IsFavourite && change is (null or RoomChange.Priority))
            OpenRoom(room);
        if (threadsChanged || change is null or RoomChange.Direct or RoomChange.Priority)
            RefreshSidebar();
        if (room.Pane is { } pane)
        {
            if (!wasEncrypted && room.IsEncrypted)
                pane.Search.Close();
            if (change is RoomChange.Direct or RoomChange.Members)
                _ = LoadDirectProfileAsync(room);
        }
        if (change is null or RoomChange.Members or RoomChange.PowerLevels or RoomChange.Direct)
            room.Pane?.RefreshMemberList();
        if (change is null or RoomChange.Members)
        {
            SyncRoomJoinRequestCountFromServer(room, room.PendingJoinRequestCount);
            if (RoomSettings?.Room == room && room.PendingJoinRequestCount != pendingRequests)
                _ = RoomSettings.RefreshJoinRequestsAsync();
        }
        if (change is null or RoomChange.Direct)
            AddToSpace?.Refresh();
        if (change is null or RoomChange.PinnedMessages or RoomChange.PowerLevels or RoomChange.ServerNotice)
            room.Pane?.PinnedMessages.OnRoomUpdated(room);
        if (change is null or RoomChange.ServerNotice || change == RoomChange.PinnedMessages && room.IsServerNoticeRoom)
            _ = RefreshServerNoticesAsync(room);
    }

    internal RoomViewModel AddRoom(Models.Room model, Models.Message? latestMessage, bool restorePreview = false)
    {
        if (!_roomsById.TryGetValue(model.RoomId.Full, out var room))
        {
            room = new RoomViewModel(model, this);
            _roomsById.Add(room.RoomId, room);
            Rooms.Add(room);
        }
        else
        {
            room.Refresh();
        }
        if (latestMessage != null)
            room.AddReceivedMessage(latestMessage);
        else if (restorePreview)
            room.RefreshPreview();
        if (room.IsFavourite)
            OpenRoom(room);
        RefreshSidebar();
        if (room.IsServerNoticeRoom && room.PinnedMessageIds.Count > 0)
            _ = RefreshServerNoticesAsync(room);
        ApplyReceipts(room);
        OnRoomJoined(room.RoomId);
        return room;
    }

    private void RemoveRoom(RoomViewModel room)
    {
        if (RoomSettings?.Room == room)
            RoomSettings.CloseCommand.Execute(null);
        room.Pane?.PinnedMessages.OnRoomRemoved(room);
        room.Pane?.Threads.OnRoomRemoved(room);
        _serverNoticeLoadGenerations.Remove(room.RoomId);
        if (_serverNoticesByRoom.Remove(room.RoomId))
            RefreshBanners();
        _roomsById.Remove(room.RoomId);
        Rooms.Remove(room);
        SyncRoomJoinRequestCountFromServer(room, 0);
        CloseRoom(room);
        JoinRooms?.OnMembershipChanged();
        AddToSpace?.Refresh();
        RoomPreview?.RefreshAccess();
    }

    private void AddMessage(RoomViewModel room, Models.Message message)
    {
        if (!room.AddReceivedMessage(message))
            return;
        if (message.ThreadRoot?.Id is { } rootId && room.GetOrCreateThread(rootId) is var thread &&
            IsInitialSyncDone && !message.IsOwn)
        {
            if (room.Pane is { CanSeeChat: true } pane && thread == pane.SelectedConversation && thread.IsAtNewest)
                pane.MarkSelectedRoomAsReadIfSeen();
            else if (!room.ThreadUnreadCounts.ContainsKey(rootId))
                thread.CountUnread();
        }
        if (room.Pane?.SelectedConversation == room)
            room.Pane.MarkSelectedRoomAsReadIfSeen();
        if (IsInitialSyncDone && !message.IsOwn)
        {
            if (!room.IsMuted && !IsMutedOrFiltered(message))
                OpenRoom(room);
            if (ShouldAlert(room, message))
                _onAlert();
        }
        RefreshSidebar();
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
