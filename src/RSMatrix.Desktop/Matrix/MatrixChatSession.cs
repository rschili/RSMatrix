using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Models;
using ConnectionChanged = RSMatrix.Desktop.Chat.ConnectionChanged;
using PresenceChanged = RSMatrix.Desktop.Chat.PresenceChanged;
using ProfileChanged = RSMatrix.Desktop.Chat.ProfileChanged;
using VerificationEmoji = RSMatrix.Desktop.Chat.VerificationEmoji;

namespace RSMatrix.Desktop.Matrix;

/// <param name="Password">Needed to log in. Resuming a stored session only needs it after the server ended the session.</param>
/// <param name="Homeserver">Only used to log in; a stored session knows its homeserver.</param>
/// <param name="RecoveryKeyFile">
/// For development: the recovery key is read from this file when signing in, and written to it after setting up or
/// resetting encryption, so fresh test runs don't ask for it.
/// </param>
/// <param name="DeviceName">The name other apps show for a new device. Without it, <see cref="DefaultDeviceName"/> is used.</param>
public sealed record MatrixLogin(string UserId, string? Password, Uri? Homeserver, string? RecoveryKeyFile = null,
    string? DeviceName = null);

/// <summary>Inputs for creating a new account on a legacy password homeserver.</summary>
public sealed record MatrixRegistration(string Server, string Username, string Password, string? RegistrationToken,
    bool AcceptTerms, string? RecoveryKeyFile = null, string? DeviceName = null);

/// <summary>
/// Connects the UI to a homeserver through <see cref="MatrixClient"/>.
/// Workarounds for things RSMatrix does not offer yet are kept in this class.
/// </summary>
public sealed class MatrixChatSession : IChatSession
{
    private readonly MatrixClient _client;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger _logger;
    private readonly Channel<ChatEvent> _events = Channel.CreateUnbounded<ChatEvent>(new() { SingleReader = true });
    private readonly Task _pumps;

    internal const int MaxCachedAttachments = 2000;

    private readonly ConcurrentDictionary<string, Room> _rooms = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, User> _usersById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _joinedSpaceIds = new(StringComparer.Ordinal);
    // The UI refers to media by mxc:// URI. Files of messages download through their attachment, which can decrypt them.
    private readonly Lock _attachmentsLock = new();
    private readonly OrderedDictionary<string, Attachment> _attachmentsByUri = new(StringComparer.Ordinal);

    private readonly string? _recoveryKeyFile;
    private readonly ConcurrentDictionary<string, RoomInvite> _invitesByRoomId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string RoomId, string UserId), JoinRequest> _joinRequests = new();
    // The receipts forwarded last per room (and per thread), so a change forwards only the ones that moved.
    private readonly Dictionary<string, IReadOnlyList<ReadReceipt>> _forwardedReceipts = new(StringComparer.Ordinal);
    private readonly Dictionary<(string RoomId, string ThreadRootId), IReadOnlyList<ReadReceipt>> _forwardedThreadReceipts = new();

    private MatrixChatSession(MatrixClient client, ILogger logger, string? recoveryKeyFile)
    {
        _client = client;
        _logger = logger;
        _recoveryKeyFile = recoveryKeyFile;
        ServerName = client.CurrentUser.UserId.Domain.ToString();
        // Drain updates already buffered by the initial or resumed sync before announcing Online, so offline messages
        // arrive in chronological order and don't trigger live alerts.
        List<Update> initialUpdates = [];
        while (client.Updates.TryRead(out var update))
            initialUpdates.Add(update);
        var roomsWithInitialMessages = initialUpdates
            .Select(u => u.Value)
            .OfType<NewMessage>()
            .Select(m => m.Message.Room.RoomId.Full)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var room in client.Rooms)
            AddRoom(room, includeLatestMessage: !roomsWithInitialMessages.Contains(room.RoomId.Full));
        WriteSpaces();
        WriteKnockedRooms();
        foreach (var update in initialUpdates)
        {
            if (update.Value is Models.ConnectionChanged { IsOnline: true })
                continue;
            ForwardUpdate(update);
        }
        _events.Writer.TryWrite(new ConnectionChanged(ConnectionState.Online, null));
        _pumps = ForwardUpdatesAsync();
    }

    public ChatUser CurrentUser => new(_client.CurrentUser.UserId.Full, _client.CurrentUser.DisplayName, _client.CurrentUser.AvatarUrl);

    public ChatPresence? CurrentUserPresence => ToChatPresence(_client.CurrentUser);

    public string ServerName { get; }

    private static readonly OAuthClientInfo DesktopOAuthClient =
        new("RSMatrix", new Uri("https://github.com/rschili/RSMatrix"));

    public ChatServer Server => new(_client.Homeserver.AbsoluteUri.TrimEnd('/'), _client.ServerSpecVersions);

    public bool ManagesAccountInBrowser => _client.ManagesAccountInBrowser;

    public Uri? GetAccountManagementUrl(ChatAccountManagementAction? action = null, string? deviceId = null)
    {
        AccountManagementAction? sdkAction = action switch
        {
            null => null,
            ChatAccountManagementAction.Profile => AccountManagementAction.Profile,
            ChatAccountManagementAction.DevicesList => AccountManagementAction.DevicesList,
            ChatAccountManagementAction.DeviceView => AccountManagementAction.DeviceView,
            ChatAccountManagementAction.DeviceDelete => AccountManagementAction.DeviceDelete,
            ChatAccountManagementAction.AccountDeactivate => AccountManagementAction.AccountDeactivate,
            ChatAccountManagementAction.CrossSigningReset => AccountManagementAction.CrossSigningReset,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        return _client.GetAccountManagementUrl(sdkAction, deviceId);
    }

    public static Task<ServerAuthOptions> GetAuthOptionsAsync(string server, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
        => MatrixClient.GetAuthOptionsAsync(server, loggerFactory.CreateLogger<MatrixClient>(), cancellationToken);

    /// <summary>Signs in or creates an account through the OAuth 2.0 browser flow using a local loopback callback.</summary>
    public static async Task<MatrixChatSession> ConnectOAuthAsync(string server, bool createAccount, string? loginHint,
        string? deviceName, string? recoveryKeyFile, Action<Uri> openBrowser, LocalData localData,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var recoveryKey = recoveryKeyFile is { } path && File.Exists(path)
            ? (await File.ReadAllTextAsync(path, cancellationToken)).Trim()
            : null;
        var logger = loggerFactory.CreateLogger<MatrixClient>();
        using var callback = new LoopbackCallback(isAccountCreation: createAccount);
        // Keep the caller's synchronization context through openBrowser so UI updates and Launcher run on the UI thread.
        using var login = await MatrixClient.StartBrowserLoginAsync(
            server, callback.RedirectUri, DesktopOAuthClient, createAccount: createAccount, loginHint: loginHint,
            logger: logger, cancellationToken: cancellationToken);
        openBrowser(login.Url);
        var callbackUri = await callback.WaitForCallbackAsync(cancellationToken).ConfigureAwait(false);
        var client = await login.CompleteAsync(
            callbackUri, storeDirectory: localData.StoreDirectory,
            deviceDisplayName: deviceName ?? DefaultDeviceName.Get(),
            recoveryKey: recoveryKey, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new MatrixChatSession(client, loggerFactory.CreateLogger<MatrixChatSession>(), recoveryKeyFile);
    }

    /// <summary>Creates a new account on a legacy password homeserver and opens its session.</summary>
    public static async Task<MatrixChatSession> RegisterAsync(MatrixRegistration registration, LocalData localData,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger<MatrixClient>();
        var client = await MatrixClient.CreateAccountAsync(
            registration.Server,
            registration.Username,
            registration.Password,
            registrationToken: registration.RegistrationToken,
            acceptTerms: registration.AcceptTerms,
            deviceDisplayName: registration.DeviceName ?? DefaultDeviceName.Get(),
            storeDirectory: localData.StoreDirectory,
            logger: logger,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new MatrixChatSession(client, loggerFactory.CreateLogger<MatrixChatSession>(), registration.RecoveryKeyFile);
    }

    /// <summary>
    /// Resumes the account's stored session, or logs in with the password if there is none or the server deleted
    /// the device.
    /// </summary>
    public static async Task<MatrixChatSession> ConnectAsync(MatrixLogin login, LocalData localData,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var recoveryKey = login.RecoveryKeyFile is { } recoveryKeyFile && File.Exists(recoveryKeyFile)
            ? (await File.ReadAllTextAsync(recoveryKeyFile, cancellationToken).ConfigureAwait(false)).Trim()
            : null;
        var logger = loggerFactory.CreateLogger<MatrixClient>();
        MatrixClient? client = null;
        if (MatrixClient.GetStoredSession(localData.StoreDirectory, login.UserId) is { } stored)
        {
            try
            {
                client = await MatrixClient.ResumeAsync(stored, login.Password, logger, recoveryKey, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (SessionEndedException) when (login.Password != null)
            {
                // Logging in below creates a new device.
            }
        }
        client ??= await MatrixClient.LoginAsync(login.UserId,
            login.Password ?? throw new InvalidOperationException("Enter the password to sign in."),
            deviceDisplayName: login.DeviceName ?? DefaultDeviceName.Get(), storeDirectory: localData.StoreDirectory,
            homeserver: login.Homeserver, logger: logger,
            recoveryKey: recoveryKey, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new MatrixChatSession(client, loggerFactory.CreateLogger<MatrixChatSession>(), login.RecoveryKeyFile);
    }

    public IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken)
        => _events.Reader.ReadAllAsync(cancellationToken);

    public Task<string> SendTextAsync(string roomId, string text, IReadOnlyList<TextMention> mentions, string? replyToEventId,
        string? threadRootId, string transactionId, CancellationToken cancellationToken)
        => GetRoom(roomId).SendMessageAsync(text, ToHtml(text, mentions), replyToId: replyToEventId, threadRootId: threadRootId,
            mentions: ToUserIds(mentions), transactionId: transactionId, cancellationToken: cancellationToken);

    public long? MaxUploadSize => _client.MaxUploadSize;

    public async Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
        string transactionId, CancellationToken cancellationToken)
    {
        var room = GetRoom(roomId);
        await using var content = file.OpenContent();
        if (file.Image is not { } image)
        {
            return await room.SendFileAsync(content, file.MimeType, file.FileName, replyToId: replyToEventId, threadRootId: threadRootId,
                transactionId: transactionId, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        var thumbnail = image.Thumbnail is { } t ? new ThumbnailUpload(t.Content, t.MimeType, t.Width, t.Height) : null;
        return await room.SendImageAsync(content, file.MimeType, file.FileName, image.Width, image.Height, thumbnail,
            replyToId: replyToEventId, threadRootId: threadRootId, transactionId: transactionId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<HistoryPage> LoadHistoryAsync(string roomId, string? beforeEventId, int limit, CancellationToken cancellationToken)
    {
        var room = GetRoom(roomId);
        var messages = beforeEventId == null
            ? await room.GetMessagesAsync(limit, cancellationToken: cancellationToken).ConfigureAwait(false)
            : await room.GetMessagesAsync(limit, beforeEventId, cancellationToken).ConfigureAwait(false);
        return new HistoryPage(messages.Select(ToChatMessage).ToList(), messages.Count == limit);
    }

    public async Task<IReadOnlyList<ChatMessage>> LoadMessagesAroundAsync(string roomId, string eventId, int limit, CancellationToken cancellationToken)
        => (await GetRoom(roomId).GetMessagesAroundAsync(eventId, limit, cancellationToken).ConfigureAwait(false)).Select(ToChatMessage).ToList();

    public async Task<HistoryPage> LoadNewerHistoryAsync(string roomId, string afterEventId, int limit, CancellationToken cancellationToken)
    {
        var messages = await GetRoom(roomId).GetNewerMessagesAsync(limit, afterEventId, cancellationToken).ConfigureAwait(false);
        return new HistoryPage(messages.Select(ToChatMessage).ToList(), messages.Count == limit);
    }

    public async Task<ChatSearchPage> SearchMessagesAsync(string roomId, string searchTerm, CancellationToken cancellationToken)
        => ToChatSearchPage(await GetRoom(roomId).SearchMessagesAsync(searchTerm, cancellationToken: cancellationToken).ConfigureAwait(false));

    private ChatSearchPage ToChatSearchPage(MessageSearchPage page)
        => new(page.Messages.Select(ToChatMessage).ToList(), page.Highlights, page.TotalEstimate,
            page.HasMore ? async ct => ToChatSearchPage(await page.GetNextAsync(ct).ConfigureAwait(false)) : null);

    public Task EditMessageAsync(string roomId, string eventId, string text, IReadOnlyList<TextMention> mentions,
        CancellationToken cancellationToken)
        => GetRoom(roomId).EditMessageAsync(eventId, text, ToHtml(text, mentions), ToUserIds(mentions), cancellationToken);

    /// <summary>Text without mentions goes out as plain text only.</summary>
    private static string? ToHtml(string text, IReadOnlyList<TextMention> mentions)
        => mentions.Count == 0 ? null : MentionText.ToHtml(text, mentions);

    private static List<MatrixId>? ToUserIds(IReadOnlyList<TextMention> mentions)
        => mentions.Count == 0 ? null : mentions.Select(m => m.UserId).Distinct().Select(ToUserId).ToList();

    public Task DeleteMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => GetRoom(roomId).RedactEventAsync(eventId, cancellationToken: cancellationToken);

    public Task PinMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => GetRoom(roomId).PinMessageAsync(eventId, cancellationToken);

    public Task UnpinMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => GetRoom(roomId).UnpinMessageAsync(eventId, cancellationToken);

    public async Task SendReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
    {
        await GetRoom(roomId).SendReactionAsync(targetEventId, key, cancellationToken).ConfigureAwait(false);
        _events.Writer.TryWrite(new ReactionReceived(roomId, targetEventId, key, CurrentUser));
    }

    public async Task RemoveReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
    {
        var message = await GetRoom(roomId).GetMessageAsync(targetEventId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The server doesn't have this message anymore.");
        await message.RemoveReactionAsync(key, cancellationToken).ConfigureAwait(false);
        _events.Writer.TryWrite(new ReactionRemoved(roomId, targetEventId, key, CurrentUser));
    }

    public async Task<ChatMessage?> GetMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => await GetRoom(roomId).GetMessageAsync(eventId, cancellationToken).ConfigureAwait(false) is { } message
            ? ToChatMessage(message)
            : null;

    public async Task<string> GetMessageSourceAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => await GetRoom(roomId).GetMessageAsync(eventId, cancellationToken).ConfigureAwait(false) is { } message
            ? await message.GetSourceAsync(cancellationToken).ConfigureAwait(false)
            : throw new InvalidOperationException("The server doesn't have this message anymore.");

    public async Task<string?> GetFirstUnreadEventIdAsync(string roomId, CancellationToken cancellationToken)
    {
        try
        {
            return (await GetRoom(roomId).GetFirstUnreadMessageAsync(cancellationToken).ConfigureAwait(false))?.Id;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not find the first unread message in {RoomId}.", roomId);
            throw;
        }
    }

    public Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken)
        => GetRoom(roomId).MarkAsReadAsync(cancellationToken);

    public async Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken)
    {
        if (await GetRoom(roomId).GetMessageAsync(eventId, cancellationToken).ConfigureAwait(false) is { } message)
            await message.MarkAsReadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChatThreadsPage> GetThreadsAsync(string roomId, bool participatedOnly, int limit, CancellationToken cancellationToken)
    {
        var page = await GetRoom(roomId).GetThreadsAsync(participatedOnly, limit, cancellationToken).ConfigureAwait(false);
        return ToChatThreadsPage(page);
    }

    private ChatThreadsPage ToChatThreadsPage(ThreadsPage page)
        => new(page.Threads.Select(ToChatMessage).ToList(), page.HasMore,
            page.HasMore ? async ct => ToChatThreadsPage(await page.GetNextAsync(ct).ConfigureAwait(false)) : null);

    public Task MarkThreadAsReadAsync(string roomId, string threadRootId, CancellationToken cancellationToken)
        => GetRoom(roomId).MarkThreadAsReadAsync(threadRootId, cancellationToken);

    public async Task<IReadOnlyList<ChatReaction>?> GetReactionsAsync(string roomId, string eventId, CancellationToken cancellationToken)
    {
        var message = await GetRoom(roomId).GetMessageAsync(eventId, cancellationToken).ConfigureAwait(false);
        return message == null ? null : ToChatReactions(await message.GetReactionsAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
    {
        var room = GetRoom(roomId);
        var members = await room.GetMembersAsync(cancellationToken).ConfigureAwait(false);
        var permissions = room.Permissions;
        return members
            .Select(u =>
            {
                _usersById[u.User.UserId.Full] = u.User;
                return new ChatMember(ToChatUser(u), u.Membership == Membership.Invite,
                    ToChatPresence(u.User), u.Role switch
                    {
                        RoomRole.Creator => ChatRole.Creator,
                        RoomRole.Admin => ChatRole.Admin,
                        RoomRole.Moderator => ChatRole.Moderator,
                        _ => ChatRole.User,
                    }, _client.IgnoredUsers.Contains(u.User.UserId), permissions.CanKick(u.User.UserId), permissions.CanBan(u.User.UserId),
                    _client.NotificationSettings.MutedUsers.Contains(u.User.UserId), ToChatUserEncryption(u.User));
            })
            .ToList();
    }

    public async Task<IReadOnlyList<ChatBan>> GetBannedUsersAsync(string roomId, CancellationToken cancellationToken)
    {
        var room = GetRoom(roomId);
        var bans = await room.GetBannedUsersAsync(cancellationToken).ConfigureAwait(false);
        var permissions = room.Permissions;
        return bans.Select(ban => new ChatBan(ToChatUser(ban.User), ban.BannedBy is { } by ? ToChatUser(by) : null, ban.Reason,
            permissions.CanUnban(ban.User.User.UserId))).ToList();
    }

    public async Task<IReadOnlyList<ChatJoinRequest>> GetJoinRequestsAsync(string roomId, CancellationToken cancellationToken)
    {
        var room = GetRoom(roomId);
        await room.GetMembersAsync(cancellationToken).ConfigureAwait(false);
        var permissions = room.Permissions;
        var stateEvents = room.StateEvents;
        return room.Users.Values
            .Where(u => u.Membership == Membership.Knock)
            .Select(u =>
            {
                var reason = stateEvents.TryGetValue(("m.room.member", u.User.UserId.Full), out var ev)
                    && ev.Content.ValueKind == System.Text.Json.JsonValueKind.Object
                    && ev.Content.TryGetProperty("reason", out var reasonProp)
                    && reasonProp.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(reasonProp.GetString())
                    ? reasonProp.GetString() : null;
                return new ChatJoinRequest(ToChatUser(u), reason, permissions.Invite, permissions.CanKick(u.User.UserId));
            })
            .ToList();
    }

    public Task KickAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken)
        => GetRoom(roomId).KickAsync(ToUserId(userId), reason, cancellationToken);

    public Task BanAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken)
        => GetRoom(roomId).BanAsync(ToUserId(userId), reason, cancellationToken);

    public Task UnbanAsync(string roomId, string userId, CancellationToken cancellationToken)
        => GetRoom(roomId).UnbanAsync(ToUserId(userId), cancellationToken: cancellationToken);

    /// <summary>People the client knows show with their name; others with their ID.</summary>
    public IReadOnlyList<ChatUser> IgnoredUsers => ResolveUsers(_client.IgnoredUsers);

    private IReadOnlyList<ChatUser> ResolveUsers(IEnumerable<MatrixId> userIds) => userIds
        .Select(id => _client.Rooms.Select(room => room.Users.GetValueOrDefault(id)).OfType<RoomUser>().FirstOrDefault() is { } known
            ? new ChatUser(id.Full, known.User.DisplayName, known.User.AvatarUrl ?? known.AvatarUrl)
            : new ChatUser(id.Full, id.Full))
        .ToList();

    public Task IgnoreUserAsync(string userId, CancellationToken cancellationToken)
        => _client.IgnoreUserAsync(ToUserId(userId), cancellationToken);

    public Task UnignoreUserAsync(string userId, CancellationToken cancellationToken)
        => _client.UnignoreUserAsync(ToUserId(userId), cancellationToken);

    public bool CanBlockInvites => _client.Capabilities.BlockInvites;

    public bool InvitesBlocked => _client.InvitesBlocked;

    public Task SetInvitesBlockedAsync(bool blocked, CancellationToken cancellationToken)
        => _client.SetInvitesBlockedAsync(blocked, cancellationToken);

    private static MatrixId ToUserId(string userId)
        => UserId.TryParse(userId.Trim(), out var id) && id != null
            ? id : throw new ArgumentException($"\"{userId}\" isn't a Matrix ID like @alice:example.org.", nameof(userId));

    public Task SetTypingAsync(string roomId, bool isTyping, CancellationToken cancellationToken)
        => GetRoom(roomId).SetTypingAsync(isTyping, cancellationToken);

    public Task SetPresenceAsync(PresenceState state, CancellationToken cancellationToken)
        => _client.SetPresenceAsync(state switch
        {
            PresenceState.Away => Presence.Unavailable,
            PresenceState.Offline => Presence.Offline,
            _ => Presence.Online,
        }, cancellationToken);

    public Task SetStatusMessageAsync(string? statusMessage, CancellationToken cancellationToken)
        => _client.SetStatusMessageAsync(statusMessage, cancellationToken);

    public Task SetDisplayNameAsync(string name, CancellationToken cancellationToken)
        => _client.SetDisplayNameAsync(name, cancellationToken);

    public async Task SetAvatarAsync(EncodedImage picture, CancellationToken cancellationToken)
    {
        using var content = new MemoryStream(picture.Content, writable: false);
        await _client.SetAvatarAsync(content, picture.MimeType, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task RemoveAvatarAsync(CancellationToken cancellationToken)
        => _client.RemoveAvatarAsync(cancellationToken);

    public DeviceSecurity Security => ToDeviceSecurity(_client.EncryptionState);

    public ChatKeyBackupState KeyBackupState => ToChatKeyBackupState(_client.KeyBackupState);

    public ChatUserEncryption? GetUserEncryption(string userId)
        => TryFindUser(userId) is { } user ? ToChatUserEncryption(user) : null;

    public Task AcceptUserEncryptionChangeAsync(string userId, CancellationToken cancellationToken)
        => TryFindUser(userId) is { } user ? user.AcceptEncryptionChangeAsync(cancellationToken) : Task.CompletedTask;

    private User? TryFindUser(string userId)
    {
        if (_client.CurrentUser.UserId.Full == userId)
            return _client.CurrentUser;
        if (_usersById.TryGetValue(userId, out var cached))
            return cached;
        if (UserId.TryParse(userId, out var id) && id != null)
        {
            foreach (var room in _rooms.Values)
            {
                if (room.Users.TryGetValue(id, out var member))
                {
                    _usersById[userId] = member.User;
                    return member.User;
                }
            }
        }
        return null;
    }

    public bool HasRecoveryKey => _client.HasRecoveryKey;

    public async Task<string> SetUpEncryptionAsync(CancellationToken cancellationToken)
        => await KeepRecoveryKeyAsync(await _client.SetUpEncryptionAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    public async Task VerifyWithRecoveryKeyAsync(string recoveryKey, CancellationToken cancellationToken)
    {
        await _client.VerifyWithRecoveryKeyAsync(recoveryKey, cancellationToken).ConfigureAwait(false);
        await KeepRecoveryKeyAsync(recoveryKey).ConfigureAwait(false);
    }

    public async Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken)
        => await KeepRecoveryKeyAsync(await _client.ResetEncryptionAsync(password, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    public async Task<IEncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken)
        => new MatrixEncryptionReset(await _client.StartEncryptionResetAsync(cancellationToken).ConfigureAwait(false), KeepRecoveryKeyAsync);

    private sealed class MatrixEncryptionReset(EncryptionReset reset, Func<string, Task<string>> keepRecoveryKey) : IEncryptionReset
    {
        public Uri? ApprovalUrl => reset.ApprovalUrl;

        public async Task<string> CompleteAsync(CancellationToken cancellationToken)
            => await keepRecoveryKey(await reset.CompleteAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }

    public async Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken)
        => await KeepRecoveryKeyAsync(await _client.CreateRecoveryKeyAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    public async Task<IEmojiVerification> VerifyFromOtherDeviceAsync(CancellationToken cancellationToken)
    {
        try
        {
            return new EmojiVerificationAdapter(await _client.RequestDeviceVerificationAsync(cancellationToken).ConfigureAwait(false),
                isUserVerification: false);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not ask other devices to verify this one.");
            throw new InvalidOperationException("No other device where you're signed in can verify this one.", ex);
        }
    }

    public async Task<IEmojiVerification> VerifyUserAsync(string userId, CancellationToken cancellationToken)
    {
        var verification = await _client.VerifyUserAsync(MatrixId.Parse(userId), cancellationToken).ConfigureAwait(false);
        return new EmojiVerificationAdapter(verification, isUserVerification: true);
    }

    /// <summary>Puts the SDK's emoji verification into the app's words.</summary>
    private sealed class EmojiVerificationAdapter(EmojiVerification verification, bool isUserVerification) : IEmojiVerification
    {
        public async Task<IReadOnlyList<VerificationEmoji>> GetEmojisAsync(CancellationToken cancellationToken)
        {
            try
            {
                var emojis = await verification.GetEmojisAsync(cancellationToken).ConfigureAwait(false);
                return emojis.Select(e => new VerificationEmoji(e.Symbol, e.Name)).ToList();
            }
            catch (VerificationCancelledException ex)
            {
                throw Describe(ex);
            }
        }

        public async Task ConfirmAsync(CancellationToken cancellationToken)
        {
            try
            {
                await verification.ConfirmAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (VerificationCancelledException ex)
            {
                throw Describe(ex);
            }
        }

        public ValueTask DisposeAsync() => verification.DisposeAsync();

        private InvalidOperationException Describe(VerificationCancelledException ex) => new(ex.Code switch
        {
            "m.user" => isUserVerification ? "The other user cancelled." : "The other device cancelled.",
            "m.timeout" => isUserVerification ? "The other user didn't answer in time." : "The other device didn't answer in time.",
            "m.mismatched_sas" => isUserVerification
                ? "The other user reported that the emojis didn't match."
                : "The other device reported that the emojis don't match.",
            _ => isUserVerification ? $"Verification stopped: {ex.Message}" : $"The other device stopped: {ex.Message}",
        }, ex);
    }

    public Task SignOutAsync(CancellationToken cancellationToken) => _client.LogoutAsync(cancellationToken);

    public async Task<IReadOnlyList<ChatDevice>> GetDevicesAsync(CancellationToken cancellationToken)
        => (await _client.GetDevicesAsync(cancellationToken).ConfigureAwait(false))
            .Select(d => new ChatDevice(d.DeviceId, d.DisplayName, d.LastSeen, d.LastSeenIp, d.IsCurrent, d.IsVerified))
            .ToList();

    public Task RenameDeviceAsync(string deviceId, string name, CancellationToken cancellationToken)
        => _client.RenameDeviceAsync(deviceId, name, cancellationToken);

    public Task SignOutDeviceAsync(string deviceId, string password, CancellationToken cancellationToken)
        => _client.DeleteDeviceAsync(deviceId, password, cancellationToken);

    public bool CanChangePassword => _client.Capabilities.ChangePassword;

    public async Task ChangePasswordAsync(string currentPassword, string newPassword, bool signOutOtherDevices, CancellationToken cancellationToken)
    {
        try
        {
            await _client.ChangePasswordAsync(currentPassword, newPassword, signOutOtherDevices, cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (TryDescribePasswordError(ex) is { } message)
        {
            throw new InvalidOperationException(message, ex);
        }
    }

    public bool CanChangeContactAddresses => _client.Capabilities.ChangeContactAddresses;

    public async Task<IReadOnlyList<ChatContactAddress>> GetContactAddressesAsync(CancellationToken cancellationToken)
    {
        var contacts = await _client.GetContactAddressesAsync(cancellationToken).ConfigureAwait(false);
        return contacts.Select(c => new ChatContactAddress(c.Kind switch
        {
            ContactKind.Email => ChatContactKind.Email,
            ContactKind.Phone => ChatContactKind.Phone,
            _ => ChatContactKind.Other,
        }, c.Address) { Native = c }).ToList();
    }

    public async Task<IEmailVerification> StartAddEmailAsync(string email, CancellationToken cancellationToken)
    {
        try
        {
            return new MatrixEmailVerification(await _client.StartAddEmailAsync(email, cancellationToken).ConfigureAwait(false));
        }
        catch (MatrixResponseException ex) when (TryDescribeAccountError(ex, requiresCode: false) is { } message)
        {
            throw new InvalidOperationException(message, ex);
        }
    }

    public Task RemoveContactAddressAsync(ChatContactAddress contact, CancellationToken cancellationToken)
    {
        var native = contact.Native as ContactAddress ?? new ContactAddress(contact.Kind switch
        {
            ChatContactKind.Email => ContactKind.Email,
            ChatContactKind.Phone => ContactKind.Phone,
            _ => ContactKind.Other,
        }, contact.Address, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        return _client.RemoveContactAddressAsync(native, cancellationToken);
    }

    public Task DeactivateAccountAsync(string currentPassword, bool erase, CancellationToken cancellationToken)
        => _client.DeactivateAccountAsync(currentPassword, erase, cancellationToken);

    public async Task<ChatServerSupport?> GetServerSupportAsync(CancellationToken cancellationToken)
    {
        var support = await _client.GetServerSupportAsync(cancellationToken).ConfigureAwait(false);
        if (support == null)
            return null;
        return new ChatServerSupport(support.SupportPage,
            support.Contacts.Select(c => new ChatServerContact(c.Role, c.UserId?.Full, c.EmailAddress)).ToList());
    }

    private sealed class MatrixEmailVerification(EmailVerification inner) : IEmailVerification
    {
        public string Email => inner.Email;
        public bool RequiresCode => inner.RequiresCode;

        public async Task ResendAsync(CancellationToken cancellationToken)
        {
            try
            {
                await inner.ResendAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex) when (TryDescribeAccountError(ex, RequiresCode) is { } message)
            {
                throw new InvalidOperationException(message, ex);
            }
        }

        public async Task SubmitCodeAsync(string code, CancellationToken cancellationToken)
        {
            try
            {
                await inner.SubmitCodeAsync(code, cancellationToken).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex) when (TryDescribeAccountError(ex, RequiresCode) is { } message)
            {
                throw new InvalidOperationException(message, ex);
            }
        }

        public async Task CompleteAsync(string currentPassword, CancellationToken cancellationToken)
        {
            try
            {
                await inner.CompleteAsync(currentPassword, cancellationToken).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex) when (TryDescribeAccountError(ex, RequiresCode) is { } message)
            {
                throw new InvalidOperationException(message, ex);
            }
        }
    }

    internal static async Task<IPasswordReset> StartPasswordResetAsync(string server, string email, ILogger? logger,
        CancellationToken cancellationToken)
    {
        try
        {
            return new MatrixPasswordReset(await MatrixClient.StartPasswordResetAsync(server, email, logger, cancellationToken).ConfigureAwait(false));
        }
        catch (MatrixResponseException ex) when (TryDescribeAccountError(ex, requiresCode: false) is { } message)
        {
            throw new InvalidOperationException(message, ex);
        }
    }

    private sealed class MatrixPasswordReset(PasswordReset inner) : IPasswordReset
    {
        public string Email => inner.Email;
        public bool RequiresCode => inner.RequiresCode;

        public async Task ResendAsync(CancellationToken cancellationToken)
        {
            try
            {
                await inner.ResendAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex) when (TryDescribeAccountError(ex, RequiresCode) is { } message)
            {
                throw new InvalidOperationException(message, ex);
            }
        }

        public async Task SubmitCodeAsync(string code, CancellationToken cancellationToken)
        {
            try
            {
                await inner.SubmitCodeAsync(code, cancellationToken).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex) when (TryDescribeAccountError(ex, RequiresCode) is { } message)
            {
                throw new InvalidOperationException(message, ex);
            }
        }

        public async Task CompleteAsync(string newPassword, bool signOutOtherDevices, CancellationToken cancellationToken)
        {
            try
            {
                await inner.CompleteAsync(newPassword, signOutOtherDevices, cancellationToken).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex) when (TryDescribeAccountError(ex, RequiresCode) is { } message)
            {
                throw new InvalidOperationException(message, ex);
            }
        }

        public void Dispose() => inner.Dispose();
    }

    internal static string? TryDescribePasswordError(MatrixResponseException ex) => ex.ErrorCode switch
    {
        "M_WEAK_PASSWORD" => "That password is too weak. Choose a stronger password.",
        _ => null,
    };

    internal static string? TryDescribeAccountError(MatrixResponseException ex, bool requiresCode) => ex.ErrorCode switch
    {
        "M_THREEPID_AUTH_FAILED" or "M_SESSION_NOT_VALIDATED" or "M_UNAUTHORIZED" => requiresCode
            ? "Email isn't confirmed yet. Check the verification code and try again."
            : "Email isn't confirmed yet. Click the link in the confirmation email, then try again.",
        "M_THREEPID_IN_USE" => "That email address is already attached to an account on this server.",
        "M_THREEPID_NOT_FOUND" => "No account on this server uses that email address.",
        "M_THREEPID_DENIED" => "This server doesn't allow that email address.",
        "M_THREEPID_MEDIUM_NOT_SUPPORTED" => "This server doesn't support email verification.",
        "M_INVALID_PARAM" => "Enter a valid email address.",
        "M_EMAIL_SEND_ERROR" => "The server couldn't send the email. Try again later.",
        "M_WEAK_PASSWORD" => "That password is too weak. Choose a stronger password.",
        _ => null,
    };

    public ChatRoomLink? ReadRoomLink(string link)
    {
        if (!RoomLink.TryParse(link, out var roomLink))
            return null;
        var target = roomLink!.RoomIdOrAlias;
        var joined = _rooms.Values.FirstOrDefault(room => room.RoomId.Equals(target) || target.Equals(room.CanonicalAlias)
            || room.AltAliases?.Contains(target) == true);
        return new ChatRoomLink(target.Full, joined?.RoomId.Full);
    }

    public async Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        => (await _client.JoinRoomAsync(roomIdAliasOrLink, cancellationToken).ConfigureAwait(false)).RoomId.Full;

    public async Task<string> JoinReplacementRoomAsync(string roomId, CancellationToken cancellationToken)
    {
        try
        {
            return (await GetRoom(roomId).JoinReplacementRoomAsync(cancellationToken).ConfigureAwait(false)).RoomId.Full;
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_FORBIDDEN")
        {
            throw new InvalidOperationException("The new room needs an invite. Ask someone who is in it to invite you.", ex);
        }
    }

    public string? DefaultRoomVersion => _client.Capabilities.DefaultRoomVersion;

    public string ServerDomain => _client.CurrentUser.UserId.Domain.ToString();

    public async Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<MatrixId>? invites = request.InviteUserIds is { Count: > 0 }
            ? request.InviteUserIds.Select(ToUserId).ToList()
            : null;
        IReadOnlyList<MatrixId>? allowedRoomIds = request.AllowedRoomIds is { Count: > 0 }
            ? request.AllowedRoomIds.Select(ToRoomId).ToList()
            : null;
        var joinRule = request.JoinRule is { } rule
            ? ToSdkJoinRule(rule)
            : request.IsPublic ? JoinRule.Public : JoinRule.Invite;
        try
        {
            var room = await _client.CreateRoomAsync(
                request.Name,
                topic: string.IsNullOrWhiteSpace(request.Topic) ? null : request.Topic.Trim(),
                invite: invites,
                alias: string.IsNullOrWhiteSpace(request.AliasLocalpart) ? null : request.AliasLocalpart.Trim(),
                joinRule: joinRule,
                encrypted: request.IsEncrypted,
                listInDirectory: request.IsPublic && request.ListInDirectory,
                allowedRoomIds: allowedRoomIds,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(request.ParentSpaceId))
            {
                var parentSpace = GetRoom(request.ParentSpaceId);
                await parentSpace.AddChildAsync(room.RoomId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            return room.RoomId.Full;
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_ROOM_IN_USE")
        {
            throw new InvalidOperationException("That room address is already taken.", ex);
        }
    }

    public async Task<string> CreateSpaceAsync(CreateSpaceRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<MatrixId>? invites = request.InviteUserIds is { Count: > 0 }
            ? request.InviteUserIds.Select(ToUserId).ToList()
            : null;
        try
        {
            var space = await _client.CreateSpaceAsync(
                request.Name,
                topic: string.IsNullOrWhiteSpace(request.Topic) ? null : request.Topic.Trim(),
                invite: invites,
                alias: string.IsNullOrWhiteSpace(request.AliasLocalpart) ? null : request.AliasLocalpart.Trim(),
                joinRule: request.IsPublic ? JoinRule.Public : JoinRule.Invite,
                listInDirectory: request.IsPublic && request.ListInDirectory,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(request.ParentSpaceId))
            {
                var parentSpace = GetRoom(request.ParentSpaceId);
                await parentSpace.AddChildAsync(space.RoomId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            return space.RoomId.Full;
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_ROOM_IN_USE")
        {
            throw new InvalidOperationException("That room address is already taken.", ex);
        }
    }

    public Task AddSpaceChildAsync(string spaceId, string childRoomId, bool suggested, CancellationToken cancellationToken)
        => GetRoom(spaceId).AddChildAsync(ToRoomId(childRoomId), suggested, cancellationToken: cancellationToken);

    public Task RemoveSpaceChildAsync(string spaceId, string childRoomId, CancellationToken cancellationToken)
        => GetRoom(spaceId).RemoveChildAsync(ToRoomId(childRoomId), cancellationToken);

    private static MatrixId ToRoomId(string roomId)
        => RoomId.TryParse(roomId.Trim(), out var parsed) && parsed != null
            ? parsed
            : throw new ArgumentException($"\"{roomId}\" isn't a valid Matrix room ID.", nameof(roomId));

    public Task SetRoomNameAsync(string roomId, string? name, CancellationToken cancellationToken)
        => GetRoom(roomId).SetNameAsync(name, cancellationToken);

    public Task SetRoomTopicAsync(string roomId, string? topic, CancellationToken cancellationToken)
        => GetRoom(roomId).SetTopicAsync(topic, cancellationToken);

    public async Task SetRoomAvatarAsync(string roomId, EncodedImage picture, CancellationToken cancellationToken)
    {
        using var content = new MemoryStream(picture.Content, writable: false);
        await GetRoom(roomId).SetAvatarAsync(content, picture.MimeType, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public Task RemoveRoomAvatarAsync(string roomId, CancellationToken cancellationToken)
        => GetRoom(roomId).RemoveAvatarAsync(cancellationToken);

    public async Task<IReadOnlyList<string>> GetRoomLocalAliasesAsync(string roomId, CancellationToken cancellationToken)
        => (await GetRoom(roomId).GetLocalAliasesAsync(cancellationToken).ConfigureAwait(false)).Select(a => a.Full).ToList();

    public async Task<string> AddRoomAliasAsync(string roomId, string localpart, CancellationToken cancellationToken)
    {
        try
        {
            return (await GetRoom(roomId).AddAliasAsync(localpart, cancellationToken).ConfigureAwait(false)).Full;
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_ROOM_IN_USE")
        {
            throw new InvalidOperationException("That room address is already taken.", ex);
        }
    }

    public Task RemoveRoomAliasAsync(string roomId, string alias, CancellationToken cancellationToken)
        => GetRoom(roomId).RemoveAliasAsync(ToRoomAlias(alias), cancellationToken);

    public Task SetRoomCanonicalAliasAsync(string roomId, string? alias, IReadOnlyList<string> altAliases, CancellationToken cancellationToken)
        => GetRoom(roomId).SetCanonicalAliasAsync(
            string.IsNullOrWhiteSpace(alias) ? null : ToRoomAlias(alias),
            altAliases.Select(ToRoomAlias).ToList(),
            cancellationToken);

    public Task<bool> IsRoomListedInDirectoryAsync(string roomId, CancellationToken cancellationToken)
        => GetRoom(roomId).IsListedInDirectoryAsync(cancellationToken);

    public Task SetRoomListedInDirectoryAsync(string roomId, bool listed, CancellationToken cancellationToken)
        => GetRoom(roomId).SetListedInDirectoryAsync(listed, cancellationToken);

    public async Task<string> UpgradeRoomAsync(string roomId, string newVersion, CancellationToken cancellationToken)
        => (await GetRoom(roomId).UpgradeAsync(newVersion, cancellationToken).ConfigureAwait(false)).RoomId.Full;

    public Task EnableEncryptionAsync(string roomId, CancellationToken cancellationToken)
        => GetRoom(roomId).EnableEncryptionAsync(cancellationToken);

    private static MatrixId ToRoomAlias(string alias)
        => RoomAlias.TryParse(alias.Trim(), out var parsed) && parsed != null
            ? parsed
            : throw new ArgumentException($"\"{alias}\" isn't a valid Matrix room address.", nameof(alias));

    public async Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken)
    {
        try
        {
            return (await _client.GetOrCreateDirectRoomAsync(ToUserId(userId), cancellationToken).ConfigureAwait(false)).RoomId.Full;
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_INVITE_BLOCKED")
        {
            throw new InvalidOperationException($"{userId.Trim()} doesn't accept invites.", ex);
        }
    }

    public async Task LeaveRoomAsync(string roomId, CancellationToken cancellationToken)
    {
        try
        {
            await GetRoom(roomId).LeaveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_CANNOT_LEAVE_SERVER_NOTICE_ROOM")
        {
            throw new InvalidOperationException("You can't leave the server notices room.", ex);
        }
    }

    public Task SetFavouriteAsync(string roomId, bool isFavourite, CancellationToken cancellationToken)
        => GetRoom(roomId).SetPriorityAsync(isFavourite ? RoomPriority.Favourite : RoomPriority.Normal, cancellationToken);

    public ChatNotificationSettings NotificationSettings
        => new(_client.NotificationSettings.Enabled, _client.NotificationSettings.BotMessagesNotify);

    public IReadOnlyList<ChatUser> MutedUsers => ResolveUsers(_client.NotificationSettings.MutedUsers);

    public Task SetNotificationsEnabledAsync(bool enabled, CancellationToken cancellationToken)
        => _client.NotificationSettings.SetEnabledAsync(enabled, cancellationToken);

    public Task SetBotMessagesNotifyAsync(bool notify, CancellationToken cancellationToken)
        => _client.NotificationSettings.SetBotMessagesNotifyAsync(notify, cancellationToken);

    public Task MuteUserAsync(string userId, CancellationToken cancellationToken)
        => _client.NotificationSettings.MuteUserAsync(ToUserId(userId), cancellationToken);

    public Task UnmuteUserAsync(string userId, CancellationToken cancellationToken)
        => _client.NotificationSettings.UnmuteUserAsync(ToUserId(userId), cancellationToken);

    public Task SetNotificationModeAsync(string roomId, ChatNotificationMode mode, CancellationToken cancellationToken)
        => GetRoom(roomId).SetNotificationModeAsync(mode switch
        {
            ChatNotificationMode.AllMessages => RoomNotificationMode.AllMessages,
            ChatNotificationMode.MentionsOnly => RoomNotificationMode.MentionsOnly,
            ChatNotificationMode.Mute => RoomNotificationMode.Mute,
            _ => RoomNotificationMode.Default,
        }, cancellationToken);

    public Task SetHistoryVisibilityAsync(string roomId, ChatHistoryVisibility visibility, CancellationToken cancellationToken)
        => GetRoom(roomId).SetHistoryVisibilityAsync(visibility switch
        {
            ChatHistoryVisibility.Invited => HistoryVisibility.Invited,
            ChatHistoryVisibility.Joined => HistoryVisibility.Joined,
            ChatHistoryVisibility.WorldReadable => HistoryVisibility.WorldReadable,
            _ => HistoryVisibility.Shared,
        }, cancellationToken);

    public Task SetJoinRuleAsync(string roomId, ChatJoinRule joinRule, IReadOnlyList<string>? allowedRoomIds,
        CancellationToken cancellationToken)
    {
        var sdkRule = ToSdkJoinRule(joinRule);
        if (sdkRule is JoinRule.Restricted or JoinRule.KnockRestricted)
            return GetRoom(roomId).SetJoinRuleAsync(sdkRule, (allowedRoomIds ?? []).Select(ToRoomId).ToList(), cancellationToken);
        return GetRoom(roomId).SetJoinRuleAsync(sdkRule, cancellationToken);
    }

    public ChatPowerLevels GetPowerLevels(string roomId)
    {
        var pl = GetRoom(roomId).PowerLevels;
        return new ChatPowerLevels
        {
            Users = pl.Users.ToImmutableDictionary(pair => pair.Key.Full, pair => pair.Value, StringComparer.Ordinal),
            UsersDefault = pl.UsersDefault,
            EventsDefault = pl.EventsDefault,
            StateDefault = pl.StateDefault,
            Events = pl.Events,
            Invite = pl.Invite,
            Kick = pl.Kick,
            Ban = pl.Ban,
            Redact = pl.Redact,
            RoomNotification = pl.RoomNotification,
            Creators = pl.Creators.Select(id => id.Full).ToImmutableHashSet(StringComparer.Ordinal),
        };
    }

    public Task SetPowerLevelsAsync(string roomId, ChatPowerLevels powerLevels, CancellationToken cancellationToken)
    {
        var room = GetRoom(roomId);
        var updated = room.PowerLevels with
        {
            Users = powerLevels.Users.ToImmutableDictionary(pair => ToUserId(pair.Key), pair => pair.Value),
            UsersDefault = powerLevels.UsersDefault,
            EventsDefault = powerLevels.EventsDefault,
            StateDefault = powerLevels.StateDefault,
            Events = powerLevels.Events.ToImmutableDictionary(StringComparer.Ordinal),
            Invite = powerLevels.Invite,
            Kick = powerLevels.Kick,
            Ban = powerLevels.Ban,
            Redact = powerLevels.Redact,
            RoomNotification = powerLevels.RoomNotification,
        };
        return room.SetPowerLevelsAsync(updated, cancellationToken);
    }

    private static JoinRule ToSdkJoinRule(ChatJoinRule joinRule) => joinRule switch
    {
        ChatJoinRule.Public => JoinRule.Public,
        ChatJoinRule.Knock => JoinRule.Knock,
        ChatJoinRule.Restricted => JoinRule.Restricted,
        ChatJoinRule.KnockRestricted => JoinRule.KnockRestricted,
        _ => JoinRule.Invite,
    };

    public IReadOnlyList<ChatKnockedRoom> KnockedRooms
        => _client.KnockedRooms.Select(ToChatKnockedRoom).ToList();

    public async Task<ChatRoomPreview> GetRoomPreviewAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        => ToChatRoomPreview(await _client.GetRoomPreviewAsync(roomIdAliasOrLink, cancellationToken).ConfigureAwait(false));

    public async Task KnockRoomAsync(string roomIdAliasOrLink, string? reason, CancellationToken cancellationToken)
        => await _client.KnockAsync(roomIdAliasOrLink, reason, cancellationToken).ConfigureAwait(false);

    public async Task WithdrawKnockAsync(string roomId, CancellationToken cancellationToken)
    {
        if (_client.KnockedRooms.FirstOrDefault(k => k.RoomId.Full == roomId) is { } knocked)
            await knocked.WithdrawAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChatRoomDirectoryPage> BrowseRoomDirectoryAsync(string? searchTerm, string? server, ChatRoomDirectoryKind kind, int limit,
        CancellationToken cancellationToken)
    {
        var sdkKind = kind switch
        {
            ChatRoomDirectoryKind.Rooms => RoomDirectoryKind.Rooms,
            ChatRoomDirectoryKind.Spaces => RoomDirectoryKind.Spaces,
            _ => RoomDirectoryKind.All,
        };
        var page = await _client.BrowseRoomDirectoryAsync(searchTerm, server, sdkKind, limit, cancellationToken).ConfigureAwait(false);
        return ToChatRoomDirectoryPage(page);
    }

    private ChatRoomDirectoryPage ToChatRoomDirectoryPage(RoomDirectoryPage page)
        => new(page.Rooms.Select(ToChatRoomPreview).ToList(), page.TotalEstimate, page.HasMore,
            page.HasMore ? async ct => ToChatRoomDirectoryPage(await page.GetNextAsync(ct).ConfigureAwait(false)) : null);

    public async Task<ChatSpaceDirectoryPage> BrowseSpaceAsync(string spaceId, int? maxDepth, bool suggestedOnly, int limit,
        CancellationToken cancellationToken)
    {
        var page = await _client.BrowseSpaceAsync(ToRoomId(spaceId), maxDepth, suggestedOnly, limit, cancellationToken)
            .ConfigureAwait(false);
        return ToChatSpaceDirectoryPage(page);
    }

    private ChatSpaceDirectoryPage ToChatSpaceDirectoryPage(SpaceDirectoryPage page)
        => new(page.Rooms.Select(entry => new ChatSpaceDirectoryEntry(
                ToChatRoomPreview(entry.Room), entry.ParentSpaceId.Full, entry.IsSuggested, entry.IsJoined, entry.Via,
                async ct => (await entry.JoinAsync(ct).ConfigureAwait(false)).RoomId.Full,
                entry.ReplacementRoomId?.Full, entry.IsReplaced)).ToList(),
            page.HasMore,
            page.HasMore ? async ct => ToChatSpaceDirectoryPage(await page.GetNextAsync(ct).ConfigureAwait(false)) : null);

    private ChatRoomPreview ToChatRoomPreview(RoomPreview preview)
    {
        var roomId = preview.RoomId.Full;
        var isJoined = preview.Membership == Membership.Join || _rooms.ContainsKey(roomId)
            || _client.Spaces.Any(s => s.RoomId.Full == roomId);
        var isKnocked = preview.Membership == Membership.Knock || _client.KnockedRooms.Any(k => k.RoomId.Full == roomId);
        var canJoinRestricted = preview.AllowedRoomIds.Any(id => _rooms.ContainsKey(id.Full)
            || _client.Spaces.Any(s => s.RoomId.Full == id.Full));
        return new ChatRoomPreview(roomId, preview.DisplayName, preview.Topic, preview.AvatarUrl, preview.CanonicalAlias?.Full,
            preview.MemberCount, ToChatJoinRule(preview.JoinRule), preview.IsSpace, preview.IsWorldReadable, preview.IsEncrypted,
            isJoined, isKnocked, canJoinRestricted);
    }

    private static ChatKnockedRoom ToChatKnockedRoom(KnockedRoom room)
        => new(room.RoomId.Full, room.DisplayName, room.Topic, room.AvatarUrl, room.CanonicalAlias?.Full, room.IsEncrypted, room.IsSpace);

    private static ChatJoinRule ToChatJoinRule(JoinRule rule) => rule switch
    {
        JoinRule.Public => ChatJoinRule.Public,
        JoinRule.Knock => ChatJoinRule.Knock,
        JoinRule.Restricted => ChatJoinRule.Restricted,
        JoinRule.KnockRestricted => ChatJoinRule.KnockRestricted,
        _ => ChatJoinRule.Invite,
    };

    public async Task AcceptJoinRequestAsync(string roomId, string userId, CancellationToken cancellationToken)
    {
        if (_joinRequests.TryRemove((roomId, userId), out var request))
            await request.AcceptAsync(cancellationToken).ConfigureAwait(false);
        else
            await GetRoom(roomId).InviteAsync(ToUserId(userId), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task DeclineJoinRequestAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken)
    {
        if (_joinRequests.TryRemove((roomId, userId), out var request))
            await request.DeclineAsync(reason, cancellationToken).ConfigureAwait(false);
        else
            await GetRoom(roomId).KickAsync(ToUserId(userId), reason, cancellationToken).ConfigureAwait(false);
    }

    public async Task InviteAsync(string roomId, string userId, CancellationToken cancellationToken)
    {
        try
        {
            await GetRoom(roomId).InviteAsync(ToUserId(userId), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_INVITE_BLOCKED")
        {
            throw new InvalidOperationException($"{userId.Trim()} doesn't accept invites.", ex);
        }
    }

    public async Task AcceptInviteAsync(string roomId, CancellationToken cancellationToken)
    {
        await GetInvite(roomId).AcceptAsync(cancellationToken).ConfigureAwait(false);
        _invitesByRoomId.TryRemove(roomId, out _);
    }

    public async Task DeclineInviteAsync(string roomId, CancellationToken cancellationToken)
    {
        try
        {
            await GetInvite(roomId).DeclineAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_CANNOT_LEAVE_SERVER_NOTICE_ROOM")
        {
            throw new InvalidOperationException("You can't decline the invite to the server notices room.", ex);
        }
        _invitesByRoomId.TryRemove(roomId, out _);
    }

    private RoomInvite GetInvite(string roomId)
        => _invitesByRoomId.TryGetValue(roomId, out var invite) ? invite : throw new InvalidOperationException($"No invite to {roomId}.");

    /// <summary>Each kind of request becomes an event of its own; the request is kept to answer it later.</summary>
    private ChatEvent ToChatEvent(Request request) => request switch
    {
        RoomInvite invite => KeepInvite(invite),
        DeviceVerificationRequest verification => new DeviceVerificationRequested(new VerificationRequest(verification)),
        UserVerificationRequest userVerification => new UserVerificationRequested(new UserVerificationRequestAdapter(userVerification)),
        JoinRequest joinRequest => KeepJoinRequest(joinRequest),
    };

    private JoinRequestReceived KeepJoinRequest(JoinRequest joinRequest)
    {
        _joinRequests[(joinRequest.Room.RoomId.Full, joinRequest.From.User.UserId.Full)] = joinRequest;
        return new JoinRequestReceived(joinRequest.Room.RoomId.Full, joinRequest.Room.DisplayName,
            ToChatUser(joinRequest.From), joinRequest.Reason);
    }

    /// <summary>Puts the SDK's verification request of another device into the app's words.</summary>
    private sealed class VerificationRequest(DeviceVerificationRequest request) : IDeviceVerificationRequest
    {
        public string? DeviceName => request.DeviceName;

        public string DeviceId => request.DeviceId;

        public CancellationToken Expired => request.Expired;

        public async Task<IEmojiVerification> AcceptAsync(CancellationToken cancellationToken)
        {
            try
            {
                return new EmojiVerificationAdapter(await request.AcceptAsync(cancellationToken).ConfigureAwait(false),
                    isUserVerification: false);
            }
            catch (InvalidOperationException ex) when (request.Expired.IsCancellationRequested)
            {
                throw new InvalidOperationException("The other device stopped asking.", ex);
            }
        }

        public Task DeclineAsync(CancellationToken cancellationToken) => request.DeclineAsync(cancellationToken: cancellationToken);
    }

    private sealed class UserVerificationRequestAdapter(UserVerificationRequest request) : IUserVerificationRequest
    {
        public ChatUser From { get; } = ToChatUser(request.From);

        public string RoomId => request.Room.RoomId.Full;

        public CancellationToken Expired => request.Expired;

        public async Task<IEmojiVerification> AcceptAsync(CancellationToken cancellationToken)
        {
            try
            {
                return new EmojiVerificationAdapter(await request.AcceptAsync(cancellationToken).ConfigureAwait(false),
                    isUserVerification: true);
            }
            catch (InvalidOperationException ex) when (request.Expired.IsCancellationRequested)
            {
                throw new InvalidOperationException("The verification request expired.", ex);
            }
        }

        public Task DeclineAsync(CancellationToken cancellationToken) => request.DeclineAsync(cancellationToken: cancellationToken);
    }

    private InviteReceived KeepInvite(RoomInvite invite)
    {
        _invitesByRoomId[invite.RoomId.Full] = invite;
        return new InviteReceived(invite.RoomId.Full, invite.DisplayName, ToChatUser(invite.From), invite.Topic, invite.IsDirect,
            invite.IsSpace);
    }

    private async Task<string> KeepRecoveryKeyAsync(string recoveryKey)
    {
        if (_recoveryKeyFile != null)
            await File.WriteAllTextAsync(_recoveryKeyFile, recoveryKey).ConfigureAwait(false);
        return recoveryKey;
    }

    private static DeviceSecurity ToDeviceSecurity(EncryptionState state) => state switch
    {
        EncryptionState.AccountNotSetUp => DeviceSecurity.EncryptionNotSetUp,
        EncryptionState.DeviceNotVerified => DeviceSecurity.NotVerified,
        EncryptionState.IdentityChanged => DeviceSecurity.IdentityChanged,
        _ => DeviceSecurity.Verified,
    };

    private static ChatKeyBackupState ToChatKeyBackupState(Models.KeyBackupState state) => state switch
    {
        Models.KeyBackupState.Active => ChatKeyBackupState.Active,
        Models.KeyBackupState.Disabled => ChatKeyBackupState.Disabled,
        Models.KeyBackupState.Mismatched => ChatKeyBackupState.Mismatched,
        _ => ChatKeyBackupState.None,
    };

    private static ChatUserEncryption ToChatUserEncryption(User user) => new(
        user.IsVerified,
        user.EncryptionNotice is { } notice
            ? new ChatUserEncryptionNotice(notice.Kind switch
            {
                UserEncryptionNoticeKind.VerifiedIdentityChanged => ChatUserEncryptionNoticeKind.VerifiedIdentityChanged,
                _ => ChatUserEncryptionNoticeKind.IdentityChanged,
            }, notice.Message)
            : null);

    public async Task<byte[]?> DownloadMediaAsync(string mxcUri, CancellationToken cancellationToken)
        => TryGetAttachment(mxcUri, out var attachment)
            ? await attachment.DownloadAsync(cancellationToken).ConfigureAwait(false)
            : (await _client.DownloadAsync(mxcUri, cancellationToken).ConfigureAwait(false))?.Content;

    public async Task DownloadMediaAsync(string mxcUri, Stream destination, CancellationToken cancellationToken)
    {
        if (TryGetAttachment(mxcUri, out var attachment))
        {
            await attachment.DownloadAsync(destination, cancellationToken).ConfigureAwait(false);
            return;
        }
        var file = await _client.DownloadAsync(mxcUri, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException("The server doesn't have this file.");
        await destination.WriteAsync(file.Content, cancellationToken).ConfigureAwait(false);
    }

    public Task<byte[]?> DownloadThumbnailAsync(string mxcUri, int width, int height, bool crop, CancellationToken cancellationToken)
        => TryGetAttachment(mxcUri, out var attachment)
            ? attachment.DownloadThumbnailAsync(width, height, cancellationToken)
            : _client.DownloadThumbnailAsync(mxcUri, width, height, crop, cancellationToken);

    private void RememberAttachment(Attachment attachment)
    {
        lock (_attachmentsLock)
        {
            _attachmentsByUri.Remove(attachment.MxcUri);
            _attachmentsByUri.Add(attachment.MxcUri, attachment);
            if (_attachmentsByUri.Count > MaxCachedAttachments)
                _attachmentsByUri.RemoveAt(0);
        }
    }

    private bool TryGetAttachment(string mxcUri, out Attachment attachment)
    {
        lock (_attachmentsLock)
        {
            if (!_attachmentsByUri.Remove(mxcUri, out attachment!))
                return false;
            _attachmentsByUri.Add(mxcUri, attachment);
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync().ConfigureAwait(false);
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await _pumps.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _lifetime.Dispose();
    }

    private Room GetRoom(string roomId)
        => _rooms.TryGetValue(roomId, out var room)
            ? room
            : _client.Spaces.FirstOrDefault(s => s.RoomId.Full == roomId)
              ?? throw new InvalidOperationException($"Unknown room {roomId}.");

    private async Task ForwardUpdatesAsync()
    {
        string? failure = null;
        var isLocked = false;
        try
        {
            await foreach (var update in _client.Updates.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
                ForwardUpdate(update);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (AccountLockedException ex)
        {
            _logger.LogWarning("Sync stopped: {Reason}", ex.Message);
            failure = ex.Message;
            isLocked = true;
        }
        catch (Exception ex)
        {
            // The update channel faults when the sync ends with an error, like a revoked session.
            _logger.LogError(ex, "Sync stopped.");
            failure = ex.Message;
        }
        _events.Writer.TryWrite(new ConnectionChanged(isLocked ? ConnectionState.Locked : ConnectionState.Stopped, failure));
        _events.Writer.TryComplete();
    }

    private void ForwardUpdate(Update update)
    {
        switch (update.Value)
        {
            case NewMessage { Message: var message } when !message.Room.IsReplaced:
                _events.Writer.TryWrite(new MessageReceived(ToRoomInfo(message.Room), ToChatMessage(message)));
                break;
            case Request request:
                _events.Writer.TryWrite(ToChatEvent(request));
                break;
            case Models.UserEncryptionChanged { User: var changedUser }:
                _usersById[changedUser.UserId.Full] = changedUser;
                ForwardUserEncryptionChanged(changedUser);
                break;
            case ClientIssue issue:
                _logger.LogWarning("{Issue}", issue);
                var issueText = issue.Kind == ClientIssueKind.DecryptionFailed
                    ? "Some messages couldn't be decrypted, so they aren't shown."
                    : issue.Message;
                _events.Writer.TryWrite(new IssueReported(issueText, issue.Room?.RoomId.Full));
                break;
            case EncryptionChanged changed:
                _events.Writer.TryWrite(new DeviceSecurityChanged(ToDeviceSecurity(changed.State), ToChatKeyBackupState(_client.KeyBackupState)));
                break;
            case Models.IgnoredUsersChanged:
                _events.Writer.TryWrite(new Chat.IgnoredUsersChanged());
                break;
            case Models.InvitesBlockedChanged:
                _events.Writer.TryWrite(new Chat.InvitesBlockedChanged(_client.InvitesBlocked));
                break;
            case Models.KnockedRoomsChanged:
                WriteKnockedRooms();
                break;
            case Models.NotificationSettingsChanged:
                _events.Writer.TryWrite(new Chat.NotificationSettingsChanged());
                foreach (var room in _rooms.Values)
                    _events.Writer.TryWrite(new RoomUpdated(ToRoomInfo(room)));
                break;
            case Models.ProfileChanged:
                _events.Writer.TryWrite(new ProfileChanged(CurrentUser));
                break;
            case Models.ConnectionChanged changed:
                _events.Writer.TryWrite(new ConnectionChanged(
                    changed.IsOnline ? ConnectionState.Online : ConnectionState.Reconnecting, changed.Error?.Message));
                break;
            case MessageChanged { Change: MessageChange.Reactions } changed:
                _events.Writer.TryWrite(new ReactionsChanged(changed.Reference.Room.RoomId.Full, changed.Reference.Id,
                    changed.Message is { } current ? ToChatReactions(current.Reactions) : null));
                break;
            case MessageChanged { Change: MessageChange.Edited or MessageChange.Deleted } changed:
                _events.Writer.TryWrite(new MessageUpdated(changed.Reference.Room.RoomId.Full, changed.Reference.Id,
                    changed.Message is { } edited ? ToChatMessage(edited) : null));
                break;
            case MessageChanged:
                // Thread summaries come from the thread replies themselves.
                break;
            case Models.PresenceChanged { User: var user } when ToChatPresence(user) is { } presence:
                _events.Writer.TryWrite(new PresenceChanged(user.UserId.Full, presence));
                break;
            case RoomChanged { Room: var room } when !room.IsJoined || room.IsReplaced:
                if (room.IsSpace)
                {
                    if (_joinedSpaceIds.Remove(room.RoomId.Full))
                    {
                        _events.Writer.TryWrite(new RoomLeft(room.RoomId.Full, room.Removal is { } spaceRemoval
                            ? new ChatRemoval(ToChatUser(spaceRemoval.RemovedBy), spaceRemoval.Reason, spaceRemoval.IsBanned) : null));
                    }
                    WriteSpaces();
                    break;
                }
                _forwardedReceipts.Remove(room.RoomId.Full);
                foreach (var key in _forwardedThreadReceipts.Keys.Where(k => k.RoomId == room.RoomId.Full).ToList())
                    _forwardedThreadReceipts.Remove(key);
                if (_rooms.TryRemove(room.RoomId.Full, out _))
                {
                    _events.Writer.TryWrite(new RoomLeft(room.RoomId.Full, room.Removal is { } removal
                        ? new ChatRemoval(ToChatUser(removal.RemovedBy), removal.Reason, removal.IsBanned) : null));
                }
                break;
            case RoomChanged { Room: { IsSpace: true } } changed:
                WriteSpaces();
                if (changed.Change == RoomChange.PowerLevels)
                    _events.Writer.TryWrite(new PowerLevelsChanged(changed.Room.RoomId.Full));
                break;
            case RoomChanged { Change: RoomChange.Spaces or RoomChange.Children or RoomChange.Order }:
                WriteSpaces();
                break;
            case RoomChanged { Room: var room } when !_rooms.ContainsKey(room.RoomId.Full):
                AddRoom(room);
                break;
            case RoomChanged { Room: var room, Change: RoomChange.MessagesSkipped }:
                _events.Writer.TryWrite(new MessagesSkipped(room.RoomId.Full));
                break;
            case RoomChanged { Room: var room, Change: RoomChange.Receipts }:
                ForwardReceipts(room);
                break;
            case RoomChanged { Room: var room, Change: RoomChange.Typing }:
                _events.Writer.TryWrite(new TypingChanged(room.RoomId.Full, room.TypingUsers.Select(ToChatUser).ToList()));
                break;
            case RoomChanged { Room: var room, Change: RoomChange.PowerLevels }:
                _events.Writer.TryWrite(new RoomUpdated(ToRoomInfo(room)));
                _events.Writer.TryWrite(new PowerLevelsChanged(room.RoomId.Full));
                break;
            case RoomChanged { Room: var room }:
                _events.Writer.TryWrite(new RoomUpdated(ToRoomInfo(room)));
                break;
        }
    }

    public ChatMessage? GetLatestMessage(string roomId)
        => _rooms.TryGetValue(roomId, out var room) ? GetLatestMessage(room) : null;

    private ChatMessage? GetLatestMessage(Room room)
        => room.LatestMessage is { IsDeleted: false } message ? ToChatMessage(message) : null;

    private void ForwardUserEncryptionChanged(User user)
    {
        foreach (var room in _rooms.Values)
        {
            if (room.IsEncrypted && room.Users.TryGetValue(user.UserId, out var member) &&
                member.Membership is Membership.Join or Membership.Invite)
                _events.Writer.TryWrite(new RoomUpdated(ToRoomInfo(room)));
        }
        _events.Writer.TryWrite(new Chat.UserEncryptionChanged(user.UserId.Full, ToChatUserEncryption(user)));
    }

    private void AddRoom(Room room, bool includeLatestMessage = true)
    {
        _rooms[room.RoomId.Full] = room;
        _events.Writer.TryWrite(new RoomJoined(ToRoomInfo(room), includeLatestMessage ? GetLatestMessage(room) : null));
        ForwardReceipts(room);
    }

    private void ForwardReceipts(Room room)
    {
        var receipts = room.ReadReceipts;
        var forwarded = _forwardedReceipts.GetValueOrDefault(room.RoomId.Full) ?? [];
        foreach (var receipt in receipts.Except(forwarded))
            _events.Writer.TryWrite(new ReceiptReceived(room.RoomId.Full, receipt.MessageId, ToChatUser(receipt.User)));
        _forwardedReceipts[room.RoomId.Full] = receipts;

        foreach (var (threadRootId, threadReceipts) in room.ThreadReadReceipts)
        {
            var key = (room.RoomId.Full, threadRootId);
            var prev = _forwardedThreadReceipts.GetValueOrDefault(key) ?? [];
            foreach (var receipt in threadReceipts.Except(prev))
                _events.Writer.TryWrite(new ReceiptReceived(room.RoomId.Full, receipt.MessageId, ToChatUser(receipt.User), threadRootId));
            _forwardedThreadReceipts[key] = threadReceipts;
        }
    }

    private void WriteSpaces()
    {
        var spaces = _client.Spaces;
        _joinedSpaceIds.Clear();
        foreach (var space in spaces)
            _joinedSpaceIds.Add(space.RoomId.Full);
        _events.Writer.TryWrite(new SpacesChanged(spaces
            .Select(space =>
            {
                var permissions = space.Permissions;
                return new ChatSpaceInfo(
                    space.RoomId.Full,
                    space.DisplayName,
                    space.AvatarUrl,
                    space.ChildRooms.Select(room => room.RoomId.Full).ToList(),
                    space.Subspaces.Select(sub => sub.RoomId.Full).ToList(),
                    space.Spaces.Select(parent => parent.RoomId.Full).ToList())
                {
                    ExplicitName = space.Name ?? "",
                    Topic = space.Topic,
                    Alias = space.CanonicalAlias?.Full,
                    AltAliases = space.AltAliases.Select(a => a.Full).ToList(),
                    RoomVersion = space.RoomVersion,
                    IsUpgraded = space.ReplacementRoomId != null,
                    JoinRule = ToChatJoinRule(space.JoinRule),
                    AllowedRoomIds = space.AllowedRoomIds.Select(id => id.Full).ToList(),
                    JoinedMemberCount = space.JoinedMemberCount,
                    InvitedMemberCount = space.InvitedMemberCount,
                    PendingJoinRequestCount = space.Users.Values.Count(u => u.Membership == Membership.Knock),
                    Permissions = ToChatPermissions(permissions),
                };
            })
            .ToList()));
    }

    private static ChatRoomPermissions ToChatPermissions(RoomPermissions permissions)
        => new(permissions.SendMessages, permissions.SendReactions, permissions.Invite,
            permissions.DeleteOthersMessages, permissions.ChangeHistoryVisibility, permissions.ChangeJoinRules, permissions.PinMessages,
            permissions.ChangeName, permissions.ChangeTopic, permissions.ChangeAvatar, permissions.ChangeCanonicalAlias,
            permissions.Upgrade, permissions.ManageSpaceChildren, permissions.EnableEncryption, permissions.ChangePowerLevels);

    private void WriteKnockedRooms()
        => _events.Writer.TryWrite(new Chat.KnockedRoomsChanged(KnockedRooms));

    private ChatRoomInfo ToRoomInfo(Room room)
    {
        var permissions = room.Permissions;
        var threadUnreads = room.ThreadUnreadCounts.ToDictionary(
            pair => pair.Key,
            pair => new ChatUnreadCount(pair.Value.NotificationCount, pair.Value.MentionCount),
            StringComparer.Ordinal);
        var flaggedMembers = new List<ChatUser>();
        var hasSevereNotice = false;
        if (room.IsEncrypted)
        {
            foreach (var member in room.Users.Values)
            {
                _usersById[member.User.UserId.Full] = member.User;
                if (member.Membership is Membership.Join or Membership.Invite && member.User.EncryptionNotice is { } notice)
                {
                    flaggedMembers.Add(ToChatUser(member));
                    if (notice.Kind == UserEncryptionNoticeKind.VerifiedIdentityChanged)
                        hasSevereNotice = true;
                }
            }
        }
        ChatUser? directPartner = null;
        if (room.IsDirect)
        {
            var others = room.Users.Values
                .Where(u => u.Membership is Membership.Join or Membership.Invite && !u.User.UserId.Equals(_client.CurrentUser.UserId))
                .ToList();
            if (others.Count == 1)
            {
                _usersById[others[0].User.UserId.Full] = others[0].User;
                directPartner = ToChatUser(others[0]);
            }
        }
        return new(room.RoomId.Full, room.DisplayName, room.IsEncrypted, room.IsDirect, GetRoomAvatarUrl(room),
            room.NotificationCount, room.MentionCount, room.HasUnread, room.JoinedMemberCount, room.InvitedMemberCount)
        {
            Permissions = ToChatPermissions(permissions),
            IsFavourite = room.Priority == RoomPriority.Favourite,
            Topic = room.Topic,
            Alias = room.CanonicalAlias?.Full,
            AltAliases = room.AltAliases.Select(a => a.Full).ToList(),
            ExplicitName = room.Name ?? "",
            RoomAvatarUrl = room.AvatarUrl,
            RoomVersion = room.RoomVersion,
            IsUpgraded = room.ReplacementRoomId != null,
            NotificationMode = ToChatNotificationMode(room.NotificationMode),
            DefaultNotificationMode = ToChatNotificationMode(room.DefaultNotificationMode),
            HistoryVisibility = room.HistoryVisibility switch
            {
                HistoryVisibility.Invited => ChatHistoryVisibility.Invited,
                HistoryVisibility.Joined => ChatHistoryVisibility.Joined,
                HistoryVisibility.WorldReadable => ChatHistoryVisibility.WorldReadable,
                _ => ChatHistoryVisibility.Shared,
            },
            JoinRule = ToChatJoinRule(room.JoinRule),
            AllowedRoomIds = room.AllowedRoomIds.Select(id => id.Full).ToList(),
            PinnedMessageIds = room.PinnedMessageIds,
            IsServerNoticeRoom = room.IsServerNoticeRoom,
            ThreadUnreadCounts = threadUnreads,
            PendingJoinRequestCount = room.Users.Values.Count(u => u.Membership == Membership.Knock),
            FlaggedMembers = flaggedMembers,
            HasSevereEncryptionNotice = hasSevereNotice,
            DirectPartner = directPartner,
        };
    }

    private static ChatNotificationMode ToChatNotificationMode(RoomNotificationMode mode) => mode switch
    {
        RoomNotificationMode.AllMessages => ChatNotificationMode.AllMessages,
        RoomNotificationMode.MentionsOnly => ChatNotificationMode.MentionsOnly,
        RoomNotificationMode.Mute => ChatNotificationMode.Mute,
        _ => ChatNotificationMode.Default,
    };

    /// <summary>Direct chats rarely have a picture of their own; like other clients, show the other person's instead.</summary>
    private string? GetRoomAvatarUrl(Room room)
    {
        if (room.AvatarUrl != null || !room.IsDirect)
            return room.AvatarUrl;
        return room.Users.Values
            .Where(u => u.Membership == Membership.Join && !u.User.UserId.Equals(_client.CurrentUser.UserId))
            .Select(u => u.AvatarUrl)
            .FirstOrDefault(url => url != null);
    }

    private ChatMessage ToChatMessage(Message message)
    {
        var sender = ToChatUser(message.Sender);
        var kind = message.Kind switch
        {
            MessageKind.Notice => ChatMessageKind.Notice,
            MessageKind.ServerNotice => ChatMessageKind.ServerNotice,
            MessageKind.Emote => ChatMessageKind.Emote,
            MessageKind.Sticker => ChatMessageKind.Sticker,
            _ => ChatMessageKind.Text,
        };
        var content = message.Html is { } html ? MatrixHtmlParser.Parse(html) : PlainTextParser.Parse(message.Body);
        var serverNotice = message.ServerNotice is { } notice
            ? new ChatServerNotice(notice.Type, notice.LimitType, notice.AdminContact)
            : null;
        var threadSummary = message.Thread is { } thread
            ? new ChatThreadSummary(thread.ReplyCount, thread.LatestReply is { } latest ? ToChatMessage(latest) : null,
                thread.CurrentUserParticipated)
            : null;
        var chatMessage = new ChatMessage(message.Room.RoomId.Full, message.Id, sender, message.Timestamp, kind,
            message.Body, content, message.IsEncrypted, message.ThreadRoot?.Id, message.ReplyTo?.Id,
            Reactions: ToChatReactions(message.Reactions), IsEdited: message.EditedAt != null, IsDeleted: message.IsDeleted,
            TransactionId: message.TransactionId,
            MentionsCurrentUser: message.Mentions.Any(user => user.User.UserId.Equals(_client.CurrentUser.UserId)),
            ServerNotice: serverNotice, Thread: threadSummary);
        if (message.Attachment is not { } attachment)
            return chatMessage;
        RememberAttachment(attachment);
        if (message.Kind == MessageKind.Sticker)
        {
            var sticker = new ImageBlock(new MediaReference(attachment.MxcUri, message.Body, attachment.Width, attachment.Height), IsSticker: true);
            return chatMessage with { Kind = ChatMessageKind.Sticker, Content = new MessageDocument([sticker]) };
        }
        var caption = chatMessage.Content.Blocks;
        if (message.Kind == MessageKind.Image)
        {
            var picture = new ImageBlock(new MediaReference(attachment.MxcUri, attachment.FileName, attachment.Width, attachment.Height));
            return chatMessage with { Kind = ChatMessageKind.Image, Content = new MessageDocument([picture, .. caption]) };
        }
        if (message.Kind == MessageKind.Video)
        {
            var video = new VideoBlock(attachment.MxcUri, attachment.FileName, attachment.Size, attachment.Width, attachment.Height,
                attachment.Duration, attachment.MimeType);
            return chatMessage with
            {
                Kind = ChatMessageKind.Video,
                Body = message.Body.Length > 0 ? message.Body : attachment.FileName,
                Content = new MessageDocument([video, .. caption]),
            };
        }
        // Files and audio. The file name stands in for a missing caption in previews.
        return chatMessage with
        {
            Body = message.Body.Length > 0 ? message.Body : attachment.FileName,
            Content = new MessageDocument([new FileBlock(attachment.MxcUri, attachment.FileName, attachment.Size), .. caption]),
        };
    }

    private static List<ChatReaction> ToChatReactions(IReadOnlyList<Reaction> reactions)
        => reactions.Select(r => new ChatReaction(r.Key, r.Users.Select(ToChatUser).ToList())).ToList();

    private static ChatPresence? ToChatPresence(User user)
        => user.Presence is not { } presence ? null : new ChatPresence(presence switch
        {
            Presence.Unavailable => PresenceState.Away,
            Presence.Offline => PresenceState.Offline,
            _ => PresenceState.Online,
        }, user.StatusMessage, user.LastActiveAt, user.CurrentlyActive == true);

    private static ChatUser ToChatUser(RoomUser user)
        => new(user.User.UserId.Full, user.DisplayName, user.AvatarUrl);
}
