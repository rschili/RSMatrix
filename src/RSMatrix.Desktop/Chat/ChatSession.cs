using RSMatrix.Desktop.Content;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Chat;

public interface IChatSession : IAsyncDisposable
{
    MatrixClient Client { get; }

    /// <summary>Single reader. Completes when the session ends.</summary>
    IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken);

    /// <summary>Whether this device can take part in chats, or what the user has to do first. Changes come as <see cref="DeviceSecurityChanged"/>.</summary>
    DeviceSecurity Security { get; }

    /// <summary>Health of the account's server-side room key backup. Changes come as <see cref="DeviceSecurityChanged"/>.</summary>
    KeyBackupState KeyBackupState { get; }

    /// <summary>Accepts the user's current encryption keys, clearing any active encryption warning across restarts.</summary>
    Task AcceptUserEncryptionChangeAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Whether the account has a recovery key stored on the server.</summary>
    bool HasRecoveryKey { get; }

    /// <summary>Creates the account's encryption keys and verifies this device. Returns the recovery key.</summary>
    Task<string> SetUpEncryptionAsync(CancellationToken cancellationToken);

    /// <summary>Verifies this device with the account's recovery key. Throws <see cref="ArgumentException"/> when the key is wrong.</summary>
    Task VerifyWithRecoveryKeyAsync(string recoveryKey, CancellationToken cancellationToken);

    /// <summary>Replaces the account's encryption keys and verifies this device. Returns the new recovery key.</summary>
    Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken);

    /// <summary>Starts replacing the account's encryption keys on an OAuth 2.0 server (<c>m.oauth</c> UIA).</summary>
    Task<IEncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken);

    /// <summary>Creates a new recovery key without replacing the encryption keys. Returns the new recovery key.</summary>
    Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks the user's other verified devices to verify this one by comparing emojis. Returns once the request is out.
    /// Failures throw with a message for the user.
    /// </summary>
    Task<IEmojiVerification> VerifyFromOtherDeviceAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Requests emoji verification with another user in a direct chat. Returns once the request is out.
    /// Failures throw with a message for the user.
    /// </summary>
    Task<IEmojiVerification> VerifyUserAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Rooms the current user knocked on and is waiting to be invited to.</summary>
    IReadOnlyList<ChatKnockedRoom> KnockedRooms { get; }

    /// <summary>Loads a preview of a room by room ID, alias or link.</summary>
    Task<ChatRoomPreview> GetRoomPreviewAsync(string roomIdAliasOrLink, CancellationToken cancellationToken);

    /// <summary>Knocks on a room to ask for permission to join.</summary>
    Task KnockRoomAsync(string roomIdAliasOrLink, string? reason, CancellationToken cancellationToken);

    /// <summary>Withdraws a pending knock on a room.</summary>
    Task WithdrawKnockAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>Searches or browses a server's room directory, page by page.</summary>
    Task<ChatRoomDirectoryPage> BrowseRoomDirectoryAsync(string? searchTerm, string? server, ChatRoomDirectoryKind kind, int limit,
        CancellationToken cancellationToken);

    /// <summary>Queries the server for rooms and subspaces listed in a space, including unjoined ones.</summary>
    Task<ChatSpaceDirectoryPage> BrowseSpaceAsync(string spaceId, int? maxDepth, bool suggestedOnly, int limit,
        CancellationToken cancellationToken);

    /// <summary>Creates a space (or subspace when <see cref="CreateSpaceRequest.ParentSpaceId"/> is set) and returns its ID.</summary>
    Task<string> CreateSpaceAsync(CreateSpaceRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Joins a room by room ID, alias or link and returns the room's ID. The room comes as <see cref="RoomJoined"/>.
    /// Throws <see cref="ArgumentException"/> for text that is no room.
    /// </summary>
    Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken);

    /// <summary>Creates a room and returns its ID. The room comes as <see cref="RoomJoined"/>.</summary>
    Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the ID of the direct chat with the user, or creates one, invites them and returns its ID. A new chat is
    /// unencrypted and comes as <see cref="RoomJoined"/>. Throws <see cref="ArgumentException"/> when the text isn't a user ID.
    /// </summary>
    Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken);
}

/// <summary>
/// Comparing emojis with another device of the user, to verify this device or the other one. Failures throw with a
/// message for the user. Disposing cancels it.
/// </summary>
public interface IEmojiVerification : IAsyncDisposable
{
    /// <summary>Waits until both apps worked out the emojis, then returns them.</summary>
    Task<IReadOnlyList<VerificationEmoji>> GetEmojisAsync(CancellationToken cancellationToken);

    /// <summary>The emojis match. Returns once the other device agreed as well and the device is verified.</summary>
    Task ConfirmAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Another device of the user, usually a new one, asks this device to verify it by comparing emojis. Failures throw with
/// a message for the user.
/// </summary>
public interface IDeviceVerificationRequest
{
    /// <summary>The name the other device gave itself, or null.</summary>
    string? DeviceName { get; }

    string DeviceId { get; }

    /// <summary>
    /// Fires when the request is gone before an answer: the other device withdrew it, another device accepted it, or nobody
    /// answered in time.
    /// </summary>
    CancellationToken Expired { get; }

    /// <summary>Starts comparing emojis with the other device.</summary>
    Task<IEmojiVerification> AcceptAsync(CancellationToken cancellationToken);

    /// <summary>Tells the other device that the user declined.</summary>
    Task DeclineAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Another user asks to confirm encryption identities by comparing emojis. Failures throw with a message for the user.
/// </summary>
public interface IUserVerificationRequest
{
    ChatUser From { get; }

    string RoomId { get; }

    /// <summary>
    /// Fires when the request is gone before an answer: the other user cancelled, another device of this account
    /// answered it, or nobody answered in time.
    /// </summary>
    CancellationToken Expired { get; }

    /// <summary>Accepts the request and returns the emoji verification.</summary>
    Task<IEmojiVerification> AcceptAsync(CancellationToken cancellationToken);

    /// <summary>Tells the other user that the request was declined.</summary>
    Task DeclineAsync(CancellationToken cancellationToken);
}

public sealed record VerificationEmoji(string Symbol, string Name);

/// <summary>Whether this device can take part in chats.</summary>
public enum DeviceSecurity
{
    Verified,

    /// <summary>The account has no encryption yet; the app sets it up and shows the recovery key.</summary>
    EncryptionNotSetUp,

    /// <summary>The account uses encryption, and this device isn't verified.</summary>
    NotVerified,

    /// <summary>This device was previously verified, and the account's encryption keys on the server changed.</summary>
    IdentityChanged,
}

public sealed record ChatUserEncryption(bool IsVerified, UserEncryptionNotice? Notice = null)
{
    public static ChatUserEncryption From(User user) => new(user.IsVerified, user.EncryptionNotice);
}

/// <summary>A file to send.</summary>
/// <param name="OpenContent">Opens the content for reading; called again when sending is retried.</param>
/// <param name="Image">Set for images, which others see in the timeline.</param>
public sealed record OutgoingFile(string FileName, string MimeType, long Size, Func<Stream> OpenContent, OutgoingImage? Image = null);

/// <param name="Thumbnail">A smaller version for previews, or null when the image is small itself.</param>
public sealed record OutgoingImage(int Width, int Height, EncodedImage? Thumbnail);

/// <param name="AvatarUrl">The user's picture as an mxc:// URI, or null to show a letter.</param>
public sealed record ChatUser(string UserId, string DisplayName, string? AvatarUrl = null)
{
    public static ChatUser From(User user) => new(user.UserId.Full, user.DisplayName, user.AvatarUrl);
    public static ChatUser From(RoomUser user) => new(user.User.UserId.Full, user.DisplayName, user.AvatarUrl);

    internal MatrixId MatrixId => ToUserId(UserId);

    internal static MatrixId ToUserId(string userId)
        => Models.UserId.TryParse(userId.Trim(), out var id) && id != null
            ? id : throw new ArgumentException($"\"{userId}\" isn't a Matrix ID like @alice:example.org.", nameof(userId));
}

/// <param name="Presence">Null while the server hasn't told.</param>
/// <param name="CanKick">The current user may remove the member, or withdraw their invite.</param>
public sealed record ChatMember(ChatUser User, bool IsInvited, ChatPresence? Presence = null, RoomRole Role = RoomRole.User,
    bool IsIgnored = false, bool CanKick = false, bool CanBan = false, bool IsMuted = false, ChatUserEncryption? Encryption = null);

public sealed record CreateRoomRequest(string Name, string? Topic = null, bool IsPublic = false,
    string? AliasLocalpart = null, bool ListInDirectory = false, IReadOnlyList<string>? InviteUserIds = null,
    JoinRule? JoinRule = null, IReadOnlyList<string>? AllowedRoomIds = null, string? ParentSpaceId = null,
    bool IsEncrypted = false);

public sealed record CreateSpaceRequest(string Name, string? Topic = null, bool IsPublic = false,
    string? AliasLocalpart = null, bool ListInDirectory = false, IReadOnlyList<string>? InviteUserIds = null,
    string? ParentSpaceId = null);

/// <summary>A user's presence as the server reported it.</summary>
/// <param name="StatusMessage">A text the user set, like "lunch".</param>
/// <param name="LastActiveAt">When the user was last active, as of the report.</param>
/// <param name="IsCurrentlyActive">The user is active right now, whatever <paramref name="LastActiveAt"/> says.</param>
public sealed record ChatPresence(Presence State, string? StatusMessage = null, DateTimeOffset? LastActiveAt = null,
    bool IsCurrentlyActive = false)
{
    public static ChatPresence? From(User user) => user.Presence is { } state
        ? new(state, user.StatusMessage, user.LastActiveAt, user.CurrentlyActive == true) : null;
}

public enum ChatRoomDirectoryKind
{
    All,
    Rooms,
    Spaces,
}

public sealed record ChatRoomPreview(string RoomId, string DisplayName, string? Topic, string? AvatarUrl, string? CanonicalAlias,
    int MemberCount, JoinRule JoinRule, bool IsSpace, bool IsWorldReadable, bool? IsEncrypted,
    bool IsJoined, bool IsKnocked, bool CanJoinRestricted);

public sealed record ChatRoomDirectoryPage(IReadOnlyList<ChatRoomPreview> Rooms, int? TotalEstimate, bool HasMore,
    Func<CancellationToken, Task<ChatRoomDirectoryPage>>? NextPage);

public sealed record ChatSpaceDirectoryEntry(ChatRoomPreview Room, string ParentSpaceId, bool IsSuggested, bool IsJoined,
    IReadOnlyList<string> Via, Func<CancellationToken, Task<string>> JoinAsync,
    string? ReplacementRoomId = null, bool IsReplaced = false);

public sealed record ChatSpaceDirectoryPage(IReadOnlyList<ChatSpaceDirectoryEntry> Rooms, bool HasMore,
    Func<CancellationToken, Task<ChatSpaceDirectoryPage>>? NextPage);

public sealed record ChatKnockedRoom(string RoomId, string DisplayName, string? Topic, string? AvatarUrl,
    string? CanonicalAlias, bool IsEncrypted, bool IsSpace);

/// <summary>A joined space and its position in the sidebar hierarchy.</summary>
public sealed record ChatSpaceInfo(Room Space, IReadOnlyList<string> RoomIds, IReadOnlyList<string> Subspaces,
    IReadOnlyList<string> ParentSpaces)
{
    public string SpaceId => Space.RoomId.Full;
    public string Name => Space.DisplayName;
    public string? AvatarUrl => Space.AvatarUrl;
    public string? Topic => Space.Topic;
    public bool IsUpgraded => Space.ReplacementRoomId != null;
    public RoomPermissions Permissions => Space.Permissions;
}

public enum ConnectionState
{
    Connecting,
    Online,
    Reconnecting,
    Stopped,
    /// <summary>The server's administrator locked the account. The detail says why; the stored session stays.</summary>
    Locked,
}

public interface IEncryptionReset
{
    Uri? ApprovalUrl { get; }
    Task<string> CompleteAsync(CancellationToken cancellationToken);
}

public abstract record ChatEvent;

/// <summary>The user is in this room: at the start of the session, or after joining.</summary>
/// <param name="LatestMessage">The room's newest message, for the room list, or null when the session holds none.</param>
public sealed record RoomJoined(Room Room, Message? LatestMessage) : ChatEvent;

public sealed record RoomUpdated(Room Room, RoomChange? Change = null) : ChatEvent;

public sealed record InviteReceived(RoomInvite Invite) : ChatEvent;

/// <summary>The user left the room, or was kicked or banned.</summary>
/// <param name="Removal">Set when someone else removed the user.</param>
public sealed record RoomLeft(string RoomId, RoomRemoval? Removal = null) : ChatEvent;

/// <summary>The user's spaces in their order. Comes at the start and after any change to a space or its rooms.</summary>
public sealed record SpacesChanged(IReadOnlyList<ChatSpaceInfo> Spaces) : ChatEvent;

/// <summary>Rooms the user knocked on and is waiting to join. Comes at the start and on every change.</summary>
public sealed record KnockedRoomsChanged(IReadOnlyList<ChatKnockedRoom> Rooms) : ChatEvent;

/// <summary>Someone asked to join a room where the user can invite and kick members.</summary>
public sealed record JoinRequestReceived(JoinRequest Request) : ChatEvent;

public sealed record MessageReceived(Message Message) : ChatEvent;

/// <summary>
/// The session missed messages in the room, usually after being offline for a while. The messages that follow come
/// after a gap, so the room's loaded messages should be loaded again.
/// </summary>
public sealed record MessagesSkipped(string RoomId) : ChatEvent;

/// <summary>A message was edited or deleted.</summary>
/// <param name="Message">The message as it is now, or null when the session doesn't hold it.</param>
public sealed record MessageUpdated(string RoomId, string EventId, Message? Message) : ChatEvent;

/// <summary>The reactions of a message changed.</summary>
/// <param name="Reactions">All reactions the message has now, or null when the session doesn't hold the message.</param>
public sealed record ReactionsChanged(string RoomId, string TargetEventId, IReadOnlyList<Reaction>? Reactions) : ChatEvent;

/// <summary>Who is typing in the room right now, without the current user. Replaces the earlier list.</summary>
public sealed record TypingChanged(string RoomId, IReadOnlyList<ChatUser> Users) : ChatEvent;

/// <summary>The user has read the room (or a thread when <paramref name="ThreadRootId"/> is set) up to this event.</summary>
public sealed record ReceiptReceived(string RoomId, string EventId, ChatUser User, string? ThreadRootId = null) : ChatEvent;

public sealed record ConnectionChanged(ConnectionState State, string? Detail) : ChatEvent;

/// <summary>The current user ignored someone or stopped ignoring them in another app. Loaded timelines need loading again.</summary>
public sealed record IgnoredUsersChanged : ChatEvent;

/// <summary>The account's notification settings or muted users changed, here or in another app.</summary>
public sealed record NotificationSettingsChanged : ChatEvent;

/// <summary>Another app changed whether room invites are blocked for the account.</summary>
public sealed record InvitesBlockedChanged : ChatEvent;

/// <summary>The current user changed their name or picture in another app.</summary>
public sealed record ProfileChanged : ChatEvent;

/// <summary>A user's presence or status text changed. Comes for the current user too.</summary>
public sealed record PresenceChanged(string UserId, ChatPresence Presence) : ChatEvent;

/// <summary>Another device of the user asks this one to verify it. Ignoring it is fine; it expires.</summary>
public sealed record DeviceVerificationRequested(IDeviceVerificationRequest Request) : ChatEvent;

/// <summary>Another user asks to confirm identities by comparing emojis. Ignoring it is fine; it expires.</summary>
public sealed record UserVerificationRequested(IUserVerificationRequest Request) : ChatEvent;

/// <summary>The account's encryption state or key backup state changed.</summary>
public sealed record DeviceSecurityChanged(DeviceSecurity Security, KeyBackupState KeyBackupState = KeyBackupState.None) : ChatEvent;

/// <summary>A user's encryption verification or warning state changed.</summary>
public sealed record UserEncryptionChanged(string UserId, ChatUserEncryption Encryption) : ChatEvent;

/// <summary>A problem the session keeps running through, like a message that could not be decrypted.</summary>
public sealed record IssueReported(string Message, string? RoomId) : ChatEvent;
