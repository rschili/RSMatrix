using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ChatViewModel
{
    /// <summary>Reads SDK updates until sync stops or the chat closes. Start once on the UI thread.</summary>
    public async Task RunAsync()
    {
        using var clock = new PeriodicTimer(TimeSpan.FromMinutes(1));
        _ = RefreshTimesAsync(clock);
        try
        {
            await ApplyPendingUpdatesAsync();
            while (await Client.Updates.WaitToReadAsync(Lifetime))
                await ApplyPendingUpdatesAsync();
            if (!Lifetime.IsCancellationRequested)
                SetConnection(ConnectionState.Stopped);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (AccountLockedException ex)
        {
            _logger?.LogWarning(ex, "Sync stopped: account locked.");
            SetConnection(ConnectionState.Locked, ex.Message);
        }
        catch (Exception ex) when (ex is SessionEndedException or PasswordRequiredException)
        {
            SetConnection(ConnectionState.Stopped, ex.Message);
            await ReturnToLoginAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Sync stopped.");
            SetConnection(ConnectionState.Stopped, ex.Message);
        }
    }

    internal async Task ApplyPendingUpdatesAsync()
    {
        var initial = !IsInitialSyncDone;
        var (rooms, updates) = await Task.Run(() => ReadPendingUpdates(initial), Lifetime);
        Lifetime.ThrowIfCancellationRequested();
        // Publish one tree for the batch, even when a resume restores hundreds of rooms.
        _applyingUpdates = true;
        try
        {
            if (rooms != null)
            {
                foreach (var (room, preview) in rooms)
                    if (room.IsJoined && !room.IsReplaced)
                        AddRoom(room, preview);
                RefreshSpaces();
            }

            // A resumed sync may already have queued messages. Keep alerts off until we've replayed all of them.
            ConnectionChanged? connection = null;
            foreach (var update in updates)
            {
                if (initial && update.Value is ConnectionChanged changed)
                    connection = changed;
                else
                    Apply(update);
            }
            if (initial)
                Apply(connection ?? new ConnectionChanged(true, null));
        }
        finally
        {
            _applyingUpdates = false;
            if (_refreshMembers)
                RefreshMemberList();
            else if (_sortMembers)
                SortMembers();
            _refreshMembers = _sortMembers = false;
            if (_sidebarChanged)
                RefreshSidebar();
            else if (_unreadChanged)
                RefreshSidebarUnread();
        }
    }

    private (Dictionary<Room, Message?>? Rooms, List<Update> Updates) ReadPendingUpdates(bool initial)
    {
        // Snapshot previews before draining: a message arriving afterwards belongs to the next batch.
        var rooms = initial
            ? Client.Rooms.ToDictionary(room => room, room => room.LatestMessage is { IsDeleted: false } latest ? latest : null)
            : null;
        List<Update> updates = [];
        while (Client.Updates.TryRead(out var update))
        {
            Lifetime.ThrowIfCancellationRequested();
            updates.Add(update);
            if (rooms != null && update.Value is NewMessage(var message))
                rooms[message.Room] = null;
        }
        if (rooms != null)
            foreach (var preview in rooms.Values)
                if (preview != null)
                    MessageDocument.Prepare(preview);
        foreach (var update in updates)
        {
            Lifetime.ThrowIfCancellationRequested();
            switch (update.Value)
            {
                case NewMessage(var message):
                    MessageDocument.Prepare(message);
                    break;
                case MessageChanged { Change: MessageChange.Edited or MessageChange.Deleted, Message: { } edited }:
                    MessageDocument.Prepare(edited);
                    break;
            }
        }
        return (rooms, updates);
    }

    internal void Apply(Update update)
    {
        switch (update.Value)
        {
            case Request { Value: RoomInvite invite }:
                AskAboutInvite(invite);
                break;
            case Request { Value: JoinRequest join }:
                AskAboutJoinRequest(join);
                break;
            case Request { Value: DeviceVerificationRequest device }:
                AskAboutDeviceVerification(device);
                break;
            case Request { Value: UserVerificationRequest verification }:
                OfferUserVerification(verification);
                break;
            case RoomChanged(var model, var change):
                ApplyRoomChange(model, change);
                break;
            case NewMessage(var message) when message.Room.IsJoined && !message.Room.IsReplaced:
                var id = message.Room.RoomId.Full;
                if (!_roomsById.TryGetValue(id, out var joined))
                    joined = AddRoom(message.Room, null);
                AddMessage(joined, message);
                break;
            case MessageChanged changed when _roomsById.TryGetValue(changed.Reference.Room.RoomId.Full, out var room):
                if (changed.Change == MessageChange.Thread)
                    break;
                if (changed.Change != MessageChange.Reactions && changed.Message != null)
                    room.ApplyMessageUpdate(changed.Message);
                else if (room.Timeline.Messages.Find(changed.Reference.Id) is { } target)
                {
                    if (changed.Message != null)
                        target.SetReactions(changed.Message.Reactions, CurrentUser.UserId);
                    else
                        _ = ReloadMessageAsync(room, target, reactionsOnly: changed.Change == MessageChange.Reactions);
                }
                break;
            case ConnectionChanged(var online, var error):
                SetConnection(online ? ConnectionState.Online : ConnectionState.Reconnecting, error?.Message);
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
            case KnockedRoomsChanged:
                RefreshKnockedRooms();
                break;
            case UserEncryptionChanged(var user):
                ApplyUserEncryption(user);
                break;
            case EncryptionChanged(var state):
                ApplyEncryption(state, Client.KeyBackupState);
                break;
            case PresenceChanged(var user) when ChatPresence.From(user) is { } presence:
                if (user == Client.CurrentUser)
                {
                    Presence.ApplyReported(presence);
                    OnPropertyChanged(nameof(ShowPresence));
                    OnPropertyChanged(nameof(ConnectionText));
                }
                else
                    RefreshDirectProfiles(user);
                ApplyMemberPresence(user, presence);
                break;
            case ProfileChanged:
                OnProfileSaved();
                break;
            case ClientIssue { Kind: ClientIssueKind.MalformedEvent or ClientIssueKind.MalformedResponse } problem:
                RecordIssue?.Invoke(problem);
                break;
            case ClientIssue issue:
                _logger?.LogWarning(issue.Exception, "Client issue: {Kind}", issue.Kind);
                ReportIssue(issue.Kind == ClientIssueKind.DecryptionFailed
                    ? "Some messages couldn't be decrypted, so they aren't shown." : issue.Message,
                    issue.Room == null ? null : _roomsById.GetValueOrDefault(issue.Room.RoomId.Full));
                break;
        }
    }

    internal void ApplyRoomChange(Room model, RoomChange? change)
    {
        var id = model.RoomId.Full;
        if (!model.IsJoined || model.IsReplaced)
        {
            if (_roomsById.TryGetValue(id, out var left))
            {
                RemoveRoom(left);
                if (model.Removal is { } removal)
                    ReportIssue(DescribeRemoval(left.Name, removal));
            }
            if (model.IsSpace)
            {
                if (model.Removal is { } removed && _spacesById.TryGetValue(id, out var space))
                    ReportIssue(DescribeRemoval(space.Name, removed));
                RefreshSpaces();
            }
            return;
        }
        if (model.IsSpace || change is RoomChange.Spaces or RoomChange.Children or RoomChange.Order)
            RefreshSpaces();
        else if (!_roomsById.TryGetValue(id, out var room))
            AddRoom(model, null, restorePreview: change == RoomChange.Replaced);
        else if (change == RoomChange.MessagesSkipped)
        {
            room.ReloadMessages();
            RefreshSidebar();
        }
        else if (change == RoomChange.Receipts)
            ApplyReceipts(room);
        else if (change == RoomChange.Typing)
            room.TypingText = FormatTyping(model.TypingUsers.Select(user => ChatUser.FromMember(model, user)).ToList());
        else
            RefreshRoom(room, change);
        if (change == RoomChange.PowerLevels && RoomSettings?.Room.Model == model)
            RoomSettings.RefreshPowerLevels();
    }

    private static void ApplyReceipts(RoomViewModel room)
    {
        var messages = room.Timeline.Messages;
        foreach (var receipt in room.Model.ReadReceipts)
            messages.ApplyReceipt(receipt);
        foreach (var (rootId, receipts) in room.Model.ThreadReadReceipts)
            foreach (var receipt in receipts)
                messages.ApplyReceipt(receipt, rootId);
    }

    private void RefreshSpaces() => ApplySpaces(Client.Spaces.Select(space => new ChatSpaceInfo(space,
        space.ChildRooms.Select(room => room.RoomId.Full).ToList(),
        space.Subspaces.Select(sub => sub.RoomId.Full).ToList(),
        space.Spaces.Select(parent => parent.RoomId.Full).ToList())).ToList());

    internal void SetConnection(ConnectionState state, string? detail = null)
    {
        ConnectionState = state;
        ConnectionDetail = detail;
        if (state == ConnectionState.Locked)
            _ = ReturnToLoginAsync();
        if (!IsInitialSyncDone && state is ConnectionState.Online or ConnectionState.Reconnecting)
        {
            IsInitialSyncDone = true;
            SelectedConversation ??= (RoomIdToOpenAtStart is { } roomId ? _roomsById.GetValueOrDefault(roomId) : null)
                ?? Rooms.FirstOrDefault();
        }
    }

    internal void ApplyEncryption(EncryptionState state, KeyBackupState backup)
    {
        KeyBackupState = backup;
        AccountSettings?.Devices.RefreshKeyBackupState();
        if ((_pendingSecurity ?? _security) == state)
            return;

        // Setup and resets can publish a sync update before returning the new key.
        if (SecurityScreen is { IsBusy: true } or { IsShowingRecoveryKey: true })
        {
            _pendingSecurity = state;
            return;
        }
        UpdateSecurityScreen(state);
    }

    private void UpdateSecurityScreen(EncryptionState state)
    {
        if (_security == state)
            return;
        var notice = state == EncryptionState.IdentityChanged ? null
            : _security == EncryptionState.AccountNotSetUp ? "Encryption was set up for your account in another app."
            : "Your encryption was reset in another app.";
        _security = state;
        ShowSecurityScreen(notice);
    }
}
