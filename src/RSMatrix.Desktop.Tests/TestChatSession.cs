using System.Net;
using System.Text.Json;
using RSMatrix.Desktop.Chat;
using RSMatrix.Http;
using RSMatrix.Models;
using RSMatrix.Tests;

namespace RSMatrix.Desktop.Tests;

/// <summary>
/// View model tests use real rooms from <see cref="Context"/> and override the session operations they need.
/// </summary>
internal class TestChatSession : IChatSession
{
    private readonly Queue<(string PathSuffix, Task<HttpResponseMessage> Response)> _responses = [];
    private MatrixTestContext? _context;
    public MatrixClient Client => Context.Client;
    public ChatUser CurrentUser => ChatUser.From(Client.CurrentUser);
    public bool IsOAuth { get; init; }
    public Capabilities? Capabilities { get; init; }
    internal MatrixTestContext Context => _context ??= CreateContext();

    private MatrixTestContext CreateContext()
    {
        var auth = IsOAuth ? new OAuthServerMetadata
        {
            AccountManagementUri = "https://auth.example.org/account/",
            AccountManagementActionsSupported = ["org.matrix.profile", "org.matrix.account_deactivate", "org.matrix.device_delete"],
        } : null;
        var context = new MatrixTestContext(userId: "@me:example.org", capabilities: Capabilities, authMetadata: auth) { Send = DefaultSendAsync };
        context.Client.CurrentUser.ProfileName = "Me";
        return context;
    }

    internal void SetPushRules(object global) => Client.PushRules = PushRules.Read(JsonSerializer.SerializeToElement(new { global }));

    internal void RespondOnce(string pathSuffix, object body) => _responses.Enqueue((pathSuffix, Task.FromResult(Json(body))));

    internal TaskCompletionSource<HttpResponseMessage> DelayResponse(string pathSuffix)
    {
        var response = new TaskCompletionSource<HttpResponseMessage>();
        _responses.Enqueue((pathSuffix, response.Task));
        return response;
    }

    internal static HttpResponseMessage Json(object body) => MatrixTestContext.Json(JsonSerializer.Serialize(body));

    private Task<HttpResponseMessage> DefaultSendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        // Ignore the generated transaction ID when matching a send or redaction.
        if (request.Method == HttpMethod.Put && (path.Contains("/send/") || path.Contains("/redact/")))
            path = path[..path.LastIndexOf('/')];
        if (_responses.TryPeek(out var next) && path.EndsWith(next.PathSuffix, StringComparison.Ordinal))
            return _responses.Dequeue().Response;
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
        return Json(new { event_id = id });
    }

    internal void CacheMessage(TestRoom room, string id, string body, string? threadRootId = null,
        bool deleted = false, ServerNotice? notice = null)
    {
        var model = Context.Room(room.RoomId);
        var alice = Context.Client.GetOrAddUser(UserId.Parse("@alice:example.org"));
        var sender = Context.Client.GetOrAddUser(alice, model);
        var content = new MessageContent(notice == null ? MessageKind.Text : MessageKind.ServerNotice, body, null, [], ServerNotice: notice);
        var entry = new MessageEntry(id, sender, DateTimeOffset.UnixEpoch, false, MessageEncryptionSource.Unencrypted,
            null, threadRootId, content, deleted, null, null);
        lock (model.TimelineLock)
            model.Cache.Append(entry);
    }

    internal static RoomEvent TextEvent(string id, string body, string? threadRootId = null) => new()
    {
        EventId = id, Type = "m.room.message", Sender = "@alice:example.org", OriginServerTs = 1,
        Content = JsonSerializer.SerializeToElement(new RoomMessageContent
        {
            MsgType = "m.text", Body = body,
            RelatesTo = threadRootId == null ? null : new RelatesTo { RelType = "m.thread", EventId = threadRootId },
        }),
    };

    public virtual DeviceSecurity Security => DeviceSecurity.Verified;
    public virtual KeyBackupState KeyBackupState => KeyBackupState.None;

    internal void SetUserEncryption(ChatUser user, ChatUserEncryption encryption)
    {
        var known = Client.GetOrAddUser(user.MatrixId);
        known.IsVerified = encryption.IsVerified;
        known.EncryptionNotice = encryption.Notice;
    }
    public virtual Task AcceptUserEncryptionChangeAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public virtual bool HasRecoveryKey => true;
    public virtual Task<string> SetUpEncryptionAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task VerifyWithRecoveryKeyAsync(string recoveryKey, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<IEncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<IEmojiVerification> VerifyFromOtherDeviceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<IEmojiVerification> VerifyUserAsync(string userId, CancellationToken cancellationToken) => throw new NotSupportedException();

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
    public virtual Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public virtual ValueTask DisposeAsync()
    {
        _context?.Dispose();
        return ValueTask.CompletedTask;
    }
}
