using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class StateEventTests
{
    [Test]
    public async Task CustomState_IsRetainedWithoutWarnings_AndTimelineReplacesState()
    {
        var (client, log) = CreateClient();
        var parent = Event("m.space.parent", "!parent:example.org", """{"via":["example.org"],"canonical":true}""");
        var feed = Event("uk.half-shot.matrix-hookshot.feed", "feed-one", """{"url":"https://example.org/feed"}""");
        await client.HandleSyncResponseForTestingAsync(Sync([parent, feed]));
        var room = RoomFor(client);
        var snapshot = room.StateEvents;

        await Assert.That(snapshot.Count).IsEqualTo(2);
        await Assert.That(snapshot[(parent.Type, parent.StateKey!)].Content.GetProperty("canonical").GetBoolean()).IsTrue();
        await Assert.That(snapshot[(feed.Type, feed.StateKey!)].Content.GetProperty("url").GetString()).IsEqualTo("https://example.org/feed");

        var removed = Event("m.space.parent", "!parent:example.org", "{}");
        await client.HandleSyncResponseForTestingAsync(Sync(timeline: [removed]));
        await Assert.That(room.StateEvents[(parent.Type, parent.StateKey!)].Content.EnumerateObject().Count()).IsEqualTo(0);
        await Assert.That(snapshot[(parent.Type, parent.StateKey!)].Content.GetProperty("canonical").GetBoolean()).IsTrue();
        await Assert.That(log.Levels.Any(l => l >= LogLevel.Warning)).IsFalse();
    }

    [Test]
    public async Task TimelineState_WinsOverStateBlock_InTheSameSync()
    {
        var (client, log) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync([
            Event("uk.half-shot.matrix-hookshot.feed", "feed", """{"version":1}""")
        ], [
            Event("uk.half-shot.matrix-hookshot.feed", "feed", """{"version":2}"""),
            Event("com.example.future.message", null, "{}")
        ]));
        var content = RoomFor(client).StateEvents[("uk.half-shot.matrix-hookshot.feed", "feed")].Content;
        await Assert.That(content.GetProperty("version").GetInt32()).IsEqualTo(2);
        await Assert.That(log.Levels.Any(l => l >= LogLevel.Warning)).IsFalse();
    }

    [Test]
    public async Task StateKeys_AreCaseSensitive_AndIncludeTheEventType()
    {
        var (client, _) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync([
            Event("com.example.custom", "Feed", "{}"),
            Event("com.example.custom", "feed", "{}"),
            Event("com.example.other", "feed", "{}"),
            Event("com.example.custom", "", "{}")
        ]));
        await Assert.That(RoomFor(client).StateEvents.Count).IsEqualTo(4);
    }

    [Test]
    public async Task StateContent_IsIndependentOfSourceDocumentAndEnvelope()
    {
        var (client, _) = CreateClient();
        using (var document = JsonDocument.Parse("""{"nested":{"value":42}}"""))
        {
            var ev = Event("com.example.custom", "", "{}");
            ev.Content = document.RootElement;
            await client.HandleSyncResponseForTestingAsync(Sync([ev]));
            ev.Content = null;
            ev.Type = "changed";
        }
        var retained = RoomFor(client).StateEvents[("com.example.custom", "")];
        await Assert.That(retained.Type).IsEqualTo("com.example.custom");
        await Assert.That(retained.Content.GetProperty("nested").GetProperty("value").GetInt32()).IsEqualTo(42);
    }

    [Test]
    public async Task StateKeyRatherThanType_DeterminesTimelineDispatch()
    {
        var (client, _) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync(timeline: [
            Event("m.room.message", "", """{"msgtype":"m.text","body":"not a message"}"""),
            Event("m.space.child", "!child:example.org", """{"via":["example.org"]}""")
        ]));
        await Assert.That(client.Updates.TryRead(out _)).IsFalse();
        await Assert.That(RoomFor(client).StateEvents.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Encryption_IsDetectedInStateBlock()
    {
        var (client, _) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync([
            Event("m.room.encryption", "", """{"algorithm":"m.megolm.v1.aes-sha2"}""")
        ]));
        await Assert.That(RoomFor(client).IsEncrypted).IsTrue();
    }

    [Test]
    public async Task MalformedStateAndMessages_DoNotDiscardLaterMessages()
    {
        var (client, log) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync([
            Event("m.room.name", "", """{"name":42}"""),
            Event("com.example.custom", "", "[]"),
            Event("com.example.custom", null, "{}"),
            Event("m.room.name", "", """{"name":"Valid name"}""")
        ], [
            Event("m.room.message", null, """{"msgtype":"m.text"}"""),
            Event("m.room.message", null, """{"msgtype":"m.text","body":"hello"}""")
        ]));
        await Assert.That(RoomFor(client).Name).IsEqualTo("Valid name");
        var updates = ReadUpdates(client);
        await Assert.That(updates.OfType<ClientIssue>().Count(issue => issue.Kind == ClientIssueKind.MalformedEvent)).IsEqualTo(4);
        await Assert.That(updates.OfType<NewMessage>().Single().Message.Body).IsEqualTo("hello");
        await Assert.That(log.Levels.Contains(LogLevel.Error)).IsFalse();
    }

    [Test]
    public async Task RedactedRoomMetadata_ClearsRoomPropertiesAndReportsChanges()
    {
        var (client, _) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync([
            Event("m.room.name", "", """{"name":"General"}""", "$name"),
            Event("m.room.topic", "", """{"topic":"Daily chat"}""", "$topic"),
            Event("m.room.avatar", "", """{"url":"mxc://example.org/pic"}""", "$avatar"),
            Event("m.room.canonical_alias", "", """{"alias":"#general:example.org","alt_aliases":["#alt:example.org"]}""", "$alias")
        ]));
        var room = RoomFor(client);
        await Assert.That(room.Name).IsEqualTo("General");
        await Assert.That(room.Topic).IsEqualTo("Daily chat");
        await Assert.That(room.AvatarUrl).IsEqualTo("mxc://example.org/pic");
        await Assert.That(room.CanonicalAlias?.Full).IsEqualTo("#general:example.org");
        await Assert.That(room.AltAliases?.Single().Full).IsEqualTo("#alt:example.org");

        await client.HandleSyncResponseForTestingAsync(Sync(timeline: [
            Redaction("$r1", "$name"),
            Redaction("$r2", "$topic"),
            Redaction("$r3", "$avatar"),
            Redaction("$r4", "$alias")
        ]));

        await Assert.That(room.Name).IsNull();
        await Assert.That(room.Topic).IsNull();
        await Assert.That(room.AvatarUrl).IsNull();
        await Assert.That(room.CanonicalAlias).IsNull();
        await Assert.That(room.AltAliases).IsEmpty();
        await Assert.That(room.StateEvents[("m.room.name", "")].Content.EnumerateObject().Count()).IsEqualTo(0);

        var changes = ReadUpdates(client).OfType<RoomChanged>().Select(c => c.Change).ToList();
        await Assert.That(changes).Contains(RoomChange.Name);
        await Assert.That(changes).Contains(RoomChange.Topic);
        await Assert.That(changes).Contains(RoomChange.Avatar);
    }

    [Test]
    public async Task RedactedMemberEvent_StripsProfileButKeepsMembership()
    {
        var (client, _) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync([
            Event("m.room.member", "@alice:example.org",
                """{"membership":"join","displayname":"Alice","avatar_url":"mxc://example.org/a","third_party_invite":{"display_name":"alice@example.org","signed":{"mxid":"@alice:example.org"}}}""",
                "$member")
        ]));
        var room = RoomFor(client);
        var alice = room.Users[UserId.Parse("@alice:example.org")];
        await Assert.That(alice.RoomName).IsEqualTo("Alice");
        await Assert.That(alice.AvatarUrl).IsEqualTo("mxc://example.org/a");
        await Assert.That(alice.Membership).IsEqualTo(Membership.Join);

        await client.HandleSyncResponseForTestingAsync(Sync(timeline: [Redaction("$r1", "$member")]));

        await Assert.That(alice.RoomName).IsNull();
        await Assert.That(alice.AvatarUrl).IsNull();
        await Assert.That(alice.Membership).IsEqualTo(Membership.Join);
        var stored = room.StateEvents[("m.room.member", "@alice:example.org")].Content;
        await Assert.That(stored.GetProperty("membership").GetString()).IsEqualTo("join");
        await Assert.That(stored.TryGetProperty("displayname", out _)).IsFalse();
        await Assert.That(stored.GetProperty("third_party_invite").GetProperty("signed").GetProperty("mxid").GetString())
            .IsEqualTo("@alice:example.org");
        await Assert.That(stored.GetProperty("third_party_invite").TryGetProperty("display_name", out _)).IsFalse();
        await Assert.That(ReadUpdates(client).OfType<RoomChanged>().Select(c => c.Change)).Contains(RoomChange.Members);
    }

    [Test]
    public async Task RedactedEncryptionAndCreateState_PreserveProtectedState()
    {
        var (client, log) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync([
            Event("m.room.create", "", """{"type":"m.space","room_version":"11"}""", "$create"),
            Event("m.room.encryption", "", """{"algorithm":"m.megolm.v1.aes-sha2"}""", "$enc")
        ]));
        var room = RoomFor(client);
        await Assert.That(room.IsEncrypted).IsTrue();
        await Assert.That(room.IsSpace).IsTrue();

        await client.HandleSyncResponseForTestingAsync(Sync(timeline: [
            Redaction("$r1", "$create"),
            Redaction("$r2", "$enc")
        ]));

        await Assert.That(room.IsEncrypted).IsTrue();
        await Assert.That(room.IsSpace).IsTrue();
        await Assert.That(room.StateEvents[("m.room.create", "")].Content.GetProperty("type").GetString()).IsEqualTo("m.space");
        await Assert.That(room.StateEvents[("m.room.encryption", "")].Content.EnumerateObject().Count()).IsEqualTo(0);
        await Assert.That(log.Levels.Any(l => l >= LogLevel.Warning)).IsFalse();
    }

    [Test]
    public async Task RedactedPowerLevels_StripsUnprotectedKeysAndReportsChange()
    {
        var (client, _) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync([
            Event("m.room.power_levels", "", """{"ban":70,"invite":10,"notifications":{"room":100},"custom":"x"}""", "$pl")
        ]));
        var room = RoomFor(client);
        await Assert.That(room.PowerLevels.Ban).IsEqualTo(70);
        await Assert.That(room.PowerLevels.Invite).IsEqualTo(10);
        await Assert.That(room.PowerLevels.RoomNotification).IsEqualTo(100);

        await client.HandleSyncResponseForTestingAsync(Sync(timeline: [Redaction("$r1", "$pl")]));

        await Assert.That(room.PowerLevels.Ban).IsEqualTo(70);
        await Assert.That(room.PowerLevels.Invite).IsEqualTo(10);
        await Assert.That(room.PowerLevels.RoomNotification).IsEqualTo(50);
        await Assert.That(room.StateEvents[("m.room.power_levels", "")].Content.TryGetProperty("custom", out _)).IsFalse();
        await Assert.That(ReadUpdates(client).OfType<RoomChanged>().Select(c => c.Change)).Contains(RoomChange.PowerLevels);
    }

    [Test]
    public async Task RedactionOfSupersededStateEvent_LeavesCurrentStateUntouched()
    {
        var (client, _) = CreateClient();
        await client.HandleSyncResponseForTestingAsync(Sync([
            Event("m.room.name", "", """{"name":"Old"}""", "$old")
        ]));
        await client.HandleSyncResponseForTestingAsync(Sync(timeline: [
            Event("m.room.name", "", """{"name":"New"}""", "$new"),
            Redaction("$r1", "$old")
        ]));
        await Assert.That(RoomFor(client).Name).IsEqualTo("New");
    }

    private static RoomEvent Event(string type, string? key, string content, string eventId = "$event") => new()
    {
        Type = type, StateKey = key, Content = JsonSerializer.Deserialize<JsonElement>(content),
        Sender = "@sender:example.org", EventId = eventId, OriginServerTs = 1700000000000
    };

    private static RoomEvent Redaction(string eventId, string targetId) => new()
    {
        Type = "m.room.redaction", StateKey = null, Redacts = targetId,
        Content = JsonSerializer.Deserialize<JsonElement>($$"""{"redacts":"{{targetId}}"}"""),
        Sender = "@mod:example.org", EventId = eventId, OriginServerTs = 1700000001000
    };

    private static List<object?> ReadUpdates(MatrixClient client)
    {
        List<object?> updates = [];
        while (client.Updates.TryRead(out var update))
            updates.Add(update.Value);
        return updates;
    }

    private static SyncResponse Sync(List<RoomEvent>? state = null, List<RoomEvent>? timeline = null) => new()
    {
        NextBatch = "next",
        Rooms = new SyncRooms
        {
            Joined = new Dictionary<string, SyncJoinedRoom>
            {
                ["!room:example.org"] = new()
                {
                    State = new() { Events = state }, Timeline = new() { Events = timeline }
                }
            }
        }
    };

    private static Room RoomFor(MatrixClient client)
    {
        RoomId.TryParse("!room:example.org", out var id);
        return client.GetOrAddRoom(id!);
    }

    private static (MatrixClient Client, RecordingLogger Log) CreateClient()
    {
        var logger = new RecordingLogger();
        UserId.TryParse("@bot:example.org", out var user);
        var parameters = new HttpClientParameters(new HttpClient(new StubHandler()), "https://example.org", "token", logger, CancellationToken.None);
        return (MatrixClient.CreateForTesting(parameters, user!), logger);
    }

    // Receipts must never reach a real server during these tests.
    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Levels.Add(logLevel);
    }
}
