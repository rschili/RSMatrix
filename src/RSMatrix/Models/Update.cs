namespace RSMatrix.Models;

/// <summary>Everything the client receives, as one of a few small records.</summary>
public union Update(NewMessage, MessageChanged, RoomChanged, SpaceChanged, PresenceChanged, ProfileChanged, IgnoredUsersChanged, InvitesBlockedChanged, NotificationSettingsChanged, KnockedRoomsChanged, Request, ConnectionChanged, EncryptionChanged, ClientIssue);

public sealed record NewMessage(Message Message);

/// <summary>
/// Something changed on a message. This comes for every message, also ones the client doesn't hold. The exception is a
/// deletion of a reaction or an edit the client never saw: the deletion doesn't say which message it belonged to.
/// </summary>
/// <param name="Message">
/// The message right after this change, when the client holds it. Otherwise null, and <see cref="MessageReference.GetAsync"/>
/// loads it.
/// </param>
/// <param name="Change">What changed. Most consumers replace the message they show and don't need it.</param>
public sealed record MessageChanged(MessageReference Reference, Message? Message, MessageChange Change);

/// <summary>
/// The connection to the server was lost or came back. The client starts online and keeps retrying while offline.
/// <see cref="MatrixClient.IsOnline"/> holds the current state.
/// </summary>
/// <param name="Error">Why the connection was lost; null when it came back.</param>
public sealed record ConnectionChanged(bool IsOnline, Exception? Error);

/// <summary>
/// Another client changed the account's encryption keys: it set up encryption or reset it. This device is usually
/// <see cref="EncryptionState.DeviceNotVerified"/> afterwards. <see cref="MatrixClient.EncryptionState"/> holds the new state.
/// Calls on this client, like <see cref="MatrixClient.SetUpEncryptionAsync"/>, don't report it.
/// </summary>
public sealed record EncryptionChanged(EncryptionState State);

public enum MessageChange
{
    Edited,
    Deleted,
    Reactions,
    /// <summary>A thread reply to this message was added, edited or deleted.</summary>
    Thread,
}

/// <summary>
/// Something changed on a room the client is in. <see cref="Room"/> already holds the new values. The first sync of a
/// session fills in all rooms without reporting changes; <see cref="MatrixClient.Rooms"/> lists them.
/// </summary>
/// <param name="Change">What changed. Most consumers redraw the room and don't need it.</param>
public sealed record RoomChanged(Room Room, RoomChange Change);

/// <summary>
/// The presence, status text or <see cref="User.CurrentlyActive"/> of a user changed. <see cref="User"/> already holds the
/// new values. Comes for the current user too, with what others see. Only with <see cref="OptionalUpdates.Presence"/>.
/// </summary>
public sealed record PresenceChanged(User User);

/// <summary>
/// The current user changed their name or picture in another app. <see cref="MatrixClient.CurrentUser"/> already holds the
/// new values. Calls on this client, like <see cref="MatrixClient.SetDisplayNameAsync"/>, don't report it.
/// </summary>
public sealed record ProfileChanged(User User);

/// <summary>
/// Another app changed the users the current user ignores. <see cref="MatrixClient.IgnoredUsers"/> already holds the new
/// list, and messages the client returns follow it; apps load their timelines again. Calls on this client, like
/// <see cref="MatrixClient.IgnoreUserAsync"/>, don't report it.
/// </summary>
public sealed record IgnoredUsersChanged;

/// <summary>
/// Another app changed whether room invites are blocked. <see cref="MatrixClient.InvitesBlocked"/> already holds the
/// new value. Calls on this client, like <see cref="MatrixClient.SetInvitesBlockedAsync"/>, don't report it.
/// </summary>
public sealed record InvitesBlockedChanged;

/// <summary>
/// The user's notification settings changed, in this app or another: <see cref="MatrixClient.NotificationSettings"/>,
/// <see cref="Room.NotificationMode"/> or <see cref="Room.DefaultNotificationMode"/> of any room. They hold the new values.
/// </summary>
public sealed record NotificationSettingsChanged;

/// <summary>
/// <see cref="MatrixClient.KnockedRooms"/> changed: the user knocked on a room, withdrew a knock, or a knock was
/// accepted or declined.
/// </summary>
public sealed record KnockedRoomsChanged;

public enum RoomChange
{
    /// <summary><see cref="Room.Name"/> or <see cref="Room.DisplayName"/> changed.</summary>
    Name,
    Topic,
    Avatar,
    /// <summary><see cref="Room.CanonicalAlias"/> or <see cref="Room.AltAliases"/> changed.</summary>
    CanonicalAlias,
    /// <summary>
    /// Someone joined, left, was invited or changed their name or avatar in the room. Also comes when the current
    /// user joined or left the room, see <see cref="Room.IsJoined"/>.
    /// </summary>
    Members,
    /// <summary>The room was encrypted.</summary>
    Encryption,
    /// <summary><see cref="Room.NotificationCount"/>, <see cref="Room.MentionCount"/> or <see cref="Room.HasUnread"/> changed.</summary>
    Unread,
    /// <summary><see cref="Room.TypingUsers"/> changed.</summary>
    Typing,
    /// <summary><see cref="Room.ReadReceipts"/> changed.</summary>
    Receipts,
    /// <summary><see cref="Room.Spaces"/> changed: a space added or removed the room, or the user joined or left a space that lists it.</summary>
    Spaces,
    /// <summary><see cref="Room.IsDirect"/> changed.</summary>
    Direct,
    /// <summary><see cref="Room.Priority"/> changed: the user marked the room as favourite or low priority, or took that back.</summary>
    Priority,
    /// <summary><see cref="Room.PowerLevels"/> changed, and with them maybe <see cref="Room.Permissions"/> and the members' roles.</summary>
    PowerLevels,
    /// <summary><see cref="Room.HistoryVisibility"/> changed.</summary>
    HistoryVisibility,
    /// <summary><see cref="Room.JoinRule"/> changed.</summary>
    JoinRule,
    /// <summary><see cref="Room.PinnedMessageIds"/> changed: a message was pinned, unpinned or reordered.</summary>
    PinnedMessages,
    /// <summary>
    /// <see cref="Room.ReplacementRoomId"/> or <see cref="Room.IsReplaced"/> changed: the room was upgraded, or the user
    /// joined the room that replaces it, or left that again. With <see cref="Room.IsReplaced"/> the room left or rejoined
    /// <see cref="MatrixClient.Rooms"/>.
    /// </summary>
    Replaced,
    /// <summary>
    /// The server left out messages since the previous sync, usually after the client was offline for a while. Comes
    /// before the room's new messages, which follow a gap; <see cref="Room.GetMessagesAsync(int, Message?, System.Threading.CancellationToken)"/>
    /// loads the ones in between.
    /// </summary>
    MessagesSkipped,
}

/// <summary>
/// Something changed on a space. <see cref="Space"/> already holds the new values. The first sync of a session fills in
/// all spaces without reporting changes; <see cref="MatrixClient.Spaces"/> lists them.
/// </summary>
public sealed record SpaceChanged(Space Space, SpaceChange Change);

public enum SpaceChange
{
    /// <summary>The result of <see cref="Space.DisplayName"/> changed.</summary>
    Name,
    Topic,
    Avatar,
    /// <summary>
    /// Someone joined or left the space. Also comes when the current user joined or left it, see <see cref="Space.IsJoined"/>.
    /// </summary>
    Members,
    /// <summary><see cref="Space.Rooms"/> changed: rooms were added, removed or reordered.</summary>
    Rooms,
    /// <summary>The user moved the space to another position in <see cref="MatrixClient.Spaces"/>, in another client.</summary>
    Order,
}
