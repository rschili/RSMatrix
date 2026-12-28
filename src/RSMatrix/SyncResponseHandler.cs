using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RSMatrix.Models;

namespace RSMatrix;

/// <summary>
/// Applies the server's sync responses to the client's rooms, users and account data, and reports what changed through
/// <see cref="MatrixClient.Updates"/>.
/// </summary>
internal sealed class SyncResponseHandler(MatrixClient client)
{
    /// <summary>Whether the first sync of this session was handled. It fills in the rooms without reporting changes.</summary>
    private bool _hasSynced;
    // Set while handling a sync when one of our own member events changed name or picture.
    private bool _ownMemberChanged;
    // Tracks knock events already delivered as JoinRequest so a resumed or limited sync doesn't repeat them.
    private readonly Dictionary<(string RoomId, string UserId), string?> _deliveredJoinRequests = new();
    private MatrixDiagnostics Diagnostics => client.HttpClientParameters.Diagnostics;

    private static ImmutableHashSet<MatrixId> ReadIgnoredUsers(JsonElement? content)
        => content is { ValueKind: JsonValueKind.Object } list && list.TryGetProperty("ignored_users", out var users)
            && users.ValueKind == JsonValueKind.Object ? MatrixClient.ToUserIds(users.EnumerateObject().Select(user => user.Name)) : [];

    private static bool IsSpaceType(JsonElement createContent)
        => createContent.ValueKind == JsonValueKind.Object && createContent.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String && type.GetString() == "m.space";

    internal async Task HandleAsync(SyncResponse response, bool restoringState = false)
    {
        if (response == null)
            return;

        var cancellationToken = client.HttpClientParameters.CancellationToken;
        cancellationToken.ThrowIfCancellationRequested();

        // Room keys arrive as to-device messages and must be stored before decrypting the timeline.
        if (client.Encryption != null)
            await client.Encryption.HandleSyncAsync(response).ConfigureAwait(false);

        List<Update> updates = [];
        HashSet<Room> joinedOrLeft = [];
        HashSet<(Room Room, MatrixId UserId)> knockCandidates = [];
        List<(Room Room, RoomEvent Event)> verificationEvents = [];
        if (response.AccountData?.Events is { } accountData)
            HandleAccountDataReceived(null, accountData, updates);
        if (client.RequestedUpdates.HasFlag(OptionalUpdates.Presence) && response.Presence?.Events is { } presence)
            HandlePresenceReceived(presence);

        if (response.Rooms?.Joined is { } joined)
        {
            foreach (var pair in joined)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!RoomId.TryParse(pair.Key, out var roomId) || roomId == null || pair.Value == null)
                {
                    client.Logger.LogWarning("Received invalid joined room entry: {RoomId}", pair.Key);
                    continue;
                }

                var roomEvents = pair.Value;
                var room = client.GetOrAddRoom(roomId);
                var before = RoomSnapshot.Of(room);
                var membersChanged = false;
                List<Update> messageUpdates = [];
                if (roomEvents.Summary != null)
                    membersChanged |= HandleRoomSummaryReceived(room, roomEvents.Summary);
                if (roomEvents.AccountData?.Events is { } roomAccountData)
                    HandleAccountDataReceived(roomId, roomAccountData, updates);
                if (roomEvents.State?.Events is { } state)
                    membersChanged |= HandleStateReceived(roomId, state, fromTimeline: false, knockCandidates);
                if (roomEvents.Timeline != null)
                {
                    if (restoringState)
                        RestoreTimelineState(room, roomEvents.Timeline, knockCandidates);
                    else
                        membersChanged |= HandleTimelineReceived(roomId, roomEvents.Timeline, messageUpdates, knockCandidates, verificationEvents);
                }
                // After the timeline, so a receipt finds the event it points at.
                if (roomEvents.Ephemeral?.Events is { } ephemeral)
                    HandleEphemeralReceived(room, ephemeral);
                if (roomEvents.UnreadNotifications is { } unread)
                {
                    lock (room.TimelineLock)
                    {
                        room.ReadState.MainNotificationCount = unread.NotificationCount ?? 0;
                        room.ReadState.MainMentionCount = unread.HighlightCount ?? 0;
                        room.ReadState.SetThreadUnreadCounts(roomEvents.UnreadThreadNotifications);
                    }
                }
                else if (roomEvents.UnreadThreadNotifications is { } threadUnread)
                {
                    lock (room.TimelineLock)
                        room.ReadState.SetThreadUnreadCounts(threadUnread);
                }
                var newlyJoined = !room.IsJoined;
                if (newlyJoined)
                {
                    lock (room)
                    {
                        room.IsJoined = true;
                        room.Removal = null;
                    }
                    joinedOrLeft.Add(room);
                }
                // The first sync fills in every room and space, and one we just joined is new as a whole. Reporting each
                // detail of that as a change would only be noise.
                if (_hasSynced && newlyJoined)
                {
                    updates.Add(new RoomChanged(room, RoomChange.Members));
                    // The server marks the timeline of a room joined later as limited, but nothing was skipped for us.
                    messageUpdates.RemoveAll(u => u.Value is RoomChanged { Change: RoomChange.MessagesSkipped });
                }
                else if (_hasSynced)
                    AddRoomChanges(room, before, membersChanged, updates);
                if (!room.IsSpace && client.ReportsMessages)
                    updates.AddRange(messageUpdates);
            }
        }

        if (response.Rooms?.Leaves is { } leaves)
        {
            foreach (var (roomIdString, leftRoom) in leaves)
            {
                // Leaving also covers invites that were declined or withdrawn. Those rooms were never joined.
                if (!client.KnownRooms.TryGetValue(roomIdString, out var room) || !room.IsJoined)
                    continue;
                var removal = ReadRemoval(room, leftRoom);
                lock (room)
                {
                    room.IsJoined = false;
                    room.Removal = removal;
                }
                joinedOrLeft.Add(room);
                if (!_hasSynced)
                    continue;
                updates.Add(new RoomChanged(room, RoomChange.Members));
            }
        }

        UpdateReplacedRooms(joinedOrLeft, updates);
        UpdateSpaceLinks(joinedOrLeft, updates);
        UpdateDirectRooms(joinedOrLeft, updates);

        if (verificationEvents.Count > 0 && client.Encryption != null)
            await client.Encryption.HandleRoomVerificationEventsAsync(verificationEvents).ConfigureAwait(false);

        // Stripped invite state can already tell us that a room is encrypted, so a send right after joining stays encrypted.
        if (response.Rooms?.Invites is { } invites)
        {
            foreach (var pair in invites)
            {
                HandleInviteEncryptionState(pair.Key, pair.Value?.InviteState?.Events);
                try
                {
                    if (ReadInvite(pair.Key, pair.Value) is { } invite)
                        updates.Add((Request)invite);
                }
                catch (Exception ex) when (MatrixClient.IsEventError(ex))
                {
                    client.ReportMalformedEvent("Could not read the room invitation.", IssueDetails.FromEvent(pair.Value?.InviteState), exception: ex);
                }
            }
        }

        UpdateKnockedRooms(response.Rooms, updates);
        if (client.Encryption != null)
            await client.Encryption.RememberEncryptedRoomsAsync(client.KnownRooms.Values).ConfigureAwait(false);
        if (!_hasSynced)
            await LoadPendingKnockRequestsAsync(knockCandidates, cancellationToken).ConfigureAwait(false);
        AddJoinRequests(knockCandidates, updates);

        if (_ownMemberChanged)
        {
            _ownMemberChanged = false;
            await AddOwnProfileChangeAsync(updates).ConfigureAwait(false);
        }

        // Events that can't be read are skipped at their own boundary. Delivery failures must propagate and not advance
        // the sync token.
        foreach (var update in updates)
            await client.UpdateWriter.WriteAsync(update, cancellationToken).ConfigureAwait(false);
        _hasSynced = true;
        client.CompleteSyncWaiters();
    }

    private async Task AddOwnProfileChangeAsync(List<Update> updates)
    {
        try
        {
            if (await client.FetchOwnProfileAsync().ConfigureAwait(false))
                updates.Add(new ProfileChanged(client.CurrentUser));
        }
        catch (Exception ex) when (!client.HttpClientParameters.CancellationToken.IsCancellationRequested)
        {
            client.Logger.LogWarning(ex, "Couldn't read our own profile after our member event changed.");
        }
    }

    /// <summary>Takes the fields the server sent; it leaves out the ones that didn't change. Returns whether the member counts changed.</summary>
    private static bool HandleRoomSummaryReceived(Room room, RoomSummary summary)
    {
        lock (room)
        {
            var countsChanged = false;
            if (summary.Heroes is { } heroes)
                room.Heroes = [.. heroes.Where(id => UserId.TryParse(id, out _))];
            if (summary.JoinedMemberCount is { } joined && joined != room.JoinedMemberCount)
            {
                room.JoinedMemberCount = joined;
                countsChanged = true;
            }
            if (summary.InvitedMemberCount is { } invited && invited != room.InvitedMemberCount)
            {
                room.InvitedMemberCount = invited;
                countsChanged = true;
            }
            return countsChanged;
        }
    }

    private static void AddRoomChanges(Room room, RoomSnapshot before, bool membersChanged, List<Update> updates)
    {
        var after = RoomSnapshot.Of(room);
        if (after.Name != before.Name || after.DisplayName != before.DisplayName)
            updates.Add(new RoomChanged(room, RoomChange.Name));
        if (after.Topic != before.Topic)
            updates.Add(new RoomChanged(room, RoomChange.Topic));
        if (after.AvatarUrl != before.AvatarUrl)
            updates.Add(new RoomChanged(room, RoomChange.Avatar));
        if (!Equals(after.CanonicalAlias, before.CanonicalAlias) || !after.AltAliases.SequenceEqual(before.AltAliases))
            updates.Add(new RoomChanged(room, RoomChange.CanonicalAlias));
        if (membersChanged)
            updates.Add(new RoomChanged(room, RoomChange.Members));
        if (!SamePowerLevels(before.PowerLevelsState, after.PowerLevelsState))
            updates.Add(new RoomChanged(room, RoomChange.PowerLevels));
        if (after.JoinRule != before.JoinRule || !after.AllowedRoomIds.SequenceEqual(before.AllowedRoomIds))
            updates.Add(new RoomChanged(room, RoomChange.JoinRule));
        if (room.IsSpace)
        {
            if (after.SpaceOrder != before.SpaceOrder)
                updates.Add(new RoomChanged(room, RoomChange.Order));
            return;
        }
        if (after.IsEncrypted != before.IsEncrypted)
            updates.Add(new RoomChanged(room, RoomChange.Encryption));
        if (after.Unread != before.Unread)
            updates.Add(new RoomChanged(room, RoomChange.Unread));
        if (!after.TypingUsers.SequenceEqual(before.TypingUsers))
            updates.Add(new RoomChanged(room, RoomChange.Typing));
        if (after.ReadReceipts != before.ReadReceipts || after.ThreadReadReceipts != before.ThreadReadReceipts)
            updates.Add(new RoomChanged(room, RoomChange.Receipts));
        if (after.Priority != before.Priority)
            updates.Add(new RoomChanged(room, RoomChange.Priority));
        if (after.IsServerNoticeRoom != before.IsServerNoticeRoom)
            updates.Add(new RoomChanged(room, RoomChange.ServerNotice));
        if (after.HistoryVisibility != before.HistoryVisibility)
            updates.Add(new RoomChanged(room, RoomChange.HistoryVisibility));
        if (!after.PinnedMessageIds.SequenceEqual(before.PinnedMessageIds, StringComparer.Ordinal))
            updates.Add(new RoomChanged(room, RoomChange.PinnedMessages));
    }

    // Redacting an event changes its content but keeps its ID.
    private static bool SamePowerLevels(RoomStateEvent? before, RoomStateEvent? after)
        => before == after || before != null && after != null && before.EventId == after.EventId
            && JsonElement.DeepEquals(before.Content, after.Content);

    private sealed record RoomSnapshot(string? Name, string DisplayName, string? Topic, string? AvatarUrl, MatrixId? CanonicalAlias,
        IReadOnlyList<MatrixId> AltAliases, bool IsEncrypted,
        (int, int, bool, int) Unread, IReadOnlyList<RoomUser> TypingUsers, IReadOnlyList<ReadReceipt> ReadReceipts,
        ImmutableDictionary<string, IReadOnlyList<ReadReceipt>> ThreadReadReceipts, string? SpaceOrder,
        RoomStateEvent? PowerLevelsState, RoomPriority Priority, bool IsServerNoticeRoom, HistoryVisibility HistoryVisibility,
        JoinRule JoinRule, IReadOnlyList<MatrixId> AllowedRoomIds, IReadOnlyList<string> PinnedMessageIds)
    {
        public static RoomSnapshot Of(Room room)
        {
            var powerLevels = room.StateEvents.GetValueOrDefault(("m.room.power_levels", ""));
            return new(room.Name, room.DisplayName, room.Topic, room.AvatarUrl, room.CanonicalAlias, room.AltAliases, room.IsEncrypted,
                (room.NotificationCount, room.MentionCount, room.HasUnread, room.ThreadUnreadVersion), room.TypingUsers, room.ReadReceipts,
                room.ThreadReadReceiptsByThread, room.SpaceOrder, powerLevels, room.Priority, room.IsServerNoticeRoom,
                room.HistoryVisibility, room.JoinRule, room.AllowedRoomIds, room.PinnedMessageIds);
        }
    }

    /// <summary>
    /// Sets <see cref="Room.ReplacementRoomId"/> from the room's m.room.tombstone, and <see cref="Room.IsReplaced"/> when
    /// that room is joined and its m.room.create names this one as its predecessor. Checking both ends keeps a tombstone
    /// from hiding a room behind an unrelated one. Rooms joined or left in this sync already got their own update.
    /// </summary>
    private void UpdateReplacedRooms(HashSet<Room> joinedOrLeft, List<Update> updates)
    {
        foreach (var room in client.KnownRooms.Values)
        {
            var replacementId = FindReplacementRoomId(room);
            var isReplaced = replacementId != null && client.KnownRooms.TryGetValue(replacementId.Full, out var replacement) &&
                replacement.IsJoined && ReadPredecessorRoomId(replacement) == room.RoomId.Full;
            if (isReplaced == room.IsReplaced && Equals(replacementId, room.ReplacementRoomId))
                continue;
            lock (room)
            {
                room.ReplacementRoomId = replacementId;
                room.IsReplaced = isReplaced;
            }
            if (_hasSynced && room.IsJoined && !joinedOrLeft.Contains(room))
                updates.Add(new RoomChanged(room, RoomChange.Replaced));
        }

        static MatrixId? FindReplacementRoomId(Room room)
            => room.StateEvents.GetValueOrDefault(("m.room.tombstone", "")) is { } tombstone &&
                tombstone.Content.ValueKind == JsonValueKind.Object &&
                tombstone.Content.TryGetProperty("replacement_room", out var id) && id.ValueKind == JsonValueKind.String &&
                RoomId.TryParse(id.GetString(), out var roomId)
                ? roomId
                : null;

        static string? ReadPredecessorRoomId(Room room)
            => room.StateEvents.GetValueOrDefault(("m.room.create", "")) is { } create &&
                create.Content.TryGetProperty("predecessor", out var predecessor) && predecessor.ValueKind == JsonValueKind.Object &&
                predecessor.TryGetProperty("room_id", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;
    }

    /// <summary>
    /// Recomputes <see cref="Room.ChildRooms"/>, <see cref="Room.Subspaces"/> and <see cref="Room.Spaces"/> from the
    /// m.space.child events of the joined spaces. Rooms and spaces joined or left in this sync already got their own update.
    /// </summary>
    private void UpdateSpaceLinks(HashSet<Room> joinedOrLeft, List<Update> updates)
    {
        var spaces = client.Spaces;
        var spacesByRoom = new Dictionary<Room, List<Room>>();
        foreach (var space in spaces)
        {
            var (childRooms, subspaces) = ReadSpaceChildren(space);
            foreach (var child in childRooms.Concat(subspaces))
            {
                if (!spacesByRoom.TryGetValue(child, out var parents))
                    spacesByRoom[child] = parents = [];
                parents.Add(space);
            }
            if (childRooms.SequenceEqual(space.ChildRooms) && subspaces.SequenceEqual(space.Subspaces))
                continue;
            lock (space)
            {
                space.ChildRooms = childRooms;
                space.Subspaces = subspaces;
            }
            if (_hasSynced && !joinedOrLeft.Contains(space))
                updates.Add(new RoomChanged(space, RoomChange.Children));
        }

        foreach (var room in client.KnownRooms.Values)
        {
            if (room.IsSpace && !room.IsJoined && (room.ChildRooms.Count > 0 || room.Subspaces.Count > 0))
            {
                lock (room)
                {
                    room.ChildRooms = [];
                    room.Subspaces = [];
                }
            }
            IReadOnlyList<Room> parents = room.IsJoined && !room.IsReplaced && spacesByRoom.TryGetValue(room, out var found) ? found : [];
            var previous = room.Spaces;
            if (parents.SequenceEqual(previous))
                continue;
            lock (room)
                room.Spaces = parents;
            // A renamed space can reorder the list without changing it.
            var listed = room.IsJoined && !room.IsReplaced;
            if (_hasSynced && listed && !joinedOrLeft.Contains(room) && !parents.ToHashSet().SetEquals(previous))
                updates.Add(new RoomChanged(room, RoomChange.Spaces));
        }
    }

    /// <summary>
    /// The joined rooms and subspaces a space lists, sorted as the spec orders space children: by a valid order string,
    /// then by the time the child was added, then by room ID. Children without servers to join through don't count.
    /// </summary>
    private (List<Room> ChildRooms, List<Room> Subspaces) ReadSpaceChildren(Room space)
    {
        var children = new List<(Room Room, string? Order, DateTimeOffset Timestamp)>();
        foreach (var ((type, stateKey), childEvent) in space.StateEvents)
        {
            if (type != "m.space.child" || stateKey == space.RoomId.Full || !HasVia(childEvent.Content))
                continue;
            if (!client.KnownRooms.TryGetValue(stateKey, out var room) || !room.IsJoined || room.IsReplaced)
                continue;
            var order = childEvent.Content.TryGetProperty("order", out var orderValue) ? ReadOrder(orderValue) : null;
            children.Add((room, order, childEvent.Timestamp));
        }
        var ordered = children
            .OrderBy(child => child.Order == null)
            .ThenBy(child => child.Order, StringComparer.Ordinal)
            .ThenBy(child => child.Timestamp)
            .ThenBy(child => child.Room.RoomId.Full, StringComparer.Ordinal)
            .Select(child => child.Room);
        var childRooms = new List<Room>();
        var subspaces = new List<Room>();
        foreach (var child in ordered)
        {
            if (child.IsSpace)
                subspaces.Add(child);
            else
                childRooms.Add(child);
        }
        return (childRooms, subspaces);

        static bool HasVia(JsonElement content)
            => content.TryGetProperty("via", out var via) && via.ValueKind == JsonValueKind.Array
                && via.EnumerateArray().Any(server => server.ValueKind == JsonValueKind.String && server.GetString() != "");
    }

    /// <summary>Returns the order string of a space child or m.space_order, or null if it is invalid: at most 50 printable ASCII characters.</summary>
    private static string? ReadOrder(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: <= 50 } order)
            return null;
        return order.All(c => c is >= '\x20' and <= '\x7E') ? order : null;
    }

    private void HandlePresenceReceived(List<BasicEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events, nameof(events));
        foreach (var ev in events)
        {
            try
            {
                HandlePresenceEvent(ev);
            }
            catch (Exception ex) when (MatrixClient.IsEventError(ex))
            {
                client.ReportMalformedEvent("Could not read the presence event.", IssueDetails.FromEvent(ev), exception: ex);
            }
        }
    }

    private void HandlePresenceEvent(BasicEvent? ev)
    {
        if (ev == null)
        {
            client.Logger.LogWarning("Received null presence event.");
            return;
        }
        if (ev.Type != "m.presence")
        {
            Diagnostics.ReportUnhandled(client.Logger, UnhandledKind.PresenceEvent, ev.Type, ev);
            return;
        }

        if (ev.Content is not { ValueKind: JsonValueKind.Object })
        {
            client.Logger.LogWarning("Received presence event without object content.");
            return;
        }

        var userId = UserId.TryParse(ev.Sender, out MatrixId? id) ? id : null;
        if (userId == null)
        {
            client.ReportMalformedEvent("Presence event has an invalid sender ID.", IssueDetails.FromEvent(ev));
            return;
        }
        var user = client.GetOrAddUser(userId);

        var parsedPresence = client.ParseContent<PresenceContent>(ev.Content.Value);
        if (parsedPresence == null || !Enum.IsDefined(parsedPresence.Presence))
        {
            client.ReportMalformedEvent("Presence event has an invalid presence value.", IssueDetails.FromEvent(ev));
            return;
        }

        var statusMessage = string.IsNullOrEmpty(parsedPresence.StatusMsg) ? null : parsedPresence.StatusMsg;
        bool changed;
        lock (user)
        {
            changed = user.UpdatePresence(parsedPresence.Presence, statusMessage, parsedPresence.CurrentlyActive, parsedPresence.LastActiveAgo);
            // Our own profile comes from the profile itself, see FetchOwnProfileAsync.
            if (user != client.CurrentUser)
            {
                if (parsedPresence.AvatarUrl != null && parsedPresence.AvatarUrl != user.AvatarUrl)
                {
                    user.AvatarUrl = parsedPresence.AvatarUrl;
                    changed = true;
                }
                if (parsedPresence.DisplayName != null && parsedPresence.DisplayName != user.ProfileName)
                {
                    user.ProfileName = parsedPresence.DisplayName;
                    changed = true;
                }
            }
        }

        // Keeps a text set on another device; our next PUT would clear it otherwise.
        if (user == client.CurrentUser)
            client.RequestedStatusMessage = statusMessage;
        if (changed && _hasSynced)
            client.UpdateWriter.TryWrite(new PresenceChanged(user));
    }

    private void HandleEphemeralReceived(Room room, List<BasicEvent> events)
    {
        foreach (var e in events.Where(ev => ev != null))
        {
            try
            {
                if (e.Type == "m.receipt")
                {
                    if (client.RequestedUpdates.HasFlag(OptionalUpdates.Receipts))
                        HandleReceiptsReceived(room, e.Content);
                }
                else if (e.Type == "m.typing")
                {
                    if (client.RequestedUpdates.HasFlag(OptionalUpdates.Typing))
                        HandleTypingReceived(room, e);
                }
                else
                    Diagnostics.ReportUnhandled(client.Logger, UnhandledKind.EphemeralEvent, e.Type, e);
            }
            catch (Exception ex) when (MatrixClient.IsEventError(ex))
            {
                client.ReportMalformedEvent("Could not read the ephemeral room event.", IssueDetails.FromEvent(e), room, exception: ex);
            }
        }
    }

    /// <summary>Each typing event replaces the whole list of users who are typing.</summary>
    private void HandleTypingReceived(Room room, BasicEvent e)
    {
        if (e.Content is not { ValueKind: JsonValueKind.Object } typing
            || !typing.TryGetProperty("user_ids", out var userIds) || userIds.ValueKind != JsonValueKind.Array)
        {
            client.ReportMalformedEvent("Typing event needs a user_ids array.", IssueDetails.FromEvent(e), room);
            return;
        }
        List<RoomUser> users = [];
        foreach (var id in userIds.EnumerateArray())
        {
            if (id.ValueKind == JsonValueKind.String && UserId.TryParse(id.GetString(), out var userId) && userId != null
                && !userId.Equals(client.CurrentUser.UserId) && !client.IsIgnored(userId))
                users.Add(client.GetOrAddUser(client.GetOrAddUser(userId), room));
        }
        room.TypingUsers = users;
    }

    /// <summary>The largest time <see cref="DateTimeOffset.FromUnixTimeMilliseconds"/> takes, the end of the year 9999.</summary>
    private const long MaxUnixTimeMs = 253_402_300_799_999;

    /// <summary>
    /// Takes the receipts that cover the main timeline: the current user's for <see cref="Room.HasUnread"/>, other users'
    /// public ones for <see cref="Room.ReadReceipts"/>.
    /// </summary>
    private void HandleReceiptsReceived(Room room, JsonElement? content)
    {
        if (content is not { ValueKind: JsonValueKind.Object } receipts)
            return;
        Dictionary<string, ReadReceipt>? othersByUserId = null;
        var othersChanged = false;
        Dictionary<string, Dictionary<string, ReadReceipt>>? threadOthers = null;
        var threadOthersChanged = false;
        foreach (var target in receipts.EnumerateObject())
        {
            if (target.Value.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var type in target.Value.EnumerateObject())
            {
                if (type.Name is not ("m.read" or "m.read.private") || type.Value.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var user in type.Value.EnumerateObject())
                {
                    var (userIdText, receipt) = (user.Name, user.Value);
                    var threadId = receipt.ValueKind == JsonValueKind.Object && receipt.TryGetProperty("thread_id", out var thread)
                        && thread.ValueKind == JsonValueKind.String ? thread.GetString() : null;
                    var timestamp = receipt.ValueKind == JsonValueKind.Object && receipt.TryGetProperty("ts", out var ts)
                        && ts.ValueKind == JsonValueKind.Number && ts.TryGetInt64(out var milliseconds)
                        && milliseconds is >= 0 and <= MaxUnixTimeMs ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : default;
                    if (threadId is { Length: > 0 } && threadId != "main")
                    {
                        if (userIdText == client.CurrentUser.UserId.Full)
                        {
                            lock (room.TimelineLock)
                                room.ReadState.SetThreadReceipt(threadId, target.Name);
                            continue;
                        }
                        if (type.Name != "m.read" || !UserId.TryParse(userIdText, out var threadUserId) || threadUserId == null)
                            continue;
                        threadOthers ??= new Dictionary<string, Dictionary<string, ReadReceipt>>(StringComparer.Ordinal);
                        if (!threadOthers.TryGetValue(threadId, out var perUser))
                        {
                            perUser = room.GetThreadReadReceipts(threadId).ToDictionary(r => r.User.User.UserId.Full, StringComparer.Ordinal);
                            threadOthers[threadId] = perUser;
                        }
                        if (perUser.TryGetValue(userIdText, out var existingThreadReceipt) && existingThreadReceipt.Timestamp > timestamp)
                            continue;
                        if (existingThreadReceipt?.MessageId == target.Name)
                            continue;
                        perUser[userIdText] = new ReadReceipt(client.GetOrAddUser(client.GetOrAddUser(threadUserId), room), target.Name, timestamp);
                        threadOthersChanged = true;
                        continue;
                    }
                    if (userIdText == client.CurrentUser.UserId.Full)
                    {
                        lock (room.TimelineLock)
                            room.ReadState.SetReceipt(target.Name, timestamp);
                        continue;
                    }
                    if (type.Name != "m.read" || !UserId.TryParse(userIdText, out var userId) || userId == null)
                        continue;
                    othersByUserId ??= room.ReadReceipts.ToDictionary(r => r.User.User.UserId.Full, StringComparer.Ordinal);
                    // A user can have an unthreaded and a main timeline receipt; the newer one counts.
                    if (othersByUserId.TryGetValue(userIdText, out var existing) && existing.Timestamp > timestamp)
                        continue;
                    string messageId;
                    lock (room.TimelineLock)
                        messageId = room.ReadState.MessageAtOrBefore(target.Name) ?? target.Name;
                    if (existing?.MessageId == messageId)
                        continue;
                    othersByUserId[userIdText] = new ReadReceipt(client.GetOrAddUser(client.GetOrAddUser(userId), room), messageId, timestamp);
                    othersChanged = true;
                }
            }
        }
        if (othersChanged)
            room.ReadReceipts = othersByUserId!.Values.ToList();
        if (threadOthersChanged)
        {
            var builder = room.ThreadReadReceiptsByThread.ToBuilder();
            foreach (var (tid, perUser) in threadOthers!)
                builder[tid] = perUser.Values.ToList();
            room.ThreadReadReceiptsByThread = builder.ToImmutable();
        }
    }

    /// <summary>Returns whether the room's members changed.</summary>
    /// <param name="fromTimeline">
    /// Whether the events come from the timeline, where each one is a change. The state section also brings members
    /// the client just didn't know yet.
    /// </param>
    private bool HandleStateReceived(MatrixId roomId, List<RoomEvent> events, bool fromTimeline,
        HashSet<(Room Room, MatrixId UserId)>? knockCandidates = null)
    {
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentNullException.ThrowIfNull(events, nameof(events));
        var room = client.GetOrAddRoom(roomId);
        var membersChanged = false;

        foreach (var e in events)
        {
            if (e?.StateKey == null)
            {
                var reason = e == null ? "Expected a state event object." : "State event needs a state_key string.";
                client.ReportMalformedEvent(reason, IssueDetails.FromEvent(e), room, e?.EventId);
                continue;
            }
            if (string.IsNullOrEmpty(e.Type) || string.IsNullOrEmpty(e.EventId) || e.Content is not { ValueKind: JsonValueKind.Object })
            {
                var reason = string.IsNullOrEmpty(e.Type) ? "State event needs a non-empty type."
                    : string.IsNullOrEmpty(e.EventId) ? "State event needs a non-empty event_id."
                    : "State event needs a content object.";
                client.ReportMalformedEvent(reason, IssueDetails.FromEvent(e), room, e.EventId);
                continue;
            }

            try
            {
                var stateEvent = new RoomStateEvent(e);
                membersChanged |= ApplyStateEvent(room, e, fromTimeline, knockCandidates);
                lock (room)
                    room.StateEventsMap = room.StateEventsMap.SetItem((e.Type, e.StateKey), stateEvent);
            }
            catch (Exception ex) when (MatrixClient.IsEventError(ex))
            {
                var reason = ex switch
                {
                    ArgumentOutOfRangeException { ParamName: "milliseconds" } => "State event has an out-of-range origin_server_ts.",
                    JsonException when e.Type == "m.room.member" => "Invalid membership content or member state_key.",
                    JsonException when e.Type == "m.room.encryption" => "Room encryption event needs a valid algorithm string.",
                    JsonException => "Could not read the state event content.",
                    _ => "Could not apply the room state event."
                };
                client.ReportMalformedEvent(reason, IssueDetails.FromEvent(e), room, e.EventId, ex);
            }
        }
        return membersChanged;
    }

    /// <summary>Returns whether the room's members changed.</summary>
    private bool ApplyStateEvent(Room room, RoomEvent e, bool fromTimeline, HashSet<(Room Room, MatrixId UserId)>? knockCandidates = null)
    {
        switch (e.Type)
        {
            case "m.room.member":
                return HandleRoomMemberEvent(room, e, fromTimeline, knockCandidates);
            case "m.room.name" when e.StateKey == "":
                var name = client.ParseContent<RoomNameContent>(e.Content!.Value)?.Name;
                lock (room)
                    room.Name = string.IsNullOrWhiteSpace(name) ? null : name;
                break;
            case "m.room.topic" when e.StateKey == "":
                var topic = client.ParseContent<RoomTopicContent>(e.Content!.Value)?.Topic;
                lock (room)
                    room.Topic = string.IsNullOrWhiteSpace(topic) ? null : topic;
                break;
            case "m.room.avatar" when e.StateKey == "":
                var url = client.ParseContent<RoomAvatarContent>(e.Content!.Value)?.Url;
                lock (room)
                    room.AvatarUrl = string.IsNullOrWhiteSpace(url) ? null : url;
                break;
            case "m.room.canonical_alias" when e.StateKey == "":
                var parsed = client.ParseContent<CanonicalAliasContent>(e.Content!.Value);
                RoomAlias.TryParse(parsed?.Alias, out MatrixId? alias);
                IReadOnlyList<MatrixId> altAliases = parsed?.AltAliases?
                    .Select(a => RoomAlias.TryParse(a, out MatrixId? id) ? id : null)
                    .Where(id => id != null)
                    .Select(id => id!)
                    .ToList() ?? [];
                lock (room)
                {
                    room.CanonicalAlias = alias;
                    room.AltAliases = altAliases;
                }
                break;
            case "m.room.encryption" when e.StateKey == "":
                if (e.Unsigned?.RedactedBecause != null)
                {
                    lock (room)
                        room.HasEncryptionState = true;
                }
                else
                    HandleRoomEncryptionEvent(room, e.Content!.Value);
                break;
            case "m.room.create" when e.StateKey == "":
                // The room type is set at creation and never changes.
                if (IsSpaceType(e.Content!.Value) && !room.IsSpace)
                {
                    lock (room)
                        room.IsSpace = true;
                }
                break;
            case "m.space.child":
                // Read from Room.StateEvents after the sync, see UpdateSpaceLinks.
                break;
            case "m.room.power_levels":
                // Room.PowerLevels reads it from Room.StateEvents.
                break;
            case "m.room.tombstone":
                // Read from Room.StateEvents after the sync, see UpdateReplacedRooms.
                break;
            case "m.room.history_visibility":
                // Room.HistoryVisibility reads it from Room.StateEvents.
                break;
            case "m.room.join_rules":
                // Room.JoinRule reads it from Room.StateEvents.
                break;
            case "m.room.pinned_events":
                // Room.PinnedMessageIds reads it from Room.StateEvents.
                break;
            default:
                // Room.StateEvents keeps the raw content of every state event.
                Diagnostics.ReportUnhandled(client.Logger, UnhandledKind.StateEvent, e.Type, e);
                break;
        }
        return false;
    }

    private static readonly JsonElement EmptyJsonObject = JsonDocument.Parse("{}").RootElement.Clone();

    private static readonly HashSet<string> PowerLevelKeptKeys =
    [
        "ban", "events", "events_default", "invite", "kick", "redact", "state_default", "users", "users_default"
    ];

    /// <summary>
    /// Applies a redaction targeting a current state event of the room. Returns true if the target matched a stored
    /// state event, even when redaction kept all of its keys.
    /// </summary>
    private bool RedactStateEvent(Room room, string targetEventId, out bool membersChanged)
    {
        membersChanged = false;
        var stateEvent = room.StateEvents.Values.FirstOrDefault(ev => ev.EventId == targetEventId);
        if (stateEvent == null)
            return false;

        if (RedactStateContent(stateEvent.Type, stateEvent.Content) is not { } redactedContent)
            return true;

        var redacted = new RoomStateEvent(stateEvent, redactedContent);
        lock (room)
        {
            room.StateEventsMap = room.StateEventsMap.SetItem((stateEvent.Type, stateEvent.StateKey), redacted);
        }

        if (stateEvent.Type is not ("m.room.member" or "m.room.name" or "m.room.topic" or "m.room.avatar" or "m.room.canonical_alias"))
            return true;

        try
        {
            membersChanged = ApplyStateEvent(room, new RoomEvent
            {
                Type = stateEvent.Type,
                StateKey = stateEvent.StateKey,
                EventId = stateEvent.EventId,
                Sender = stateEvent.Sender,
                OriginServerTs = stateEvent.Timestamp.ToUnixTimeMilliseconds(),
                Content = redactedContent
            }, fromTimeline: false);
        }
        catch (Exception ex) when (MatrixClient.IsEventError(ex))
        {
            client.Logger.LogWarning(ex, "Could not apply redacted state event {Type} in room {RoomId}.", stateEvent.Type, room.RoomId.Full);
        }
        return true;
    }

    /// <summary>
    /// Strips a state event's content like the server does on redaction (room versions 11 and 12).
    /// Returns null when nothing was stripped.
    /// </summary>
    private static JsonElement? RedactStateContent(string eventType, JsonElement content)
    {
        if (eventType == "m.room.create" || content.ValueKind != JsonValueKind.Object)
            return null;

        var hasAny = false;
        var stripped = false;
        JsonObject? kept = null;

        foreach (var prop in content.EnumerateObject())
        {
            hasAny = true;
            if (eventType == "m.room.member" && prop.Name == "third_party_invite")
            {
                if (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.TryGetProperty("signed", out var signed))
                {
                    kept ??= [];
                    kept["third_party_invite"] = new JsonObject { ["signed"] = JsonNode.Parse(signed.GetRawText()) };
                    if (prop.Value.EnumerateObject().Count() > 1)
                        stripped = true;
                }
                else
                    stripped = true;
                continue;
            }
            var keep = eventType switch
            {
                "m.room.member" => prop.Name is "membership" or "join_authorised_via_users_server",
                "m.room.join_rules" => prop.Name is "join_rule" or "allow",
                "m.room.power_levels" => PowerLevelKeptKeys.Contains(prop.Name),
                "m.room.history_visibility" => prop.Name == "history_visibility",
                _ => false
            };
            if (keep)
            {
                kept ??= [];
                kept[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            }
            else
                stripped = true;
        }

        if (!hasAny || !stripped)
            return null;
        return kept == null ? EmptyJsonObject : JsonSerializer.SerializeToElement(kept);
    }

    /// <summary>Who removed the current user from a room they left, from their member event in the leave section. Null if they left by themselves.</summary>
    private RoomRemoval? ReadRemoval(Room room, JsonElement leftRoom)
    {
        var ownId = client.CurrentUser.UserId.Full;
        RoomEvent? memberEvent = null;
        // The timeline holds the newest events; the state section the state before them.
        foreach (var section in (string[])["state", "timeline"])
        {
            if (leftRoom.ValueKind != JsonValueKind.Object || !leftRoom.TryGetProperty(section, out var part)
                || part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var e in events.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    && type.GetString() == "m.room.member" && e.TryGetProperty("state_key", out var stateKey)
                    && stateKey.ValueKind == JsonValueKind.String && stateKey.GetString() == ownId)
                {
                    try
                    {
                        memberEvent = e.Deserialize<RoomEvent>();
                    }
                    catch (JsonException ex)
                    {
                        client.ReportMalformedEvent("Could not read the membership event for a room we left.", IssueDetails.FromJson(e), room, exception: ex);
                    }
                }
            }
        }
        if (memberEvent?.Content is not { ValueKind: JsonValueKind.Object } content || memberEvent.Sender == ownId
            || !UserId.TryParse(memberEvent.Sender, out var senderId) || senderId == null)
            return null;
        var isBanned = content.TryGetProperty("membership", out var membership) && membership.ValueKind == JsonValueKind.String
            && membership.GetString() == "ban";
        return new RoomRemoval(client.GetOrAddUser(client.GetOrAddUser(senderId), room), Room.ReadReason(content), isBanned);
    }

    /// <summary>Returns whether this changed the room's members, see <see cref="HandleStateReceived"/>.</summary>
    private bool HandleRoomMemberEvent(Room room, RoomEvent e, bool fromTimeline, HashSet<(Room Room, MatrixId UserId)>? knockCandidates)
    {
        var roomMember = client.ParseContent<RoomMemberContent>((JsonElement)e.Content!);
        if (roomMember == null || !Enum.IsDefined(roomMember.Membership))
            throw new JsonException("Invalid membership.");
        var userIdStr = e.StateKey ?? e.Sender;
        if (!UserId.TryParse(userIdStr, out MatrixId? userId) || userId == null)
            throw new JsonException("Invalid membership state key.");
        var wasKnown = room.Users.TryGetValue(userId, out var known) && known.Membership != null;
        var user = client.GetOrAddUser(userId);
        RoomUser? roomUser = client.GetOrAddUser(user, room);
        client.Encryption?.OnMembershipChanged(room.RoomId.Full, roomMember.Membership);

        var changed = roomUser.RoomName != roomMember.DisplayName || roomUser.AvatarUrl != roomMember.AvatarUrl ||
            roomUser.Membership != roomMember.Membership;
        // A profile change reaches us as new member events in every room. A name for one room looks the same.
        if (wasKnown && user == client.CurrentUser && (roomUser.RoomName != roomMember.DisplayName || roomUser.AvatarUrl != roomMember.AvatarUrl))
            _ownMemberChanged = true;
        if (changed)
        {
            lock (roomUser)
            {
                roomUser.RoomName = roomMember.DisplayName;
                roomUser.AvatarUrl = roomMember.AvatarUrl;
                roomUser.Membership = roomMember.Membership;
            }
        }

        if (roomMember.Membership == Membership.Knock)
        {
            if (user != client.CurrentUser)
                knockCandidates?.Add((room, userId));
        }
        else
        {
            _deliveredJoinRequests.Remove((room.RoomId.Full, userId.Full));
        }

        // A lazy-loaded sender usually just fills a gap. A direct partner, pending request or encryption
        // warning matters to the room even when this is the first member event we've seen for that user.
        return fromTimeline || changed && (wasKnown || room.IsDirect || roomMember.Membership == Membership.Knock || user.EncryptionNotice != null);
    }

    /// <summary>
    /// Adds members loaded with <see cref="Room.GetMembersAsync"/> or with a history page. Members the client already
    /// knows stay as they are: the sync keeps them current, and the loaded list may be older. A history page shows the
    /// members as they were back then, so it only fills in names and pictures; their membership stays unknown until the
    /// sync or the full member list brings it.
    /// </summary>
    internal bool AddLoadedMembers(Room room, List<RoomEvent> events, bool isCurrentState = true)
    {
        var added = false;
        foreach (var e in events)
        {
            if (e?.Type != "m.room.member" || e.StateKey == null || e.Content is not { ValueKind: JsonValueKind.Object } content ||
                !UserId.TryParse(e.StateKey, out MatrixId? userId) || userId == null)
                continue;
            if (room.Users.TryGetValue(userId, out var known) && known.Membership != null)
                continue;
            RoomMemberContent? member;
            try
            {
                member = client.ParseContent<RoomMemberContent>(content);
            }
            catch (JsonException ex)
            {
                client.ReportMalformedEvent("Could not read the room member content.", IssueDetails.FromEvent(e), room, e.EventId, ex);
                continue;
            }
            if (member == null || !Enum.IsDefined(member.Membership))
            {
                client.ReportMalformedEvent("Room member event has an invalid membership value.", IssueDetails.FromEvent(e), room, e.EventId);
                continue;
            }
            var roomUser = client.GetOrAddUser(client.GetOrAddUser(userId), room);
            lock (roomUser)
            {
                // Sync may have filled in the current membership while we parsed the older event.
                if (roomUser.Membership != null)
                    continue;
                roomUser.RoomName = member.DisplayName;
                roomUser.AvatarUrl = member.AvatarUrl;
                if (isCurrentState)
                {
                    roomUser.Membership = member.Membership;
                    added = true;
                }
            }
            if (isCurrentState && !string.IsNullOrEmpty(e.EventId))
            {
                // Keeps who changed the membership and why, for the list of banned users.
                try
                {
                    var stateEvent = new RoomStateEvent(e);
                    lock (room)
                    {
                        if (!room.StateEventsMap.ContainsKey((e.Type, e.StateKey)))
                            room.StateEventsMap = room.StateEventsMap.SetItem((e.Type, e.StateKey), stateEvent);
                    }
                }
                catch (Exception ex) when (MatrixClient.IsEventError(ex))
                {
                    client.ReportMalformedEvent("Could not store the member state event.", IssueDetails.FromEvent(e), room, e.EventId, ex);
                }
            }
        }
        return added;
    }

    private void HandleInviteEncryptionState(string roomIdString, List<StrippedStateEvent>? events)
    {
        if (events is null || !RoomId.TryParse(roomIdString, out var roomId) || roomId == null)
            return;

        foreach (var ev in events)
        {
            if (ev?.Type != "m.room.encryption" || ev.StateKey != "")
                continue;

            var room = client.GetOrAddRoom(roomId);
            try
            {
                HandleRoomEncryptionEvent(room, ev.Content);
            }
            catch (Exception ex) when (MatrixClient.IsEventError(ex))
            {
                client.ReportMalformedEvent("Could not read the encryption algorithm from stripped room state.", IssueDetails.FromEvent(ev), room, exception: ex);
            }
        }
    }

    private void UpdateKnockedRooms(SyncRooms? rooms, List<Update> updates)
    {
        var current = client.KnockedRoomsById;
        var updated = _hasSynced ? current : ImmutableDictionary<string, KnockedRoom>.Empty.WithComparers(StringComparer.Ordinal);
        if (_hasSynced && rooms != null)
        {
            foreach (var id in (rooms.Joined?.Keys ?? Enumerable.Empty<string>())
                .Concat(rooms.Invites?.Keys ?? Enumerable.Empty<string>())
                .Concat(rooms.Leaves?.Keys ?? Enumerable.Empty<string>()))
            {
                updated = updated.Remove(id);
            }
        }

        if (rooms?.Knocks is { } knocks)
        {
            foreach (var (roomIdString, knockedRoom) in knocks)
            {
                HandleInviteEncryptionState(roomIdString, knockedRoom?.KnockState?.Events);
                if (ReadKnockedRoom(roomIdString, knockedRoom, updated.GetValueOrDefault(roomIdString)) is { } entry)
                    updated = updated.SetItem(entry.RoomId.Full, entry);
            }
        }

        var changed = current.Count != updated.Count || updated.Any(pair => !current.TryGetValue(pair.Key, out var existing) || !existing.HasSameInfoAs(pair.Value));
        if (!changed)
            return;
        client.KnockedRoomsById = updated;
        if (_hasSynced)
            updates.Add(new KnockedRoomsChanged());
    }

    private KnockedRoom? ReadKnockedRoom(string roomIdString, SyncKnockedRoom? knockedRoom, KnockedRoom? existing)
    {
        if (!RoomId.TryParse(roomIdString, out var roomId) || roomId == null)
        {
            client.Logger.LogWarning("Received knocked room with invalid ID: {RoomId}", roomIdString);
            return null;
        }
        var events = knockedRoom?.KnockState?.Events?.Where(e => e != null).ToList() ?? [];
        T? Parse<T>(StrippedStateEvent e) where T : class
        {
            try
            {
                return client.ParseContent<T>(e.Content);
            }
            catch (Exception ex) when (MatrixClient.IsEventError(ex))
            {
                client.ReportMalformedEvent("Could not read a knock state event.", IssueDetails.FromEvent(e), exception: ex);
                return null;
            }
        }
        StrippedStateEvent? RoomState(string type) => events.FirstOrDefault(e => e.Type == type && e.StateKey == "");

        var name = RoomState("m.room.name") is { } nameEvent ? Parse<RoomNameContent>(nameEvent)?.Name : existing?.Name;
        var topic = RoomState("m.room.topic") is { } topicEvent ? Parse<RoomTopicContent>(topicEvent)?.Topic : existing?.Topic;
        var avatarUrl = RoomState("m.room.avatar") is { } avatarEvent ? Parse<RoomAvatarContent>(avatarEvent)?.Url : existing?.AvatarUrl;
        var alias = existing?.CanonicalAlias;
        if (RoomState("m.room.canonical_alias") is { } aliasEvent)
            RoomAlias.TryParse(Parse<CanonicalAliasContent>(aliasEvent)?.Alias, out alias);
        var isEncrypted = client.IsRoomEncrypted(roomId) || existing?.IsEncrypted == true;
        var isSpace = RoomState("m.room.create") is { } createEvent ? IsSpaceType(createEvent.Content) : existing?.IsSpace == true;

        return new KnockedRoom(client, roomId,
            name: string.IsNullOrWhiteSpace(name) ? null : name,
            topic: string.IsNullOrWhiteSpace(topic) ? null : topic,
            avatarUrl: string.IsNullOrWhiteSpace(avatarUrl) ? null : avatarUrl,
            canonicalAlias: alias,
            isEncrypted: isEncrypted,
            isSpace: isSpace);
    }

    /// <summary>
    /// Lazy-loaded member syncs omit older knocks, so on the first sync we load pending knocks for rooms where the
    /// current user can moderate them.
    /// </summary>
    private async Task LoadPendingKnockRequestsAsync(HashSet<(Room Room, MatrixId UserId)> knockCandidates, CancellationToken cancellationToken)
    {
        var ownId = client.CurrentUser.UserId;
        foreach (var room in client.KnownRooms.Values)
        {
            if (!room.IsJoined || room.JoinRule is not (JoinRule.Knock or JoinRule.KnockRestricted))
                continue;
            var permissions = room.Permissions;
            if (!permissions.Invite || room.PowerLevels.GetLevel(ownId) < room.PowerLevels.Kick)
                continue;
            try
            {
                var response = await Http.MatrixHelper.GetMembersByMembershipAsync(client.HttpClientParameters, room.RoomId, "knock", cancellationToken)
                    .ConfigureAwait(false);
                var chunk = response.Chunk ?? [];
                AddLoadedMembers(room, chunk, isCurrentState: true);
                foreach (var e in chunk)
                {
                    if (e?.Type == "m.room.member" && e.StateKey != null && UserId.TryParse(e.StateKey, out var userId) && userId != null &&
                        userId != client.CurrentUser.UserId)
                        knockCandidates.Add((room, userId));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                client.Logger.LogWarning(ex, "Couldn't load pending join requests for room {RoomId}.", room.RoomId.Full);
            }
        }
    }

    private void AddJoinRequests(HashSet<(Room Room, MatrixId UserId)> knockCandidates, List<Update> updates)
    {
        foreach (var (room, userId) in knockCandidates)
        {
            if (!room.IsJoined || client.IsIgnored(userId))
                continue;
            if (!room.Users.TryGetValue(userId, out var member) || member.Membership != Membership.Knock)
                continue;
            var permissions = room.Permissions;
            if (!permissions.Invite || !permissions.CanKick(userId))
                continue;
            var stateEvent = room.StateEvents.GetValueOrDefault(("m.room.member", userId.Full));
            var eventId = stateEvent?.EventId;
            var key = (room.RoomId.Full, userId.Full);
            if (_deliveredJoinRequests.TryGetValue(key, out var deliveredEventId) && deliveredEventId == eventId)
                continue;
            _deliveredJoinRequests[key] = eventId;
            var reason = stateEvent == null ? null : Room.ReadReason(stateEvent.Content);
            var request = new JoinRequest(room, member, reason);
            client.Logger.LogInformation("Received {JoinRequest}", request);
            updates.Add((Request)request);
        }
    }

    /// <summary>Reads the invite preview. Returns null when it doesn't hold the invite itself, so nobody can be named as inviter.</summary>
    private RoomInvite? ReadInvite(string roomIdString, SyncInvitedRoom? invitedRoom)
    {
        if (!RoomId.TryParse(roomIdString, out var roomId) || roomId == null)
        {
            client.Logger.LogWarning("Received invite for room with invalid ID: {RoomId}", roomIdString);
            return null;
        }

        var events = invitedRoom?.InviteState?.Events?.Where(e => e != null).ToList() ?? [];
        T? Parse<T>(StrippedStateEvent e) where T : class
        {
            try
            {
                return client.ParseContent<T>(e.Content);
            }
            catch (Exception ex) when (MatrixClient.IsEventError(ex))
            {
                client.ReportMalformedEvent("Could not read an invite state event.", IssueDetails.FromEvent(e), exception: ex);
                return null;
            }
        }
        StrippedStateEvent? RoomState(string type) => events.FirstOrDefault(e => e.Type == type && e.StateKey == "");

        var ownMember = events.FirstOrDefault(e => e.Type == "m.room.member" && e.StateKey == client.CurrentUser.UserId.Full);
        if (ownMember == null || !UserId.TryParse(ownMember.Sender, out var inviterId) || inviterId == null)
        {
            client.Logger.LogWarning("The invite to room {RoomId} doesn't say who sent it. Ignoring it.", roomId.Full);
            return null;
        }
        if (Parse<RoomMemberContent>(ownMember) is not { } membership)
            return null;
        var inviter = new RoomUser(client.GetOrAddUser(inviterId));
        if (events.FirstOrDefault(e => e.Type == "m.room.member" && e.StateKey == inviterId.Full) is { } inviterMember &&
            Parse<RoomMemberContent>(inviterMember) is { } inviterContent)
        {
            inviter.RoomName = string.IsNullOrWhiteSpace(inviterContent.DisplayName) ? null : inviterContent.DisplayName;
            inviter.AvatarUrl = inviterContent.AvatarUrl;
        }

        foreach (var e in events)
        {
            if (e.Type is not ("m.room.member" or "m.room.encryption" or "m.room.name" or "m.room.topic" or "m.room.avatar" or "m.room.canonical_alias" or "m.room.create" or "m.room.join_rules"))
                Diagnostics.ReportUnhandled(client.Logger, UnhandledKind.InviteStateEvent, e.Type, e);
        }

        var name = RoomState("m.room.name") is { } nameEvent ? Parse<RoomNameContent>(nameEvent)?.Name : null;
        var topic = RoomState("m.room.topic") is { } topicEvent ? Parse<RoomTopicContent>(topicEvent)?.Topic : null;
        var avatarUrl = RoomState("m.room.avatar") is { } avatarEvent ? Parse<RoomAvatarContent>(avatarEvent)?.Url : null;
        MatrixId? alias = null;
        if (RoomState("m.room.canonical_alias") is { } aliasEvent)
            RoomAlias.TryParse(Parse<CanonicalAliasContent>(aliasEvent)?.Alias, out alias);

        var invite = new RoomInvite(client, roomId, inviter,
            name: string.IsNullOrWhiteSpace(name) ? null : name,
            topic: string.IsNullOrWhiteSpace(topic) ? null : topic,
            avatarUrl: string.IsNullOrWhiteSpace(avatarUrl) ? null : avatarUrl,
            canonicalAlias: alias,
            isDirect: membership.IsDirect?.ValueKind == JsonValueKind.True,
            isEncrypted: client.IsRoomEncrypted(roomId),
            isSpace: RoomState("m.room.create") is { } createEvent && IsSpaceType(createEvent.Content));
        client.Logger.LogInformation("Received {Invite}", invite);
        return invite;
    }

    // The snapshot's state precedes its timeline. Apply changes to that state, but leave messages and
    // pagination to the sync from the saved position. Caching a missed message here would suppress it there.
    private void RestoreTimelineState(Room room, SyncTimeline timeline, HashSet<(Room Room, MatrixId UserId)> knockCandidates)
    {
        foreach (var e in timeline.Events ?? [])
        {
            if (e?.StateKey != null)
                HandleStateReceived(room.RoomId, [e], fromTimeline: false, knockCandidates);
            else if (e?.Type == "m.room.redaction")
            {
                try
                {
                    if (client.EventReader.ReadEntry(room, e, live: false) is RedactionEntry redaction)
                        RedactStateEvent(room, redaction.TargetId, out _);
                }
                catch (Exception ex) when (MatrixClient.IsEventError(ex))
                {
                    client.ReportMalformedEvent("Could not restore a redaction from the timeline.", IssueDetails.FromEvent(e), room, e.EventId, ex);
                }
            }
        }
    }

    /// <summary>Returns whether the room's members changed.</summary>
    private bool HandleTimelineReceived(MatrixId roomId, SyncTimeline timeline, List<Update> updates,
        HashSet<(Room Room, MatrixId UserId)>? knockCandidates = null,
        List<(Room Room, RoomEvent Event)>? verificationEvents = null)
    {
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        var room = client.GetOrAddRoom(roomId);
        var membersChanged = false;

        lock (room.TimelineLock)
        {
            var cache = room.Cache;
            // A limited timeline skipped events since the previous sync. The cache holds no gaps, so it starts over,
            // and a history walk crosses the gap.
            if (timeline.Limited == true)
            {
                cache.Clear();
                room.ReadState.Clear();
                updates.Add(new RoomChanged(room, RoomChange.MessagesSkipped));
            }
            var wasEmpty = cache.IsEmpty;
            foreach (var e in timeline.Events ?? [])
            {
                if (e == null)
                {
                    client.Logger.LogWarning("Received null timeline event in room {RoomId}.", roomId.Full);
                    continue;
                }
                var isOwn = e.Sender == client.CurrentUser.UserId.Full;
                var isMessage = false;
                var isThreadReply = false;
                try
                {
                    // The presence of state_key (including "") identifies state, not
                    // a hardcoded list of event types. State precedes message dispatch.
                    if (e.StateKey != null)
                        membersChanged |= HandleStateReceived(roomId, [e], fromTimeline: true, knockCandidates);
                    else if (!string.IsNullOrEmpty(e.EventId) && !cache.Contains(e.EventId) &&
                             client.EventReader.ReadEntry(room, e, live: true, verificationEvents) is { } entry)
                    {
                        if (entry is RedactionEntry redaction && RedactStateEvent(room, redaction.TargetId, out var stateMembersChanged))
                            membersChanged |= stateMembersChanged;
                        else
                        {
                            AddLiveEntry(room, entry, updates);
                            isMessage = entry is MessageEntry { IsDeleted: false };
                            isThreadReply = entry is MessageEntry { ThreadRootId: not null };
                        }
                    }
                }
                catch (Exception ex) when (MatrixClient.IsEventError(ex))
                {
                    client.EventReader.ReportInvalidEntry(room, e, ex);
                    continue;
                }
                if (!string.IsNullOrEmpty(e.EventId))
                    room.ReadState.Add(e.EventId, isOwn, isMessage, isThreadReply);
            }
            // History walks continue from the first events the sync delivers for a room.
            if (wasEmpty)
                cache.OlderToken = timeline.PrevBatch;
            cache.Trim();
        }
        return membersChanged;
    }

    /// <summary>Adds an event from the sync to the room's cache and reports what it changed.</summary>
    private void AddLiveEntry(Room room, TimelineEntry entry, List<Update> updates)
    {
        var cache = room.Cache;
        var redacted = entry is RedactionEntry redaction ? cache.Find(redaction.TargetId) : null;
        var targetId = entry switch
        {
            EditEntry edit => edit.TargetId,
            ReactionEntry reaction => reaction.TargetId,
            RedactionEntry => redacted switch
            {
                MessageEntry message => message.EventId,
                EditEntry edit => edit.TargetId,
                ReactionEntry reaction => reaction.TargetId,
                _ => null,
            },
            _ => null,
        };
        var target = targetId == null ? null : cache.FindMessage(targetId);
        var before = target == null ? null : cache.Build(target);
        cache.Append(entry);

        if (entry is MessageEntry newMessage)
        {
            // A message deleted before we saw it never comes out as new. History shows where it was.
            if (newMessage.IsDeleted)
                return;
            updates.Add(new NewMessage(cache.Build(newMessage)));
            AddThreadChange(room, newMessage, updates);
            return;
        }
        if (targetId == null)
        {
            client.Logger.LogDebug("Event {EventId} in room {RoomId} deletes an event the client never saw.", entry.EventId, room.RoomId.Full);
            return;
        }
        if (target == null || before == null)
        {
            // Edits and reactions of edits or reactions aren't changes to a message.
            if (cache.Find(targetId) != null)
                return;
            // Without the message, the client can't tell whether the change took effect. It reports it anyway.
            MessageChange? unknownChange = entry switch
            {
                EditEntry => MessageChange.Edited,
                ReactionEntry => MessageChange.Reactions,
                RedactionEntry when redacted is EditEntry => MessageChange.Edited,
                RedactionEntry when redacted is ReactionEntry => MessageChange.Reactions,
                _ => null,
            };
            if (unknownChange != null)
                updates.Add(new MessageChanged(new MessageReference(room, targetId), null, unknownChange.Value));
            return;
        }

        if (entry is EditEntry editEntry && !TimelineCache.IsValidEdit(target, editEntry))
        {
            client.Logger.LogDebug("Ignoring invalid edit {EventId} of message {TargetId} in room {RoomId}.", editEntry.EventId, target.EventId, room.RoomId.Full);
            return;
        }
        var after = cache.Build(target);
        MessageChange? change = entry switch
        {
            EditEntry or RedactionEntry when redacted is not MessageEntry && after.CurrentEditId != before.CurrentEditId => MessageChange.Edited,
            ReactionEntry reaction when !before.HasReaction(reaction.Key, reaction.User) && after.HasReaction(reaction.Key, reaction.User) => MessageChange.Reactions,
            RedactionEntry when redacted is MessageEntry && !before.IsDeleted => MessageChange.Deleted,
            RedactionEntry when redacted is ReactionEntry reaction && before.HasReaction(reaction.Key, reaction.User) && !after.HasReaction(reaction.Key, reaction.User) => MessageChange.Reactions,
            _ => null,
        };
        if (change == null)
            return;
        updates.Add(new MessageChanged(new MessageReference(room, target.EventId), after, change.Value));
        if (change != MessageChange.Reactions)
            AddThreadChange(room, target, updates);
    }

    /// <summary>Reports the thread root as changed when one of its replies was added, edited or deleted.</summary>
    private static void AddThreadChange(Room room, MessageEntry reply, List<Update> updates)
    {
        if (reply.ThreadRootId is not { } rootId)
            return;
        var root = room.Cache.FindMessage(rootId);
        updates.Add(new MessageChanged(new MessageReference(room, rootId), root == null ? null : room.Cache.Build(root), MessageChange.Thread));
    }

    private void HandleRoomEncryptionEvent(Room room, JsonElement content)
    {
        var encryptionEvent = client.ParseContent<RoomEncryptionContent>(content);
        if (string.IsNullOrWhiteSpace(encryptionEvent?.Algorithm))
            throw new JsonException("Missing encryption algorithm.");

        lock (room)
        {
            room.Encryption = new RoomEncryption(encryptionEvent.Algorithm);
        }
        if (encryptionEvent.Algorithm != "m.megolm.v1.aes-sha2")
            client.Logger.LogWarning("Received unknown encryption algorithm {Algorithm} in room {RoomId}.", encryptionEvent.Algorithm, room.RoomId.Full);
    }

    private void HandleAccountDataReceived(MatrixId? roomId, List<BasicEvent> accountData, List<Update> updates)
    {
        var kind = roomId == null ? UnhandledKind.AccountData : UnhandledKind.RoomAccountData;
        foreach (var ev in accountData)
        {
            if (ev == null)
                continue;
            try
            {
                // Element writes the unstable name of MSC3230.
                if (roomId != null && ev.Type is "m.space_order" or "org.matrix.msc3230.space_order")
                {
                    var room = client.GetOrAddRoom(roomId);
                    var order = ev.Content is { ValueKind: JsonValueKind.Object } content && content.TryGetProperty("order", out var value)
                        ? ReadOrder(value) : null;
                    lock (room)
                        room.SpaceOrder = order;
                    continue;
                }
                if (roomId != null && ev.Type == "m.tag")
                {
                    var room = client.GetOrAddRoom(roomId);
                    JsonElement? tags = ev.Content is { ValueKind: JsonValueKind.Object } content && content.TryGetProperty("tags", out var value) &&
                        value.ValueKind == JsonValueKind.Object ? value : null;
                    lock (room)
                    {
                        room.HasFavouriteTag = tags?.TryGetProperty("m.favourite", out _) == true;
                        room.HasLowPriorityTag = tags?.TryGetProperty("m.lowpriority", out _) == true;
                        room.IsServerNoticeRoom = tags?.TryGetProperty("m.server_notice", out _) == true;
                    }
                    continue;
                }
                if (roomId == null && ev.Type == "m.direct")
                {
                    client.DirectRooms = ReadDirectRooms(ev.Content);
                    continue;
                }
                if (roomId == null && ev.Type == "m.push_rules")
                {
                    client.PushRules = PushRules.Read(ev.Content);
                    if (_hasSynced)
                        updates.Add(new NotificationSettingsChanged());
                    continue;
                }
                if (roomId == null && ev.Type == "m.ignored_user_list")
                {
                    // Our own changes are applied already, so only those from other apps differ.
                    var ignored = ReadIgnoredUsers(ev.Content);
                    if (!ignored.SetEquals(client.IgnoredUserIds))
                    {
                        client.IgnoredUserIds = ignored;
                        if (_hasSynced)
                            updates.Add(new IgnoredUsersChanged());
                    }
                    continue;
                }
                if (roomId == null && ev.Type == "m.invite_permission_config")
                {
                    // Our own changes are applied already, so only those from other apps differ.
                    var blocked = ev.Content is { ValueKind: JsonValueKind.Object } root &&
                        root.TryGetProperty("default_action", out var action) &&
                        action.ValueKind == JsonValueKind.String &&
                        action.GetString() == "block";
                    if (blocked != client.InvitesBlocked)
                    {
                        client.InvitesBlocked = blocked;
                        if (_hasSynced)
                            updates.Add(new InvitesBlockedChanged());
                    }
                    continue;
                }
                Diagnostics.ReportUnhandled(client.Logger, kind, ev.Type, ev);
            }
            catch (Exception ex) when (MatrixClient.IsEventError(ex))
            {
                client.ReportMalformedEvent("Could not read the account data event.", IssueDetails.FromEvent(ev),
                    roomId == null ? null : client.GetOrAddRoom(roomId), exception: ex);
            }
        }
    }

    /// <summary>Room IDs by user ID. Entries that aren't lists of strings are skipped.</summary>
    private static ImmutableDictionary<MatrixId, ImmutableList<string>> ReadDirectRooms(JsonElement? content)
    {
        var directRooms = ImmutableDictionary.CreateBuilder<MatrixId, ImmutableList<string>>();
        if (content is not { ValueKind: JsonValueKind.Object } users)
            return directRooms.ToImmutable();
        foreach (var user in users.EnumerateObject())
        {
            if (user.Value.ValueKind != JsonValueKind.Array || !UserId.TryParse(user.Name, out var userId) || userId == null)
                continue;
            directRooms[userId] = [.. user.Value.EnumerateArray()
                .Where(roomId => roomId.ValueKind == JsonValueKind.String).Select(roomId => roomId.GetString()!)];
        }
        return directRooms.ToImmutable();
    }

    /// <summary>
    /// Sets <see cref="Room.IsDirect"/> from m.direct. Rooms joined or left in this sync already got their own update.
    /// </summary>
    private void UpdateDirectRooms(HashSet<Room> joinedOrLeft, List<Update> updates)
    {
        Dictionary<string, MatrixId?> directUsers = new(StringComparer.Ordinal);
        foreach (var (userId, roomIds) in client.DirectRooms)
        {
            foreach (var id in roomIds)
            {
                if (!directUsers.TryAdd(id, userId) && directUsers[id] != userId)
                    directUsers[id] = null;
            }
        }
        foreach (var room in client.KnownRooms.Values)
        {
            var isDirect = directUsers.TryGetValue(room.RoomId.Full, out var partner) && !room.IsSpace;
            if (!isDirect)
                partner = null;
            if (isDirect == room.IsDirect && partner == room.DirectUserId)
                continue;
            lock (room)
            {
                room.IsDirect = isDirect;
                room.DirectUserId = partner;
            }
            if (_hasSynced && room.IsJoined && !joinedOrLeft.Contains(room))
                updates.Add(new RoomChanged(room, RoomChange.Direct));
        }
    }
}
