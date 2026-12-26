using System.Net;
using System.Text.Json;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Models;
using RSMatrix.Tests;

namespace RSMatrix.Desktop.Tests;

/// <summary>
/// View model tests use real rooms from <see cref="Context"/> and override the session operations they need.
/// </summary>
internal class TestChatSession : IChatSession
{
    private MatrixTestContext? _context;
    internal MatrixTestContext Context => _context ??= new(userId: CurrentUser.UserId) { Send = DefaultSendAsync };

    internal virtual Task<HttpResponseMessage> DefaultSendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get)
        {
            if (path.EndsWith("/messages", StringComparison.Ordinal))
                return Task.FromResult(MatrixTestContext.Json("""{"start":"start","chunk":[]}"""));
            if (path.EndsWith("/threads", StringComparison.Ordinal))
                return Task.FromResult(MatrixTestContext.Json("""{"chunk":[]}"""));
            if (path.Contains("/context/", StringComparison.Ordinal))
                return Task.FromResult(MatrixTestContext.Json("{}"));
            if (path.Contains("/event/", StringComparison.Ordinal))
                return Task.FromResult(MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Not found"}""", HttpStatusCode.NotFound));
        }
        if (request.Method == HttpMethod.Post && path.EndsWith("/search", StringComparison.Ordinal))
            return Task.FromResult(MatrixTestContext.Json("""{"search_categories":{"room_events":{"count":0,"highlights":[],"results":[]}}}"""));
        return Task.FromResult(MatrixTestContext.Json("""{"event_id":"$sent","room_id":"!invite:example.org"}"""));
    }

    // Room state writes complete once the sync has delivered the change.
    internal async Task<HttpResponseMessage> EchoStateAsync(HttpRequestMessage request, CancellationToken token)
    {
        var parts = request.RequestUri!.AbsolutePath.Split('/');
        if (request.Method != HttpMethod.Put || parts is not [.., "rooms", var room, "state", var type, ""])
            return await DefaultSendAsync(request, token);
        var content = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
        var id = $"$state{Context.Requests.Count}";
        var state = new { type, state_key = "", event_id = id, sender = CurrentUser.UserId, origin_server_ts = 1, content };
        var joined = new Dictionary<string, object> { [Uri.UnescapeDataString(room)] = new { state = new { events = new[] { state } } } };
        await Context.Process(JsonSerializer.Serialize(new { next_batch = id, rooms = new { join = joined } }));
        return MatrixTestContext.Json(JsonSerializer.Serialize(new { event_id = id }));
    }

    internal static Dictionary<string, object?> RoomEvent(string eventId, string sender, string body, DateTimeOffset timestamp,
        string? threadRootId = null, string? replyToEventId = null, bool isDeleted = false,
        ChatMessageKind kind = ChatMessageKind.Text, ChatServerNotice? serverNotice = null)
    {
        var ts = timestamp.ToUnixTimeMilliseconds();
        if (isDeleted)
        {
            return new Dictionary<string, object?>
            {
                ["type"] = "m.room.message",
                ["event_id"] = eventId,
                ["sender"] = sender,
                ["origin_server_ts"] = ts,
                ["content"] = new { },
                ["unsigned"] = new
                {
                    redacted_because = new { type = "m.room.redaction", event_id = $"{eventId}-redaction", sender, origin_server_ts = ts, content = new { } },
                },
            };
        }
        var content = new Dictionary<string, object?>
        {
            ["msgtype"] = kind == ChatMessageKind.ServerNotice || serverNotice != null ? "m.server_notice" : "m.text",
            ["body"] = body,
        };
        if (serverNotice != null)
        {
            if (serverNotice.Type != null)
                content["server_notice_type"] = serverNotice.Type;
            if (serverNotice.LimitType != null)
                content["limit_type"] = serverNotice.LimitType;
            if (serverNotice.AdminContact != null)
                content["admin_contact"] = serverNotice.AdminContact;
        }
        if (threadRootId != null)
        {
            content["m.relates_to"] = new Dictionary<string, object?>
            {
                ["rel_type"] = "m.thread",
                ["event_id"] = threadRootId,
                ["m.in_reply_to"] = new Dictionary<string, object?> { ["event_id"] = replyToEventId ?? threadRootId },
            };
        }
        else if (replyToEventId != null)
        {
            content["m.relates_to"] = new Dictionary<string, object?>
            {
                ["m.in_reply_to"] = new Dictionary<string, object?> { ["event_id"] = replyToEventId },
            };
        }
        return new Dictionary<string, object?>
        {
            ["type"] = "m.room.message",
            ["event_id"] = eventId,
            ["sender"] = sender,
            ["origin_server_ts"] = ts,
            ["content"] = content,
        };
    }

    internal static Dictionary<string, string> ParseQuery(Uri uri)
        => uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(parts => Uri.UnescapeDataString(parts[0]), parts => parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");

    public virtual ChatUser CurrentUser { get; protected set; } = new("@me:example.org", "Me");
    public virtual ChatPresence? CurrentUserPresence => null;
    public string ServerName => "example.org";
    public virtual ChatServer? Server => null;
    public virtual bool ManagesAccountInBrowser => false;
    public virtual Uri? GetAccountManagementUrl(ChatAccountManagementAction? action = null, string? deviceId = null) => null;
    public virtual long? MaxUploadSize => null;
    public virtual DeviceSecurity Security => DeviceSecurity.Verified;
    public virtual ChatKeyBackupState KeyBackupState => ChatKeyBackupState.None;
    public virtual ChatUserEncryption? GetUserEncryption(string userId) => null;
    public virtual Task AcceptUserEncryptionChangeAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual IReadOnlyList<ChatUser> IgnoredUsers => [];

    public virtual IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public virtual Task<string> SendTextAsync(string roomId, string text, IReadOnlyList<TextMention> mentions, string? replyToEventId,
        string? threadRootId, string transactionId, CancellationToken cancellationToken) => Task.FromResult($"$sent-{Guid.NewGuid():N}");
    public virtual Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
        string transactionId, CancellationToken cancellationToken) => Task.FromResult($"$sent-{Guid.NewGuid():N}");
    public virtual Task EditMessageAsync(string roomId, string eventId, string text, IReadOnlyList<TextMention> mentions,
        CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task DeleteMessageAsync(string roomId, string eventId, CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual Task<IReadOnlyList<ChatReaction>?> GetReactionsAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatReaction>?>(null);
    public virtual Task<string?> GetFirstUnreadEventIdAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);
    public virtual Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<ChatDevice>> GetDevicesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatDevice>>([]);
    public virtual Task RenameDeviceAsync(string deviceId, string name, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SignOutDeviceAsync(string deviceId, string password, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task MarkThreadAsReadAsync(string roomId, string threadRootId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetTypingAsync(string roomId, bool isTyping, CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatMember>>([]);
    public virtual Task<IReadOnlyList<ChatBan>> GetBannedUsersAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatBan>>([]);
    public virtual Task KickAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task BanAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task UnbanAsync(string roomId, string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task IgnoreUserAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task UnignoreUserAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual bool CanBlockInvites => true;
    public virtual bool InvitesBlocked { get; set; }
    public virtual Task SetInvitesBlockedAsync(bool blocked, CancellationToken cancellationToken)
    {
        InvitesBlocked = blocked;
        return Task.CompletedTask;
    }

    public virtual Task<byte[]?> DownloadMediaAsync(MediaReference media, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
    public virtual Task DownloadMediaAsync(MediaReference media, Stream destination, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<byte[]?> DownloadThumbnailAsync(MediaReference media, int width, int height, bool crop, CancellationToken cancellationToken)
        => Task.FromResult<byte[]?>(null);

    public virtual Task SetPresenceAsync(PresenceState state, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetStatusMessageAsync(string? statusMessage, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetDisplayNameAsync(string name, CancellationToken cancellationToken)
    {
        CurrentUser = CurrentUser with { DisplayName = name };
        return Task.CompletedTask;
    }
    public virtual Task SetAvatarAsync(EncodedImage picture, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task RemoveAvatarAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual bool CanChangePassword => true;
    public virtual Task ChangePasswordAsync(string currentPassword, string newPassword, bool signOutOtherDevices, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual bool CanChangeContactAddresses => true;
    public virtual Task<IReadOnlyList<ContactAddress>> GetContactAddressesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ContactAddress>>([]);
    public virtual Task<IEmailVerification> StartAddEmailAsync(string email, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    public virtual Task RemoveContactAddressAsync(ContactAddress contact, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task DeactivateAccountAsync(string currentPassword, bool erase, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task<ChatServerSupport?> GetServerSupportAsync(CancellationToken cancellationToken)
        => Task.FromResult<ChatServerSupport?>(null);

    public virtual bool HasRecoveryKey => true;
    public virtual Task<string> SetUpEncryptionAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task VerifyWithRecoveryKeyAsync(string recoveryKey, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<IEncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<IEmojiVerification> VerifyFromOtherDeviceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<IEmojiVerification> VerifyUserAsync(string userId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public virtual ChatRoomLink? ReadRoomLink(string link) => null;
    public virtual IReadOnlyList<ChatKnockedRoom> KnockedRooms => [];
    public virtual Task<ChatRoomPreview> GetRoomPreviewAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    public virtual Task KnockRoomAsync(string roomIdAliasOrLink, string? reason, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task WithdrawKnockAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<ChatRoomDirectoryPage> BrowseRoomDirectoryAsync(string? searchTerm, string? server, ChatRoomDirectoryKind kind, int limit,
        CancellationToken cancellationToken)
        => Task.FromResult(new ChatRoomDirectoryPage([], TotalEstimate: 0, HasMore: false, NextPage: null));
    public virtual Task<ChatSpaceDirectoryPage> BrowseSpaceAsync(string spaceId, int? maxDepth, bool suggestedOnly, int limit,
        CancellationToken cancellationToken)
        => Task.FromResult(new ChatSpaceDirectoryPage([], HasMore: false, NextPage: null));
    public virtual Task<string> CreateSpaceAsync(CreateSpaceRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task AddSpaceChildAsync(string spaceId, string childRoomId, bool suggested, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task RemoveSpaceChildAsync(string spaceId, string childRoomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> JoinReplacementRoomAsync(string roomId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual string? DefaultRoomVersion => null;
    public virtual string ServerDomain => "example.org";
    public virtual Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> UpgradeRoomAsync(string roomId, string newVersion, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    public virtual Task EnableEncryptionAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task LeaveRoomAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual ChatNotificationSettings NotificationSettings { get; set; } = new(Enabled: true, BotMessagesNotify: false);
    public virtual IReadOnlyList<ChatUser> MutedUsers => [];
    public virtual Task SetNotificationsEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        NotificationSettings = NotificationSettings with { Enabled = enabled };
        return Task.CompletedTask;
    }
    public virtual Task SetBotMessagesNotifyAsync(bool notify, CancellationToken cancellationToken)
    {
        NotificationSettings = NotificationSettings with { BotMessagesNotify = notify };
        return Task.CompletedTask;
    }
    public virtual Task MuteUserAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task UnmuteUserAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task InviteAsync(string roomId, string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task AcceptInviteAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task DeclineInviteAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task AcceptJoinRequestAsync(string roomId, string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task DeclineJoinRequestAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SignOutAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual ValueTask DisposeAsync()
    {
        _context?.Dispose();
        return ValueTask.CompletedTask;
    }
}
