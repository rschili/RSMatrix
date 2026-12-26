using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Models;
using static RSMatrix.Desktop.Chat.ChatUser;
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

/// <summary>Connects the UI to a homeserver through <see cref="MatrixClient"/>.</summary>
public sealed class MatrixChatSession : IChatSession
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger _logger;
    private readonly Channel<ChatEvent> _events = Channel.CreateUnbounded<ChatEvent>(new() { SingleReader = true });
    private readonly Task _pumps;

    private readonly ConcurrentDictionary<string, Room> _rooms = new(StringComparer.Ordinal);
    private readonly HashSet<string> _joinedSpaceIds = new(StringComparer.Ordinal);
    private readonly string? _recoveryKeyFile;
    // The receipts forwarded last per room (and per thread), so a change forwards only the ones that moved.
    private readonly Dictionary<string, IReadOnlyList<ReadReceipt>> _forwardedReceipts = new(StringComparer.Ordinal);
    private readonly Dictionary<(string RoomId, string ThreadRootId), IReadOnlyList<ReadReceipt>> _forwardedThreadReceipts = new();

    internal MatrixChatSession(MatrixClient client, ILogger logger, string? recoveryKeyFile)
    {
        Client = client;
        _logger = logger;
        _recoveryKeyFile = recoveryKeyFile;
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

    public MatrixClient Client { get; }

    private static readonly OAuthClientInfo DesktopOAuthClient =
        new("RSMatrix", new Uri("https://github.com/rschili/RSMatrix"));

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

    public DeviceSecurity Security => ToDeviceSecurity(Client.EncryptionState);

    public KeyBackupState KeyBackupState => Client.KeyBackupState;

    public Task AcceptUserEncryptionChangeAsync(string userId, CancellationToken cancellationToken)
        => TryFindUser(userId) is { } user ? user.AcceptEncryptionChangeAsync(cancellationToken) : Task.CompletedTask;

    private User? TryFindUser(string userId)
        => UserId.TryParse(userId, out var id) && id != null ? Client.GetKnownUser(id) : null;

    public bool HasRecoveryKey => Client.HasRecoveryKey;

    public async Task<string> SetUpEncryptionAsync(CancellationToken cancellationToken)
        => await KeepRecoveryKeyAsync(await Client.SetUpEncryptionAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    public async Task VerifyWithRecoveryKeyAsync(string recoveryKey, CancellationToken cancellationToken)
    {
        await Client.VerifyWithRecoveryKeyAsync(recoveryKey, cancellationToken).ConfigureAwait(false);
        await KeepRecoveryKeyAsync(recoveryKey).ConfigureAwait(false);
    }

    public async Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken)
        => await KeepRecoveryKeyAsync(await Client.ResetEncryptionAsync(password, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    public async Task<IEncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken)
        => new MatrixEncryptionReset(await Client.StartEncryptionResetAsync(cancellationToken).ConfigureAwait(false), KeepRecoveryKeyAsync);

    private sealed class MatrixEncryptionReset(EncryptionReset reset, Func<string, Task<string>> keepRecoveryKey) : IEncryptionReset
    {
        public Uri? ApprovalUrl => reset.ApprovalUrl;

        public async Task<string> CompleteAsync(CancellationToken cancellationToken)
            => await keepRecoveryKey(await reset.CompleteAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }

    public async Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken)
        => await KeepRecoveryKeyAsync(await Client.CreateRecoveryKeyAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    public async Task<IEmojiVerification> VerifyFromOtherDeviceAsync(CancellationToken cancellationToken)
    {
        try
        {
            return new EmojiVerificationAdapter(await Client.RequestDeviceVerificationAsync(cancellationToken).ConfigureAwait(false),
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
        var verification = await Client.VerifyUserAsync(MatrixId.Parse(userId), cancellationToken).ConfigureAwait(false);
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

    public async Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        => (await Client.JoinRoomAsync(roomIdAliasOrLink, cancellationToken).ConfigureAwait(false)).RoomId.Full;

    public async Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<MatrixId>? invites = request.InviteUserIds is { Count: > 0 }
            ? request.InviteUserIds.Select(ToUserId).ToList()
            : null;
        IReadOnlyList<MatrixId>? allowedRoomIds = request.AllowedRoomIds is { Count: > 0 }
            ? request.AllowedRoomIds.Select(ToRoomId).ToList()
            : null;
        var joinRule = request.JoinRule ?? (request.IsPublic ? JoinRule.Public : JoinRule.Invite);
        try
        {
            var room = await Client.CreateRoomAsync(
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
            var space = await Client.CreateSpaceAsync(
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

    private static MatrixId ToRoomId(string roomId)
        => RoomId.TryParse(roomId.Trim(), out var parsed) && parsed != null
            ? parsed
            : throw new ArgumentException($"\"{roomId}\" isn't a valid Matrix room ID.", nameof(roomId));

    public async Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken)
    {
        try
        {
            return (await Client.GetOrCreateDirectRoomAsync(ToUserId(userId), cancellationToken).ConfigureAwait(false)).RoomId.Full;
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_INVITE_BLOCKED")
        {
            throw new InvalidOperationException($"{userId.Trim()} doesn't accept invites.", ex);
        }
    }

    public IReadOnlyList<ChatKnockedRoom> KnockedRooms
        => Client.KnockedRooms.Select(ToChatKnockedRoom).ToList();

    public async Task<ChatRoomPreview> GetRoomPreviewAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        => ToChatRoomPreview(await Client.GetRoomPreviewAsync(roomIdAliasOrLink, cancellationToken).ConfigureAwait(false));

    public async Task KnockRoomAsync(string roomIdAliasOrLink, string? reason, CancellationToken cancellationToken)
        => await Client.KnockAsync(roomIdAliasOrLink, reason, cancellationToken).ConfigureAwait(false);

    public async Task WithdrawKnockAsync(string roomId, CancellationToken cancellationToken)
    {
        if (Client.KnockedRooms.FirstOrDefault(k => k.RoomId.Full == roomId) is { } knocked)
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
        var page = await Client.BrowseRoomDirectoryAsync(searchTerm, server, sdkKind, limit, cancellationToken).ConfigureAwait(false);
        return ToChatRoomDirectoryPage(page);
    }

    private ChatRoomDirectoryPage ToChatRoomDirectoryPage(RoomDirectoryPage page)
        => new(page.Rooms.Select(ToChatRoomPreview).ToList(), page.TotalEstimate, page.HasMore,
            page.HasMore ? async ct => ToChatRoomDirectoryPage(await page.GetNextAsync(ct).ConfigureAwait(false)) : null);

    public async Task<ChatSpaceDirectoryPage> BrowseSpaceAsync(string spaceId, int? maxDepth, bool suggestedOnly, int limit,
        CancellationToken cancellationToken)
    {
        var page = await Client.BrowseSpaceAsync(ToRoomId(spaceId), maxDepth, suggestedOnly, limit, cancellationToken)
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
            || Client.Spaces.Any(s => s.RoomId.Full == roomId);
        var isKnocked = preview.Membership == Membership.Knock || Client.KnockedRooms.Any(k => k.RoomId.Full == roomId);
        var canJoinRestricted = preview.AllowedRoomIds.Any(id => _rooms.ContainsKey(id.Full)
            || Client.Spaces.Any(s => s.RoomId.Full == id.Full));
        return new ChatRoomPreview(roomId, preview.DisplayName, preview.Topic, preview.AvatarUrl, preview.CanonicalAlias?.Full,
            preview.MemberCount, preview.JoinRule, preview.IsSpace, preview.IsWorldReadable, preview.IsEncrypted,
            isJoined, isKnocked, canJoinRestricted);
    }

    private static ChatKnockedRoom ToChatKnockedRoom(KnockedRoom room)
        => new(room.RoomId.Full, room.DisplayName, room.Topic, room.AvatarUrl, room.CanonicalAlias?.Full, room.IsEncrypted, room.IsSpace);

    private static ChatEvent ToChatEvent(Request request) => request switch
    {
        RoomInvite invite => new InviteReceived(invite),
        DeviceVerificationRequest verification => new DeviceVerificationRequested(new VerificationRequest(verification)),
        UserVerificationRequest userVerification => new UserVerificationRequested(new UserVerificationRequestAdapter(userVerification)),
        JoinRequest joinRequest => new JoinRequestReceived(joinRequest),
    };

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
        public ChatUser From { get; } = ChatUser.From(request.From);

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

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync().ConfigureAwait(false);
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
            : Client.Spaces.FirstOrDefault(s => s.RoomId.Full == roomId)
              ?? throw new InvalidOperationException($"Unknown room {roomId}.");

    private async Task ForwardUpdatesAsync()
    {
        string? failure = null;
        var isLocked = false;
        try
        {
            await foreach (var update in Client.Updates.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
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
            case NewMessage { Message: var message } when message.Room.IsJoined && !message.Room.IsReplaced:
                if (!_rooms.ContainsKey(message.Room.RoomId.Full))
                    AddRoom(message.Room, includeLatestMessage: false);
                MessageDocument.Prepare(message);
                _events.Writer.TryWrite(new MessageReceived(message));
                break;
            case Request request:
                _events.Writer.TryWrite(ToChatEvent(request));
                break;
            case Models.UserEncryptionChanged { User: var changedUser }:
                _events.Writer.TryWrite(new Chat.UserEncryptionChanged(changedUser.UserId.Full, ChatUserEncryption.From(changedUser)));
                break;
            case ClientIssue issue:
                _logger.LogWarning("{Issue}", issue);
                var issueText = issue.Kind == ClientIssueKind.DecryptionFailed
                    ? "Some messages couldn't be decrypted, so they aren't shown."
                    : issue.Message;
                _events.Writer.TryWrite(new IssueReported(issueText, issue.Room?.RoomId.Full));
                break;
            case EncryptionChanged changed:
                _events.Writer.TryWrite(new DeviceSecurityChanged(ToDeviceSecurity(changed.State), Client.KeyBackupState));
                break;
            case Models.IgnoredUsersChanged:
                _events.Writer.TryWrite(new Chat.IgnoredUsersChanged());
                break;
            case Models.InvitesBlockedChanged:
                _events.Writer.TryWrite(new Chat.InvitesBlockedChanged());
                break;
            case Models.KnockedRoomsChanged:
                WriteKnockedRooms();
                break;
            case Models.NotificationSettingsChanged:
                _events.Writer.TryWrite(new Chat.NotificationSettingsChanged());
                break;
            case Models.ProfileChanged:
                _events.Writer.TryWrite(new ProfileChanged());
                break;
            case Models.ConnectionChanged changed:
                _events.Writer.TryWrite(new ConnectionChanged(
                    changed.IsOnline ? ConnectionState.Online : ConnectionState.Reconnecting, changed.Error?.Message));
                break;
            case MessageChanged { Change: MessageChange.Reactions } changed:
                _events.Writer.TryWrite(new ReactionsChanged(changed.Reference.Room.RoomId.Full, changed.Reference.Id,
                    changed.Message?.Reactions));
                break;
            case MessageChanged { Change: MessageChange.Edited or MessageChange.Deleted } changed:
                if (changed.Message is { } edited)
                    MessageDocument.Prepare(edited);
                _events.Writer.TryWrite(new MessageUpdated(changed.Reference.Room.RoomId.Full, changed.Reference.Id, changed.Message));
                break;
            case MessageChanged:
                // Thread summaries come from the thread replies themselves.
                break;
            case Models.PresenceChanged { User: var user } when ChatPresence.From(user) is { } presence:
                _events.Writer.TryWrite(new PresenceChanged(user.UserId.Full, presence));
                break;
            case RoomChanged { Room: var room } when !room.IsJoined || room.IsReplaced:
                if (room.IsSpace)
                {
                    if (_joinedSpaceIds.Remove(room.RoomId.Full))
                        _events.Writer.TryWrite(new RoomLeft(room.RoomId.Full, room.Removal));
                    WriteSpaces();
                    break;
                }
                _forwardedReceipts.Remove(room.RoomId.Full);
                foreach (var key in _forwardedThreadReceipts.Keys.Where(k => k.RoomId == room.RoomId.Full).ToList())
                    _forwardedThreadReceipts.Remove(key);
                if (_rooms.TryRemove(room.RoomId.Full, out _))
                    _events.Writer.TryWrite(new RoomLeft(room.RoomId.Full, room.Removal));
                break;
            case RoomChanged { Room: { IsSpace: true } } changed:
                WriteSpaces();
                if (changed.Change == RoomChange.PowerLevels)
                    _events.Writer.TryWrite(new RoomUpdated(changed.Room, changed.Change));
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
                _events.Writer.TryWrite(new TypingChanged(room.RoomId.Full, room.TypingUsers.Select(ChatUser.From).ToList()));
                break;
            case RoomChanged changed:
                _events.Writer.TryWrite(new RoomUpdated(changed.Room, changed.Change));
                break;
        }
    }

    private static Message? GetLatestMessage(Room room)
    {
        if (room.LatestMessage is not { IsDeleted: false } message)
            return null;
        MessageDocument.Prepare(message);
        return message;
    }

    private void AddRoom(Room room, bool includeLatestMessage = true)
    {
        _rooms[room.RoomId.Full] = room;
        _events.Writer.TryWrite(new RoomJoined(room, includeLatestMessage ? GetLatestMessage(room) : null));
        ForwardReceipts(room);
    }

    private void ForwardReceipts(Room room)
    {
        var receipts = room.ReadReceipts;
        var forwarded = _forwardedReceipts.GetValueOrDefault(room.RoomId.Full) ?? [];
        foreach (var receipt in receipts.Except(forwarded))
            _events.Writer.TryWrite(new ReceiptReceived(room.RoomId.Full, receipt.MessageId, ChatUser.From(receipt.User)));
        _forwardedReceipts[room.RoomId.Full] = receipts;

        foreach (var (threadRootId, threadReceipts) in room.ThreadReadReceipts)
        {
            var key = (room.RoomId.Full, threadRootId);
            var prev = _forwardedThreadReceipts.GetValueOrDefault(key) ?? [];
            foreach (var receipt in threadReceipts.Except(prev))
                _events.Writer.TryWrite(new ReceiptReceived(room.RoomId.Full, receipt.MessageId, ChatUser.From(receipt.User), threadRootId));
            _forwardedThreadReceipts[key] = threadReceipts;
        }
    }

    private void WriteSpaces()
    {
        var spaces = Client.Spaces;
        _joinedSpaceIds.Clear();
        foreach (var space in spaces)
            _joinedSpaceIds.Add(space.RoomId.Full);
        _events.Writer.TryWrite(new SpacesChanged(spaces.Select(space => new ChatSpaceInfo(space,
            space.ChildRooms.Select(room => room.RoomId.Full).ToList(),
            space.Subspaces.Select(sub => sub.RoomId.Full).ToList(),
            space.Spaces.Select(parent => parent.RoomId.Full).ToList())).ToList()));
    }

    private void WriteKnockedRooms()
        => _events.Writer.TryWrite(new Chat.KnockedRoomsChanged(KnockedRooms));
}
