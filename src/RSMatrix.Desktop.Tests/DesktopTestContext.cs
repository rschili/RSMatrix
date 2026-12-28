using System.Net;
using System.Text.Json;
using RSMatrix.Desktop.Chat;
using RSMatrix.Http;
using RSMatrix.Models;
using RSMatrix.Tests;

namespace RSMatrix.Desktop.Tests;

/// <summary>
/// Offline SDK client with queued HTTP responses for Desktop tests.
/// </summary>
internal class DesktopTestContext : IDisposable
{
    private readonly Queue<(string PathSuffix, Task<HttpResponseMessage> Response)> _responses = [];
    private MatrixTestContext? _context;
    public MatrixClient Client => Context.Client;
    public ChatUser CurrentUser => ChatUser.From(Client.CurrentUser);
    public string UserId { get; init; } = "@me:example.org";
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
        var context = new MatrixTestContext(userId: UserId, capabilities: Capabilities, authMetadata: auth) { Send = DefaultSendAsync };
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

    internal Task SyncOwnMessageAsync(string roomId, RoomMessageContent content)
    {
        var message = new { type = "m.room.message", event_id = "$mine", sender = UserId, origin_server_ts = 1, content };
        var joined = new Dictionary<string, object> { [roomId] = new { timeline = new { events = new[] { message } } } };
        return Context.Process(JsonSerializer.Serialize(new { next_batch = "one", rooms = new { join = joined } }));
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

    public void Dispose() => _context?.Dispose();
}
