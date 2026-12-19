using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.Chat;

/// <summary>
/// What the UI needs from a Matrix connection. <see cref="Matrix.MatrixChatSession"/> implements it with RSMatrix; tests
/// use fakes.
/// </summary>
public interface IChatSession : IAsyncDisposable
{
    /// <summary>The user's name and picture from their profile. Changes from other apps come as <see cref="ProfileChanged"/>.</summary>
    ChatUser CurrentUser { get; }

    /// <summary>What others see of the current user, or null while the server hasn't told. Changes come as <see cref="PresenceChanged"/>.</summary>
    ChatPresence? CurrentUserPresence { get; }

    string ServerName { get; }

    /// <summary>The homeserver's address and the Matrix versions it supports, or null when unknown.</summary>
    ChatServer? Server { get; }

    /// <summary>
    /// The server manages the account on its own web pages: password, email addresses, other devices, deactivating
    /// the account and confirming new encryption keys.
    /// </summary>
    bool ManagesAccountInBrowser { get; }

    /// <summary>The server's account page, opened at <paramref name="action"/> when it offers that. Null without an account page.</summary>
    Uri? GetAccountManagementUrl(ChatAccountManagementAction? action = null, string? deviceId = null);

    /// <summary>Single reader. Completes when the session ends.</summary>
    IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken);

    /// <summary>Returns the event ID of the sent message.</summary>
    /// <param name="mentions">Users named in the text, who get notified.</param>
    /// <param name="replyToEventId">The message this one replies to, or null.</param>
    /// <param name="threadRootId">The thread to send to, or null for the room's main timeline.</param>
    /// <param name="transactionId">
    /// Unique per message. The message comes back from the session with it as <see cref="ChatMessage.TransactionId"/>,
    /// possibly before this call returns.
    /// </param>
    Task<string> SendTextAsync(string roomId, string text, IReadOnlyList<TextMention> mentions, string? replyToEventId,
        string? threadRootId, string transactionId, CancellationToken cancellationToken);

    /// <summary>The largest file in bytes the server accepts, or null when it doesn't say.</summary>
    long? MaxUploadSize { get; }

    /// <summary>Uploads a file or image and sends it. Returns the event ID of the sent message.</summary>
    /// <param name="replyToEventId">The message this one replies to, or null.</param>
    /// <param name="threadRootId">The thread to send to, or null for the room's main timeline.</param>
    /// <param name="transactionId">See <see cref="SendTextAsync"/>.</param>
    Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
        string transactionId, CancellationToken cancellationToken);

    /// <summary>Replaces the text of the current user's message. The change comes back as <see cref="MessageUpdated"/>.</summary>
    Task EditMessageAsync(string roomId, string eventId, string text, IReadOnlyList<TextMention> mentions,
        CancellationToken cancellationToken);

    /// <summary>Deletes a message. Others see that a message was there. Comes back as <see cref="MessageUpdated"/>.</summary>
    Task DeleteMessageAsync(string roomId, string eventId, CancellationToken cancellationToken);

    /// <summary>Pins a message in the room. The updated list comes back as <see cref="RoomUpdated"/>.</summary>
    Task PinMessageAsync(string roomId, string eventId, CancellationToken cancellationToken);

    /// <summary>Removes a message from the room's pinned messages. The updated list comes back as <see cref="RoomUpdated"/>.</summary>
    Task UnpinMessageAsync(string roomId, string eventId, CancellationToken cancellationToken);

    /// <summary>Reacts to a message. The reaction comes back as a <see cref="ReactionReceived"/> event.</summary>
    Task SendReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken);

    /// <summary>Takes back the current user's reaction. Comes back as a <see cref="ReactionRemoved"/> event.</summary>
    Task RemoveReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken);

    /// <param name="beforeEventId">The oldest message loaded so far, or null to start at the newest message.</param>
    Task<HistoryPage> LoadHistoryAsync(string roomId, string? beforeEventId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The message with this ID and the messages around it, oldest first, to jump to a message far back. Messages there
    /// may miss some reactions.
    /// </summary>
    Task<IReadOnlyList<ChatMessage>> LoadMessagesAroundAsync(string roomId, string eventId, int limit, CancellationToken cancellationToken);

    /// <param name="afterEventId">The newest message loaded so far.</param>
    /// <returns>A page whose <see cref="HistoryPage.HasMore"/> is false once it reached the newest message.</returns>
    Task<HistoryPage> LoadNewerHistoryAsync(string roomId, string afterEventId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Searches the room's messages on the server, newest first. Servers can't search encrypted rooms. Thread replies
    /// come with <see cref="ChatMessage.ThreadRootId"/>.
    /// </summary>
    Task<ChatSearchPage> SearchMessagesAsync(string roomId, string searchTerm, CancellationToken cancellationToken);

    /// <summary>One message, for reply previews and thread roots outside the loaded history. Null when it can't be loaded.</summary>
    Task<ChatMessage?> GetMessageAsync(string roomId, string eventId, CancellationToken cancellationToken);

    /// <summary>A message's event as indented JSON, for "View source". Encrypted messages show their decrypted content.</summary>
    Task<string> GetMessageSourceAsync(string roomId, string eventId, CancellationToken cancellationToken);

    /// <summary>
    /// The first message from someone else in the room's main timeline that the user hasn't read, or null. Call it before
    /// marking the room as read.
    /// </summary>
    Task<string?> GetFirstUnreadEventIdAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>
    /// Marks the room's main timeline as read up to its newest message. The new counts come back as <see cref="RoomUpdated"/>.
    /// Calls while one is under way are combined.
    /// </summary>
    Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>
    /// Marks the room (or the message's thread) as read up to a message, for a user who scrolled up. Never moves the read
    /// state backwards. The new counts come back as <see cref="RoomUpdated"/>.
    /// </summary>
    Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken);

    /// <summary>Lists threads in a room from the server, newest activity first, page by page.</summary>
    Task<ChatThreadsPage> GetThreadsAsync(string roomId, bool participatedOnly, int limit, CancellationToken cancellationToken);

    /// <summary>Marks a thread as read up to its newest reply from others.</summary>
    Task MarkThreadAsReadAsync(string roomId, string threadRootId, CancellationToken cancellationToken);

    /// <summary>All reactions to a message, or null when the message can't be loaded.</summary>
    Task<IReadOnlyList<ChatReaction>?> GetReactionsAsync(string roomId, string eventId, CancellationToken cancellationToken);

    /// <summary>Joined and invited members of the room, in no particular order.</summary>
    Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>The users banned from the room.</summary>
    Task<IReadOnlyList<ChatBan>> GetBannedUsersAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>Users who knocked on the room and are waiting for approval.</summary>
    Task<IReadOnlyList<ChatJoinRequest>> GetJoinRequestsAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>Removes a member from the room, or withdraws their invite.</summary>
    Task KickAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken);

    /// <summary>Removes a user from the room and keeps them out until unbanned.</summary>
    Task BanAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken);

    Task UnbanAsync(string roomId, string userId, CancellationToken cancellationToken);

    /// <summary>
    /// The room's newest message the session holds, leaving out ignored users, or null when it holds none. The room list
    /// reads it again after ignoring someone.
    /// </summary>
    ChatMessage? GetLatestMessage(string roomId);

    /// <summary>The users the current user ignores, in every room. Changes from other apps come as <see cref="IgnoredUsersChanged"/>.</summary>
    IReadOnlyList<ChatUser> IgnoredUsers { get; }

    /// <summary>Hides the user's messages and reactions in every room. Loaded timelines need loading again.</summary>
    Task IgnoreUserAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Shows the user's messages again, except those sent while they were ignored.</summary>
    Task UnignoreUserAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Whether the server enforces blocking all invites.</summary>
    bool CanBlockInvites { get; }

    /// <summary>Whether room invites are blocked for the account. Changes from other apps come as <see cref="InvitesBlockedChanged"/>.</summary>
    bool InvitesBlocked { get; }

    /// <summary>Blocks or allows room invites for the account, across all apps and devices.</summary>
    Task SetInvitesBlockedAsync(bool blocked, CancellationToken cancellationToken);

    /// <summary>Returns the whole file, or null when it is not available.</summary>
    Task<byte[]?> DownloadMediaAsync(string mxcUri, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the whole file into <paramref name="destination"/>, for files too large to hold in memory. Throws when
    /// the file is not available or turns out damaged, possibly after writing part of it.
    /// </summary>
    Task DownloadMediaAsync(string mxcUri, Stream destination, CancellationToken cancellationToken);

    /// <summary>
    /// Returns a smaller version of an image for display, or null when there is none. It can be smaller or larger
    /// than asked, for example when the sender made it.
    /// </summary>
    /// <param name="crop">Cuts the image to the aspect ratio of <paramref name="width"/> and <paramref name="height"/>, for avatars.</param>
    Task<byte[]?> DownloadThumbnailAsync(string mxcUri, int width, int height, bool crop, CancellationToken cancellationToken);

    /// <summary>Sets whether others see the current user online, away or offline. It stays until changed.</summary>
    Task SetPresenceAsync(PresenceState state, CancellationToken cancellationToken);

    /// <summary>Sets the text others see with the current user's presence. Null clears it.</summary>
    Task SetStatusMessageAsync(string? statusMessage, CancellationToken cancellationToken);

    /// <summary>Sets the name in the user's profile, which shows in every room.</summary>
    Task SetDisplayNameAsync(string name, CancellationToken cancellationToken);

    /// <summary>Uploads a picture and sets it in the user's profile, which shows in every room.</summary>
    Task SetAvatarAsync(EncodedImage picture, CancellationToken cancellationToken);

    /// <summary>Removes the picture from the user's profile.</summary>
    Task RemoveAvatarAsync(CancellationToken cancellationToken);

    /// <summary>Whether the server allows changing the account's password through the app.</summary>
    bool CanChangePassword { get; }

    /// <summary>
    /// Changes the account's password. Throws <see cref="ArgumentException"/> when <paramref name="currentPassword"/> is wrong.
    /// </summary>
    Task ChangePasswordAsync(string currentPassword, string newPassword, bool signOutOtherDevices, CancellationToken cancellationToken);

    /// <summary>Whether the server lets the user add or remove contact addresses (emails).</summary>
    bool CanChangeContactAddresses { get; }

    /// <summary>Contact addresses (emails, phone numbers) attached to this account on the homeserver.</summary>
    Task<IReadOnlyList<ChatContactAddress>> GetContactAddressesAsync(CancellationToken cancellationToken);

    /// <summary>Starts verifying an email address to attach to the account.</summary>
    Task<IEmailVerification> StartAddEmailAsync(string email, CancellationToken cancellationToken);

    /// <summary>Removes an attached contact address from the account.</summary>
    Task RemoveContactAddressAsync(ChatContactAddress contact, CancellationToken cancellationToken);

    /// <summary>Permanently deactivates the account and clears local session data.</summary>
    Task DeactivateAccountAsync(string currentPassword, bool erase, CancellationToken cancellationToken);

    /// <summary>Fetches server administrator contacts and support page, or null when not published.</summary>
    Task<ChatServerSupport?> GetServerSupportAsync(CancellationToken cancellationToken);

    /// <summary>The user's devices, this one first, then by last activity.</summary>
    Task<IReadOnlyList<ChatDevice>> GetDevicesAsync(CancellationToken cancellationToken);

    /// <summary>Changes the name of one of the user's devices, this one included.</summary>
    Task RenameDeviceAsync(string deviceId, string name, CancellationToken cancellationToken);

    /// <summary>
    /// Signs out another device of the user. Throws <see cref="ArgumentException"/> when the password is wrong.
    /// <see cref="SignOutAsync"/> signs out this one.
    /// </summary>
    Task SignOutDeviceAsync(string deviceId, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Tells the room whether the user is typing. Call it on every change of the composer's text: typing ends by itself a
    /// few seconds after the last call with true, and the session limits how often it tells the server.
    /// </summary>
    Task SetTypingAsync(string roomId, bool isTyping, CancellationToken cancellationToken);

    /// <summary>Whether this device can take part in chats, or what the user has to do first. Changes come as <see cref="DeviceSecurityChanged"/>.</summary>
    DeviceSecurity Security { get; }

    /// <summary>Health of the account's server-side room key backup. Changes come as <see cref="DeviceSecurityChanged"/>.</summary>
    ChatKeyBackupState KeyBackupState { get; }

    /// <summary>The user's current encryption verification and warning state, or null when nothing notable is known.</summary>
    ChatUserEncryption? GetUserEncryption(string userId);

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

    /// <summary>The room a link points at, or null when it isn't a link to a room.</summary>
    ChatRoomLink? ReadRoomLink(string link);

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

    /// <summary>Adds a room or subspace to a space.</summary>
    Task AddSpaceChildAsync(string spaceId, string childRoomId, bool suggested, CancellationToken cancellationToken);

    /// <summary>Removes a room or subspace from a space.</summary>
    Task RemoveSpaceChildAsync(string spaceId, string childRoomId, CancellationToken cancellationToken);

    /// <summary>
    /// Joins a room by room ID, alias or link and returns the room's ID. The room comes as <see cref="RoomJoined"/>.
    /// Throws <see cref="ArgumentException"/> for text that is no room.
    /// </summary>
    Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken);

    /// <summary>
    /// Joins the room that continues an upgraded room and returns its ID. The new room comes as <see cref="RoomJoined"/>,
    /// the old one as <see cref="RoomLeft"/>.
    /// </summary>
    Task<string> JoinReplacementRoomAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>Creates a room and returns its ID. The room comes as <see cref="RoomJoined"/>.</summary>
    Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken);

    /// <summary>The server's default version for new rooms, or null when the server didn't report one.</summary>
    string? DefaultRoomVersion { get; }

    /// <summary>The current user's homeserver domain, like "example.org", used to display local room addresses.</summary>
    string ServerDomain { get; }

    Task SetRoomNameAsync(string roomId, string? name, CancellationToken cancellationToken);
    Task SetRoomTopicAsync(string roomId, string? topic, CancellationToken cancellationToken);
    Task SetRoomAvatarAsync(string roomId, EncodedImage picture, CancellationToken cancellationToken);
    Task RemoveRoomAvatarAsync(string roomId, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GetRoomLocalAliasesAsync(string roomId, CancellationToken cancellationToken);
    Task<string> AddRoomAliasAsync(string roomId, string localpart, CancellationToken cancellationToken);
    Task RemoveRoomAliasAsync(string roomId, string alias, CancellationToken cancellationToken);
    Task SetRoomCanonicalAliasAsync(string roomId, string? alias, IReadOnlyList<string> altAliases, CancellationToken cancellationToken);
    Task<bool> IsRoomListedInDirectoryAsync(string roomId, CancellationToken cancellationToken);
    Task SetRoomListedInDirectoryAsync(string roomId, bool listed, CancellationToken cancellationToken);
    Task<string> UpgradeRoomAsync(string roomId, string newVersion, CancellationToken cancellationToken);
    Task EnableEncryptionAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the ID of the direct chat with the user, or creates one, invites them and returns its ID. A new chat is
    /// unencrypted and comes as <see cref="RoomJoined"/>. Throws <see cref="ArgumentException"/> when the text isn't a user ID.
    /// </summary>
    Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Leaves the room. It comes as <see cref="RoomLeft"/>.</summary>
    Task LeaveRoomAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>Marks the room as favourite or takes that back. The change comes as <see cref="RoomUpdated"/>.</summary>
    Task SetFavouriteAsync(string roomId, bool isFavourite, CancellationToken cancellationToken);

    /// <summary>
    /// The notification settings of the account, shared with the user's other apps. Changes come as
    /// <see cref="NotificationSettingsChanged"/> and <see cref="RoomUpdated"/> for every room.
    /// </summary>
    ChatNotificationSettings NotificationSettings { get; }

    /// <summary>Users whose messages stay visible without notifying, counting as unread or triggering mentions.</summary>
    IReadOnlyList<ChatUser> MutedUsers { get; }

    /// <summary>Turns notifications on or off for the whole account, on all the user's apps and devices.</summary>
    Task SetNotificationsEnabledAsync(bool enabled, CancellationToken cancellationToken);

    /// <summary>Sets whether messages from bots notify like other messages, on all the user's apps and devices.</summary>
    Task SetBotMessagesNotifyAsync(bool notify, CancellationToken cancellationToken);

    /// <summary>Stops messages from the user from notifying, counting as unread or triggering mentions on all devices.</summary>
    Task MuteUserAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Lets messages from the user notify again.</summary>
    Task UnmuteUserAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Sets which messages of the room notify the user. The change comes as <see cref="RoomUpdated"/>.</summary>
    Task SetNotificationModeAsync(string roomId, ChatNotificationMode mode, CancellationToken cancellationToken);

    /// <summary>Sets which messages new members of the room can read. The change comes as <see cref="RoomUpdated"/>.</summary>
    Task SetHistoryVisibilityAsync(string roomId, ChatHistoryVisibility visibility, CancellationToken cancellationToken);

    /// <summary>Sets who can join the room. The change comes as <see cref="RoomUpdated"/>.</summary>
    Task SetJoinRuleAsync(string roomId, ChatJoinRule joinRule, IReadOnlyList<string>? allowedRoomIds, CancellationToken cancellationToken);

    Task SetJoinRuleAsync(string roomId, ChatJoinRule joinRule, CancellationToken cancellationToken)
        => SetJoinRuleAsync(roomId, joinRule, allowedRoomIds: null, cancellationToken);

    /// <summary>The room's or space's current power levels.</summary>
    ChatPowerLevels GetPowerLevels(string roomId);

    /// <summary>Saves updated power levels for a room or space. The change comes as <see cref="PowerLevelsChanged"/>.</summary>
    Task SetPowerLevelsAsync(string roomId, ChatPowerLevels powerLevels, CancellationToken cancellationToken);

    /// <summary>Invites a user. Throws <see cref="ArgumentException"/> when the text isn't a user ID.</summary>
    Task InviteAsync(string roomId, string userId, CancellationToken cancellationToken);

    /// <summary>Joins the room of an <see cref="InviteReceived"/>. The room comes as <see cref="RoomJoined"/>.</summary>
    Task AcceptInviteAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>Rejects an <see cref="InviteReceived"/>. The inviter sees that.</summary>
    Task DeclineInviteAsync(string roomId, CancellationToken cancellationToken);

    /// <summary>Accepts a <see cref="JoinRequestReceived"/> by inviting the user to the room.</summary>
    Task AcceptJoinRequestAsync(string roomId, string userId, CancellationToken cancellationToken);

    /// <summary>Declines a <see cref="JoinRequestReceived"/> by kicking the user from the knock state.</summary>
    Task DeclineJoinRequestAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken);

    /// <summary>Removes this device from the account. The session ends; dispose it afterwards.</summary>
    Task SignOutAsync(CancellationToken cancellationToken);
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

/// <summary>A device of the user's account. Each sign-in creates one.</summary>
/// <param name="Name">The device's name, or null if it has none.</param>
/// <param name="LastSeen">When it last talked to the server, if the server knows.</param>
/// <param name="IsVerified">Whether it's verified, so it can read and send encrypted messages.</param>
public sealed record ChatDevice(string Id, string? Name, DateTimeOffset? LastSeen, string? LastSeenIp, bool IsCurrent, bool IsVerified);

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

/// <summary>Health of the account's server-side room key backup.</summary>
public enum ChatKeyBackupState
{
    None,
    Active,
    Disabled,
    Mismatched,
}

/// <summary>Why a user's encryption state needs attention.</summary>
public enum ChatUserEncryptionNoticeKind
{
    IdentityChanged,
    VerifiedIdentityChanged,
}

public sealed record ChatUserEncryptionNotice(ChatUserEncryptionNoticeKind Kind, string Message);

public sealed record ChatUserEncryption(bool IsVerified, ChatUserEncryptionNotice? Notice = null);

/// <summary>A file to send.</summary>
/// <param name="OpenContent">Opens the content for reading; called again when sending is retried.</param>
/// <param name="Image">Set for images, which others see in the timeline.</param>
public sealed record OutgoingFile(string FileName, string MimeType, long Size, Func<Stream> OpenContent, OutgoingImage? Image = null);

/// <param name="Thumbnail">A smaller version for previews, or null when the image is small itself.</param>
public sealed record OutgoingImage(int Width, int Height, EncodedImage? Thumbnail);

/// <param name="AvatarUrl">The user's picture as an mxc:// URI, or null to show a letter.</param>
public sealed record ChatUser(string UserId, string DisplayName, string? AvatarUrl = null);

/// <param name="SpecVersions">The Matrix versions the server supports, oldest first, like "r0.6.1", "v1.1" … "v1.12".</param>
public sealed record ChatServer(string Address, IReadOnlyList<string> SpecVersions);

/// <param name="Presence">Null while the server hasn't told.</param>
/// <param name="CanKick">The current user may remove the member, or withdraw their invite.</param>
public sealed record ChatMember(ChatUser User, bool IsInvited, ChatPresence? Presence = null, ChatRole Role = ChatRole.User,
    bool IsIgnored = false, bool CanKick = false, bool CanBan = false, bool IsMuted = false, ChatUserEncryption? Encryption = null);

/// <param name="BannedBy">Null when the session doesn't know.</param>
public sealed record ChatBan(ChatUser User, ChatUser? BannedBy, string? Reason, bool CanUnban);

/// <summary>A user who knocked on a room to ask for permission to join.</summary>
public sealed record ChatJoinRequest(ChatUser User, string? Reason, bool CanAccept, bool CanDecline);

/// <summary>Someone else removed or banned the current user from a room.</summary>
public sealed record ChatRemoval(ChatUser By, string? Reason, bool IsBanned);

/// <summary>A member's rank in a room.</summary>
public enum ChatRole
{
    User,
    /// <summary>May change room settings and usually delete messages of others.</summary>
    Moderator,
    /// <summary>May change who is a moderator or admin.</summary>
    Admin,
    /// <summary>Created the room. Ranks above admins and can't be demoted.</summary>
    Creator,
}

public sealed record CreateRoomRequest(string Name, string? Topic = null, bool IsPublic = false,
    string? AliasLocalpart = null, bool ListInDirectory = false, IReadOnlyList<string>? InviteUserIds = null,
    ChatJoinRule? JoinRule = null, IReadOnlyList<string>? AllowedRoomIds = null, string? ParentSpaceId = null,
    bool IsEncrypted = false);

public sealed record CreateSpaceRequest(string Name, string? Topic = null, bool IsPublic = false,
    string? AliasLocalpart = null, bool ListInDirectory = false, IReadOnlyList<string>? InviteUserIds = null,
    string? ParentSpaceId = null);

/// <summary>What the current user may do in a room or space.</summary>
public sealed record ChatRoomPermissions(bool SendMessages, bool SendReactions, bool Invite, bool DeleteOthersMessages,
    bool ChangeHistoryVisibility, bool ChangeJoinRules = true, bool PinMessages = true,
    bool ChangeName = true, bool ChangeTopic = true, bool ChangeAvatar = true, bool ChangeCanonicalAlias = true,
    bool Upgrade = true, bool ManageSpaceChildren = true, bool EnableEncryption = true, bool ChangePowerLevels = true)
{
    public static ChatRoomPermissions All { get; } = new(SendMessages: true, SendReactions: true, Invite: true, DeleteOthersMessages: true,
        ChangeHistoryVisibility: true, ChangeJoinRules: true, PinMessages: true,
        ChangeName: true, ChangeTopic: true, ChangeAvatar: true, ChangeCanonicalAlias: true, Upgrade: true, ManageSpaceChildren: true,
        EnableEncryption: true, ChangePowerLevels: true);
}

/// <summary>A room's or space's power levels configuration.</summary>
public sealed record ChatPowerLevels
{
    public IReadOnlyDictionary<string, long> Users { get; init; } = new Dictionary<string, long>(StringComparer.Ordinal);
    public long UsersDefault { get; init; }
    public long EventsDefault { get; init; }
    public long StateDefault { get; init; } = 50;
    public IReadOnlyDictionary<string, long> Events { get; init; } = new Dictionary<string, long>(StringComparer.Ordinal);
    public long Invite { get; init; }
    public long Kick { get; init; } = 50;
    public long Ban { get; init; } = 50;
    public long Redact { get; init; } = 50;
    public long RoomNotification { get; init; } = 50;
    public IReadOnlySet<string> Creators { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public long GetLevel(string userId)
        => Creators.Contains(userId) ? long.MaxValue : Users.TryGetValue(userId, out var level) ? level : UsersDefault;

    public long GetEventLevel(string eventType, bool isState)
        => Events.TryGetValue(eventType, out var level) ? level : isState ? StateDefault : EventsDefault;
}

public enum PresenceState
{
    Online,
    Away,
    Offline,
}

/// <summary>A user's presence as the server reported it.</summary>
/// <param name="StatusMessage">A text the user set, like "lunch".</param>
/// <param name="LastActiveAt">When the user was last active, as of the report.</param>
/// <param name="IsCurrentlyActive">The user is active right now, whatever <paramref name="LastActiveAt"/> says.</param>
public sealed record ChatPresence(PresenceState State, string? StatusMessage = null, DateTimeOffset? LastActiveAt = null,
    bool IsCurrentlyActive = false);

/// <param name="Key">Usually an emoji. A user reacts at most once with the same key.</param>
public sealed record ChatReaction(string Key, IReadOnlyList<ChatUser> Users);

/// <param name="AvatarUrl">The room's picture as an mxc:// URI, or null to show a letter.</param>
/// <param name="NotificationCount">Unread messages that notify the user, counted by the server.</param>
/// <param name="MentionCount">Unread messages that mention the user, counted by the server.</param>
/// <param name="HasUnread">Someone else wrote since the user read the room, also in rooms that don't notify.</param>
/// <param name="JoinedMemberCount">As the server counts them, including the current user. Zero when unknown.</param>
public sealed record ChatRoomInfo(string RoomId, string Name, bool IsEncrypted, bool IsDirect, string? AvatarUrl = null,
    int NotificationCount = 0, int MentionCount = 0, bool HasUnread = false, int JoinedMemberCount = 0, int InvitedMemberCount = 0)
{
    public ChatRoomPermissions Permissions { get; init; } = ChatRoomPermissions.All;
    /// <summary>Favourites come first in their group of the room list.</summary>
    public bool IsFavourite { get; init; }
    public string? Topic { get; init; }
    /// <summary>The room's main address, like #rsmatrix:example.org, or null when it has none.</summary>
    public string? Alias { get; init; }
    /// <summary>Alternative room addresses from <c>m.room.canonical_alias</c>.</summary>
    public IReadOnlyList<string> AltAliases { get; init; } = [];
    /// <summary>The room's explicit name from <c>m.room.name</c> (empty string when unset on the server; null in test fixtures falls back to <see cref="Name"/>).</summary>
    public string? ExplicitName { get; init; }
    /// <summary>The room's own picture from <c>m.room.avatar</c>, distinct from a DM peer's avatar.</summary>
    public string? RoomAvatarUrl { get; init; }
    /// <summary>The room version from <c>m.room.create</c>, defaulting to "1".</summary>
    public string RoomVersion { get; init; } = "1";
    /// <summary>The room was upgraded and continues in a new room, which the user hasn't joined yet.</summary>
    public bool IsUpgraded { get; init; }
    public ChatNotificationMode NotificationMode { get; init; }
    /// <summary>What <see cref="ChatNotificationMode.Default"/> means here: all messages or mentions only.</summary>
    public ChatNotificationMode DefaultNotificationMode { get; init; } = ChatNotificationMode.AllMessages;
    public ChatHistoryVisibility HistoryVisibility { get; init; }
    public ChatJoinRule JoinRule { get; init; } = ChatJoinRule.Invite;
    /// <summary>For restricted rooms, the space or room IDs whose members may join directly.</summary>
    public IReadOnlyList<string> AllowedRoomIds { get; init; } = [];
    /// <summary>Event IDs pinned in the room, oldest pinned first (newest last).</summary>
    public IReadOnlyList<string> PinnedMessageIds { get; init; } = [];
    /// <summary>Whether the server tagged this room as the user's server notices room.</summary>
    public bool IsServerNoticeRoom { get; init; }
    /// <summary>Server-counted unread notifications per thread, keyed by thread root event ID.</summary>
    public IReadOnlyDictionary<string, ChatUnreadCount> ThreadUnreadCounts { get; init; }
        = new Dictionary<string, ChatUnreadCount>(StringComparer.Ordinal);
    /// <summary>Number of users currently waiting for approval to join this room.</summary>
    public int PendingJoinRequestCount { get; init; }
    /// <summary>Members of an encrypted room who currently have an unaccepted encryption warning.</summary>
    public IReadOnlyList<ChatUser> FlaggedMembers { get; init; } = [];
    /// <summary>True when at least one flagged member in the room was previously verified.</summary>
    public bool HasSevereEncryptionNotice { get; init; }
    /// <summary>The other person in a 1-on-1 direct chat, when known.</summary>
    public ChatUser? DirectPartner { get; init; }
}

public sealed record ChatUnreadCount(int NotificationCount, int MentionCount);

public enum ChatJoinRule
{
    Invite,
    Public,
    Knock,
    Restricted,
    KnockRestricted,
}

public enum ChatRoomDirectoryKind
{
    All,
    Rooms,
    Spaces,
}

public sealed record ChatRoomPreview(string RoomId, string DisplayName, string? Topic, string? AvatarUrl, string? CanonicalAlias,
    int MemberCount, ChatJoinRule JoinRule, bool IsSpace, bool IsWorldReadable, bool? IsEncrypted,
    bool IsJoined, bool IsKnocked, bool CanJoinRestricted);

public sealed record ChatRoomDirectoryPage(IReadOnlyList<ChatRoomPreview> Rooms, int? TotalEstimate, bool HasMore,
    Func<CancellationToken, Task<ChatRoomDirectoryPage>>? NextPage);

public sealed record ChatSpaceDirectoryEntry(ChatRoomPreview Room, string ParentSpaceId, bool IsSuggested, bool IsJoined,
    IReadOnlyList<string> Via, Func<CancellationToken, Task<string>> JoinAsync,
    string? ReplacementRoomId = null, bool IsReplaced = false);

public sealed record ChatSpaceDirectoryPage(IReadOnlyList<ChatSpaceDirectoryEntry> Rooms, bool HasMore,
    Func<CancellationToken, Task<ChatSpaceDirectoryPage>>? NextPage);

public sealed record ChatThreadsPage(IReadOnlyList<ChatMessage> Threads, bool HasMore,
    Func<CancellationToken, Task<ChatThreadsPage>>? NextPage);

public sealed record ChatKnockedRoom(string RoomId, string DisplayName, string? Topic, string? AvatarUrl,
    string? CanonicalAlias, bool IsEncrypted, bool IsSpace);

/// <summary>Which messages of a room new members can read. Older messages keep the setting they were sent with.</summary>
public enum ChatHistoryVisibility
{
    /// <summary>All messages, also the ones from before they joined.</summary>
    Shared,
    /// <summary>The messages from the time they were invited on.</summary>
    Invited,
    /// <summary>The messages from the time they joined on.</summary>
    Joined,
    /// <summary>Anyone can read the messages, without joining.</summary>
    WorldReadable,
}

/// <param name="Enabled">False when the user turned off notifications for the account.</param>
/// <param name="BotMessagesNotify">Messages from bots (notices) notify like other messages.</param>
public sealed record ChatNotificationSettings(bool Enabled, bool BotMessagesNotify);

/// <summary>Which messages of a room notify the user.</summary>
public enum ChatNotificationMode
{
    /// <summary>The room follows the account's default, see <see cref="ChatRoomInfo.DefaultNotificationMode"/>.</summary>
    Default,
    /// <summary>Every message, with a sound.</summary>
    AllMessages,
    MentionsOnly,
    /// <summary>Nothing, mentions included.</summary>
    Mute,
}

/// <summary>A link to a room.</summary>
/// <param name="Name">The alias or room ID the link points at.</param>
/// <param name="JoinedRoomId">The room's ID when the user is in it already.</param>
public sealed record ChatRoomLink(string Name, string? JoinedRoomId);

/// <param name="AvatarUrl">The space's picture as an mxc:// URI, or null to show a letter.</param>
/// <param name="RoomIds">The joined chat rooms the space directly lists, in the space's order.</param>
/// <param name="SubspaceIds">The joined subspaces the space directly lists, in the space's order.</param>
/// <param name="ParentSpaceIds">The joined spaces that list this space. Empty for root spaces.</param>
public sealed record ChatSpaceInfo(string SpaceId, string Name, string? AvatarUrl, IReadOnlyList<string> RoomIds,
    IReadOnlyList<string>? SubspaceIds = null, IReadOnlyList<string>? ParentSpaceIds = null)
{
    public IReadOnlyList<string> Subspaces => SubspaceIds ?? [];
    public IReadOnlyList<string> ParentSpaces => ParentSpaceIds ?? [];
    public string? ExplicitName { get; init; }
    public string? Topic { get; init; }
    public string? Alias { get; init; }
    public IReadOnlyList<string> AltAliases { get; init; } = [];
    public string RoomVersion { get; init; } = "1";
    public bool IsUpgraded { get; init; }
    public ChatJoinRule JoinRule { get; init; } = ChatJoinRule.Invite;
    public IReadOnlyList<string> AllowedRoomIds { get; init; } = [];
    public int JoinedMemberCount { get; init; }
    public int InvitedMemberCount { get; init; }
    public int PendingJoinRequestCount { get; init; }
    public ChatRoomPermissions Permissions { get; init; } = ChatRoomPermissions.All;
}

public sealed record ChatThreadSummary(int ReplyCount, ChatMessage? LatestReply, bool CurrentUserParticipated);

public enum ChatMessageKind
{
    Text,
    Notice,
    ServerNotice,
    Emote,
    Image,
    Video,
    Sticker,
}

/// <summary>Details of an official notice from the homeserver (<see cref="ChatMessageKind.ServerNotice"/>).</summary>
public sealed record ChatServerNotice(string? Type, string? LimitType, string? AdminContact);

/// <param name="Body">Plain text, used for previews and copying.</param>
/// <param name="ThreadRootId">Event ID of the thread's first message when this is a reply in a thread.</param>
/// <param name="ReplyToEventId">The message this one replies to.</param>
/// <param name="Reactions">The reactions when the session delivered the message. Later ones come as events.</param>
/// <param name="IsEdited">The text is from an edit.</param>
/// <param name="IsDeleted">The sender or a moderator deleted the message; its text and content are empty.</param>
/// <param name="TransactionId">The ID this client sent the message with; null for messages from elsewhere.</param>
/// <param name="MentionsCurrentUser">The sender mentioned the current user.</param>
/// <param name="ServerNotice">Details when <see cref="Kind"/> is <see cref="ChatMessageKind.ServerNotice"/>.</param>
public sealed record ChatMessage(
    string RoomId,
    string EventId,
    ChatUser Sender,
    DateTimeOffset Timestamp,
    ChatMessageKind Kind,
    string Body,
    MessageDocument Content,
    bool IsEncrypted,
    string? ThreadRootId = null,
    string? ReplyToEventId = null,
    IReadOnlyList<ChatReaction>? Reactions = null,
    bool IsEdited = false,
    bool IsDeleted = false,
    string? TransactionId = null,
    bool MentionsCurrentUser = false,
    ChatServerNotice? ServerNotice = null,
    ChatThreadSummary? Thread = null);

/// <param name="Messages">Oldest first.</param>
/// <param name="HasMore">False when the page reached the start of the room, or the newest message when loading newer ones.</param>
public sealed record HistoryPage(IReadOnlyList<ChatMessage> Messages, bool HasMore);

/// <summary>One page of search results.</summary>
/// <param name="Messages">Newest first.</param>
/// <param name="Highlights">Words to highlight in the results, including forms of the searched words the server matched.</param>
/// <param name="TotalEstimate">About how many messages match, if the server says.</param>
/// <param name="LoadMoreAsync">Loads the next page, or null when this is the last one.</param>
public sealed record ChatSearchPage(IReadOnlyList<ChatMessage> Messages, IReadOnlyList<string> Highlights, int? TotalEstimate,
    Func<CancellationToken, Task<ChatSearchPage>>? LoadMoreAsync);

public enum ConnectionState
{
    Connecting,
    Online,
    Reconnecting,
    Stopped,
    /// <summary>The server's administrator locked the account. The detail says why; the stored session stays.</summary>
    Locked,
}

public enum ChatContactKind
{
    Email,
    Phone,
    Other,
}

public sealed record ChatContactAddress(ChatContactKind Kind, string Address)
{
    internal object? Native { get; init; }
}

public interface IEmailVerification
{
    string Email { get; }
    bool RequiresCode { get; }
    Task ResendAsync(CancellationToken cancellationToken);
    Task SubmitCodeAsync(string code, CancellationToken cancellationToken);
    Task CompleteAsync(string currentPassword, CancellationToken cancellationToken);
}

public interface IPasswordReset : IDisposable
{
    string Email { get; }
    bool RequiresCode { get; }
    Task ResendAsync(CancellationToken cancellationToken);
    Task SubmitCodeAsync(string code, CancellationToken cancellationToken);
    Task CompleteAsync(string newPassword, bool signOutOtherDevices, CancellationToken cancellationToken);
}

public enum ChatAccountManagementAction
{
    Profile,
    DevicesList,
    DeviceView,
    DeviceDelete,
    AccountDeactivate,
    CrossSigningReset,
}

public interface IEncryptionReset
{
    Uri? ApprovalUrl { get; }
    Task<string> CompleteAsync(CancellationToken cancellationToken);
}

public sealed record ChatServerSupport(Uri? SupportPage, IReadOnlyList<ChatServerContact> Contacts);

public sealed record ChatServerContact(string Role, string? UserId, string? EmailAddress);

public abstract record ChatEvent;

/// <summary>The user is in this room: at the start of the session, or after joining.</summary>
/// <param name="LatestMessage">The room's newest message, for the room list, or null when the session holds none.</param>
public sealed record RoomJoined(ChatRoomInfo Room, ChatMessage? LatestMessage) : ChatEvent;

public sealed record RoomUpdated(ChatRoomInfo Room) : ChatEvent;

/// <summary>
/// Someone invited the user to a room or space. It waits for an answer; an unanswered invite comes again in the next
/// session.
/// </summary>
/// <param name="Name">The room's name, else its alias, else the inviter's name, since direct chats have no name.</param>
public sealed record InviteReceived(string RoomId, string Name, ChatUser From, string? Topic, bool IsDirect, bool IsSpace) : ChatEvent;

/// <summary>The user left the room, or was kicked or banned.</summary>
/// <param name="Removal">Set when someone else removed the user.</param>
public sealed record RoomLeft(string RoomId, ChatRemoval? Removal = null) : ChatEvent;

/// <summary>The user's spaces in their order. Comes at the start and after any change to a space or its rooms.</summary>
public sealed record SpacesChanged(IReadOnlyList<ChatSpaceInfo> Spaces) : ChatEvent;

/// <summary>A room's or space's power levels changed.</summary>
public sealed record PowerLevelsChanged(string RoomId) : ChatEvent;

/// <summary>Rooms the user knocked on and is waiting to join. Comes at the start and on every change.</summary>
public sealed record KnockedRoomsChanged(IReadOnlyList<ChatKnockedRoom> Rooms) : ChatEvent;

/// <summary>Someone asked to join a room where the user can invite and kick members.</summary>
public sealed record JoinRequestReceived(string RoomId, string RoomName, ChatUser From, string? Reason) : ChatEvent;

public sealed record MessageReceived(ChatRoomInfo Room, ChatMessage Message) : ChatEvent;

/// <summary>
/// The session missed messages in the room, usually after being offline for a while. The messages that follow come
/// after a gap, so the room's loaded messages should be loaded again.
/// </summary>
public sealed record MessagesSkipped(string RoomId) : ChatEvent;

/// <summary>A message was edited or deleted.</summary>
/// <param name="Message">The message as it is now, or null when the session doesn't hold it.</param>
public sealed record MessageUpdated(string RoomId, string EventId, ChatMessage? Message) : ChatEvent;

/// <param name="Key">Usually an emoji. A user reacts at most once with the same key.</param>
public sealed record ReactionReceived(string RoomId, string TargetEventId, string Key, ChatUser Sender) : ChatEvent;

public sealed record ReactionRemoved(string RoomId, string TargetEventId, string Key, ChatUser Sender) : ChatEvent;

/// <summary>The reactions of a message changed.</summary>
/// <param name="Reactions">All reactions the message has now, or null when the session doesn't hold the message.</param>
public sealed record ReactionsChanged(string RoomId, string TargetEventId, IReadOnlyList<ChatReaction>? Reactions) : ChatEvent;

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
public sealed record InvitesBlockedChanged(bool Blocked) : ChatEvent;

/// <summary>The current user changed their name or picture in another app.</summary>
public sealed record ProfileChanged(ChatUser User) : ChatEvent;

/// <summary>A user's presence or status text changed. Comes for the current user too.</summary>
public sealed record PresenceChanged(string UserId, ChatPresence Presence) : ChatEvent;

/// <summary>Another device of the user asks this one to verify it. Ignoring it is fine; it expires.</summary>
public sealed record DeviceVerificationRequested(IDeviceVerificationRequest Request) : ChatEvent;

/// <summary>Another user asks to confirm identities by comparing emojis. Ignoring it is fine; it expires.</summary>
public sealed record UserVerificationRequested(IUserVerificationRequest Request) : ChatEvent;

/// <summary>The account's encryption state or key backup state changed.</summary>
public sealed record DeviceSecurityChanged(DeviceSecurity Security, ChatKeyBackupState KeyBackupState = ChatKeyBackupState.None) : ChatEvent;

/// <summary>A user's encryption verification or warning state changed.</summary>
public sealed record UserEncryptionChanged(string UserId, ChatUserEncryption Encryption) : ChatEvent;

/// <summary>A problem the session keeps running through, like a message that could not be decrypted.</summary>
public sealed record IssueReported(string Message, string? RoomId) : ChatEvent;
