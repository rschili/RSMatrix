using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RSMatrix.Http;

namespace RSMatrix.Tests;

public class SyncResilienceTests
{
    private const string Message = """
        {"type":"m.room.message","sender":"@alice:example.org","event_id":"$message",
         "origin_server_ts":1700000000000,"content":{"msgtype":"m.text","body":"hello"}}
        """;

    [Test]
    public async Task MalformedEvents_DoNotDiscardOtherEventsOrRooms()
    {
        using var context = new MatrixTestContext();
        await context.Process("""
        {"next_batch":"next","account_data":{"events":[null]},"presence":{"events":[null,
          {"type":"m.presence","sender":"@alice:example.org","content":{"presence":"invalid"}},
          {"type":"m.presence","sender":"@alice:example.org","content":[]},
          {"type":"m.presence","sender":"@alice:example.org","content":{"presence":"online"}}]},
         "rooms":{"join":{"!bad:example.org":null,"!room:example.org":{
           "ephemeral":{"events":[null]},"state":{"events":[null]},"timeline":{"events":[null,{{Message}}]}},
           "!other:example.org":{"timeline":{"events":[{{Message}}]}}},
          "invite":{"!bad:example.org":null,"!broken:example.org":{"invite_state":{"events":[null,
             {"type":"m.room.member","state_key":"@bot:example.org","sender":"@alice:example.org","content":{"membership":"invite","is_direct":"wrong"}}]}},
           "!invite:example.org":{"invite_state":{"events":[
             {"type":"m.room.member","state_key":"@bot:example.org","sender":"@alice:example.org","content":{"membership":"invite","is_direct":true}}]}}}}}
        """.Replace("{{Message}}", Message));

        var updates = context.ReadUpdates();
        var messages = updates.Select(u => u.Value).OfType<Models.NewMessage>().Select(u => u.Message).ToList();
        await Assert.That(messages.Count).IsEqualTo(2);
        await Assert.That(messages[0].Sender.User.Presence).IsEqualTo(Models.Presence.Online);
        var invites = updates.Select(u => u.Value).OfType<Models.Request>().Select(r => (Models.RoomInvite)r.Value!).ToList();
        await Assert.That(string.Join(",", invites.Select(i => $"{i.RoomId.Full}:{i.IsDirect}"))).IsEqualTo("!broken:example.org:False,!invite:example.org:True");
        await Assert.That(context.Logs.Any(l => l.Level == LogLevel.Error)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BrokenEnvelopes_AreReportedIndividually_AndSyncAdvances(bool diagnostics)
    {
        using var context = new MatrixTestContext(diagnostics: diagnostics ? new MatrixDiagnostics(DiagnosticsMode.Unhandled) : null);
        context.Send = (_, _) => Task.FromResult(context.Requests.Count switch
        {
            1 => MatrixTestContext.Json("""{"next_batch":"first"}"""),
            2 => MatrixTestContext.Json("""
                {"next_batch":"after_bad_events","to_device":{"events":[{"type":42,"content":{}}]},
                 "rooms":{"join":{"!room:example.org":{
                   "state":{"events":[{"type":"m.room.encryption","state_key":"","content":{"algorithm":"unknown"},
                     "event_id":"$bad","origin_server_ts":1}]},
                   "timeline":{"events":[{"type":"m.room.message","sender":"@alice:example.org","event_id":"$broken",
                     "origin_server_ts":1.5,"content":{"body":"private message"}},{{Message}}]}}},
                   "invite":{"!invite:example.org":{"invite_state":{"events":[
                     {"type":"m.room.encryption","state_key":"","content":{"algorithm":"unknown"}},
                     {"type":"m.room.member","state_key":"@bot:example.org","sender":"@alice:example.org","content":{"membership":"invite","is_direct":"wrong"}}]}}}}}
                """.Replace("{{Message}}", Message)),
            _ => MatrixTestContext.Json("""{"errcode":"M_UNKNOWN_TOKEN"}""", HttpStatusCode.Unauthorized)
        });
        await context.Client.SyncAsync();

        var values = context.ReadUpdates().Select(u => u.Value).ToList();
        await Assert.That(values.OfType<Models.ClientIssue>().Count(i => i.Kind == Models.ClientIssueKind.MalformedEvent)).IsEqualTo(4);
        await Assert.That(values.OfType<Models.NewMessage>().Single().Message.Body).IsEqualTo("hello");
        await Assert.That(values.OfType<Models.Request>().Single().Value is Models.RoomInvite { IsEncrypted: false, IsDirect: false }).IsTrue();
        await Assert.That(context.Room().IsEncrypted).IsFalse();
        await Assert.That(context.Requests.Last().Path).Contains("since=after_bad_events");
        await Assert.That(context.Logs.Any(l => l.Message.Contains("private message"))).IsFalse();
        await Assert.That(context.Logs.Any(l => l.Level == LogLevel.Debug && l.Message.Contains("sender: Undefined"))).IsTrue();
    }

    [Test]
    [Arguments("{}")]
    [Arguments("{\"next_batch\":null}")]
    [Arguments("{\"next_batch\":\"next\",\"presence\":{\"events\":{}}}")]
    [Arguments("{\"next_batch\":\"next\",\"presence\":{\"events\":[{]}}")]
    public async Task BrokenResponse_IsNotTreatedAsAnInvalidEvent(string json)
    {
        using var context = new MatrixTestContext();
        await Assert.ThrowsAsync<JsonException>(() => context.Process(json));
    }

    [Test]
    public async Task ClosedMessageChannel_IsNotSilentlyIgnored()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(
            """{"errcode":"M_UNKNOWN_TOKEN"}""", HttpStatusCode.Unauthorized));
        await context.Client.SyncAsync(); // completes/faults the channel
        await Assert.ThrowsAsync<ChannelClosedException>(() => context.Process("""
        {"next_batch":"next","rooms":{"join":{"!room:example.org":{"timeline":{"events":[{{Message}}]}}}}}
        """.Replace("{{Message}}", Message)));
        await Assert.That(context.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task MalformedPresence_IsSkipped_AndNextSyncUsesTheToken()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) => Task.FromResult(!request.RequestUri!.AbsolutePath.EndsWith("/sync")
            ? MatrixTestContext.Json("{}")
            : context.Requests.Count(r => r.Path.Contains("/sync")) == 1
            ? MatrixTestContext.Json("""
              {"next_batch":"after_bad_presence","presence":{"events":[{"type":"m.presence","sender":"@alice:example.org","content":{"presence":"invalid"}}]},
               "rooms":{"join":{"!room:example.org":{"timeline":{"events":[{{Message}}]}}}}}
              """.Replace("{{Message}}", Message))
            : MatrixTestContext.Json("""{"errcode":"M_UNKNOWN_TOKEN"}""", HttpStatusCode.Unauthorized));
        await context.Client.SyncAsync();
        // The first sync has no sync position, so its message only goes to the room's history.
        await Assert.That(context.ReadMessages()).IsEmpty();
        await Assert.That((await context.Room().GetMessagesAsync(1)).Single().Id).IsEqualTo("$message");
        var syncs = context.Requests.Where(r => r.Path.Contains("/sync")).ToList();
        await Assert.That(syncs.Count).IsEqualTo(2);
        await Assert.That(syncs[1].Path.Contains("since=after_bad_presence")).IsTrue();
    }

    [Test]
    public async Task SyncWithoutPosition_KeepsMessagesInHistory_AndReportsOnlyLaterOnes()
    {
        using var context = new MatrixTestContext();
        const string encrypted = """
            {"type":"m.room.encrypted","sender":"@alice:example.org","event_id":"$encrypted","origin_server_ts":1700000000001,
             "content":{"algorithm":"m.megolm.v1.aes-sha2","ciphertext":"x","session_id":"s"}}
            """;
        const string reaction = """
            {"type":"m.reaction","sender":"@alice:example.org","event_id":"$reaction","origin_server_ts":1700000000002,
             "content":{"m.relates_to":{"rel_type":"m.annotation","event_id":"$message","key":"👍"}}}
            """;
        const string invite = """
            "invite":{"!invite:example.org":{"invite_state":{"events":[
              {"type":"m.room.member","state_key":"@bot:example.org","sender":"@alice:example.org","content":{"membership":"invite"}}]}}}
            """;
        var syncCount = 0;
        context.Send = (request, _) => Task.FromResult(!request.RequestUri!.AbsolutePath.EndsWith("/sync")
            ? MatrixTestContext.Json("{}")
            : ++syncCount switch
            {
                1 => MatrixTestContext.Json("""
                    {"next_batch":"first","rooms":{"join":{"!room:example.org":{"timeline":{"events":[{{Message}},{{Encrypted}},{{Reaction}}]}}},
                     {{Invite}}}}
                    """.Replace("{{Message}}", Message).Replace("{{Encrypted}}", encrypted).Replace("{{Reaction}}", reaction).Replace("{{Invite}}", invite)),
                2 => MatrixTestContext.Json("""
                    {"next_batch":"second","rooms":{"join":{"!room:example.org":{"timeline":{"events":[{{Message}}]}}}}}
                    """.Replace("{{Message}}", Message.Replace("$message", "$later"))),
                _ => MatrixTestContext.Json("""{"errcode":"M_UNKNOWN_TOKEN"}""", HttpStatusCode.Unauthorized),
            });
        await context.Client.SyncAsync();

        var updates = context.ReadUpdates().Select(u => u.Value).ToList();
        await Assert.That(updates.OfType<Models.NewMessage>().Select(m => m.Message.Id)).IsEquivalentTo(["$later"]);
        await Assert.That(updates.OfType<Models.MessageChanged>().Any()).IsFalse();
        await Assert.That(updates.OfType<Models.ClientIssue>().Any(i => i.Kind == Models.ClientIssueKind.DecryptionFailed)).IsFalse();
        await Assert.That(updates.OfType<Models.Request>().Count()).IsEqualTo(1);
        var history = await context.Room().GetMessagesAsync(2);
        await Assert.That(history.Select(m => m.Id)).IsEquivalentTo(["$message", "$later"]);
        await Assert.That(history[0].Reactions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task LatestMessage_IsTheNewestMessageInTheCache()
    {
        using var context = new MatrixTestContext();
        await Assert.That(context.Room().LatestMessage).IsNull();
        const string reaction = """
            {"type":"m.reaction","sender":"@alice:example.org","event_id":"$reaction","origin_server_ts":1700000000002,
             "content":{"m.relates_to":{"rel_type":"m.annotation","event_id":"$later","key":"👍"}}}
            """;
        await context.Process("""
            {"next_batch":"next","rooms":{"join":{"!room:example.org":{"timeline":{"events":[{{Message}},{{Later}},{{Reaction}}]}}}}}
            """.Replace("{{Message}}", Message).Replace("{{Later}}", Message.Replace("$message", "$later")).Replace("{{Reaction}}", reaction));

        var latest = context.Room().LatestMessage;
        await Assert.That(latest!.Id).IsEqualTo("$later");
        await Assert.That(latest.Reactions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task UnexpectedFailureInOneEvent_SkipsIt_AndTheSyncAdvances()
    {
        using var context = new MatrixTestContext(new ThrowOnPresenceLogger(), new MatrixDiagnostics(DiagnosticsMode.Unhandled));
        context.Send = (_, _) => Task.FromResult(context.Requests.Count(r => r.Path.Contains("/sync")) == 1
            ? MatrixTestContext.Json("""
              {"next_batch":"after_failure","presence":{"events":[{"type":"example.presence","sender":"@alice:example.org","content":{}}]}}
              """)
            : MatrixTestContext.Json("""{"errcode":"M_UNKNOWN_TOKEN"}""", HttpStatusCode.Unauthorized));
        await context.Client.SyncAsync();
        var syncs = context.Requests.Where(r => r.Path.Contains("/sync")).ToList();
        await Assert.That(syncs.Count).IsEqualTo(2);
        await Assert.That(syncs[1].Path.Contains("since=after_failure")).IsTrue();
        await Assert.That(context.ReadUpdates().Any(u => u.Value is Models.ClientIssue { Exception: InvalidOperationException })).IsTrue();
    }

    [Test]
    public async Task MessageWithNullBody_IsReadAsEmpty_AndLaterEventsArrive()
    {
        using var context = new MatrixTestContext();
        const string reply = """
            {"type":"m.room.message","sender":"@alice:example.org","event_id":"$reply","origin_server_ts":1700000000001,
             "content":{"msgtype":"m.text","body":null,"m.relates_to":{"m.in_reply_to":{"event_id":"$message"}}}}
            """;
        const string edit = """
            {"type":"m.room.message","sender":"@alice:example.org","event_id":"$edit","origin_server_ts":1700000000002,
             "content":{"msgtype":"m.text","body":null,"m.new_content":{"msgtype":"m.text","body":null},
                        "m.relates_to":{"rel_type":"m.replace","event_id":"$message"}}}
            """;
        const string file = """
            {"type":"m.room.message","sender":"@alice:example.org","event_id":"$file","origin_server_ts":1700000000003,
             "content":{"msgtype":"m.file","body":null,"url":"mxc://example.org/file"}}
            """;
        await context.Process("""
            {"next_batch":"next","rooms":{"join":{"!room:example.org":{"timeline":{"events":[{{Message}},{{Reply}},{{Edit}},{{File}},{{Later}}]}}}}}
            """.Replace("{{Message}}", Message).Replace("{{Reply}}", reply).Replace("{{Edit}}", edit).Replace("{{File}}", file)
            .Replace("{{Later}}", Message.Replace("$message", "$later")));

        var messages = context.ReadMessages();
        await Assert.That(messages.Select(m => m.Id)).IsEquivalentTo(["$message", "$reply", "$file", "$later"]);
        await Assert.That(messages.Single(m => m.Id == "$reply").Body).IsEqualTo("");
        await Assert.That(messages.Single(m => m.Id == "$file").Attachment!.FileName).IsEqualTo("");
        await Assert.That((await context.Room().GetMessagesAsync(4)).Single(m => m.Id == "$message").Body).IsEqualTo("");
    }

    [Test]
    public async Task ReceiptsWithUnusableTimestamps_AreKeptWithoutTime()
    {
        using var context = new MatrixTestContext();
        await context.Process("""
            {"next_batch":"next","rooms":{"join":{"!room:example.org":{"timeline":{"events":[{{Message}}]},
             "ephemeral":{"events":[{"type":"m.receipt","content":{"$message":{"m.read":{
               "@carol:example.org":{"ts":"abc"},"@dave:example.org":{"ts":9223372036854775807},"@erin:example.org":{"ts":-5}}}}}]}}}}}
            """.Replace("{{Message}}", Message));

        var receipts = context.Room().ReadReceipts;
        await Assert.That(receipts.Select(r => r.User.User.UserId.Full))
            .IsEquivalentTo(["@carol:example.org", "@dave:example.org", "@erin:example.org"]);
        await Assert.That(receipts.All(r => r.MessageId == "$message" && r.Timestamp == default)).IsTrue();
    }

    [Test]
    [Arguments(9223372036854775807L)]
    [Arguments(-1L)]
    public async Task PresenceWithUnusableLastActiveTime_KeepsTheRest(long lastActiveAgo)
    {
        using var context = new MatrixTestContext();
        await context.Process($$$"""
            {"next_batch":"next","presence":{"events":[{"type":"m.presence","sender":"@alice:example.org",
             "content":{"presence":"online","status_msg":"here","last_active_ago":{{{lastActiveAgo}}}}}]}}
            """);

        Models.UserId.TryParse("@alice:example.org", out var aliceId);
        var alice = context.Client.GetOrAddUser(aliceId!);
        await Assert.That(alice.Presence).IsEqualTo(Models.Presence.Online);
        await Assert.That(alice.StatusMessage).IsEqualTo("here");
        await Assert.That(alice.LastActiveAt).IsNull();
    }

    [Test]
    public async Task MalformedStateTimestampsAndEmptyEventIds_AreSkippedWithoutStoppingSync()
    {
        using var context = new MatrixTestContext();
        await context.Process("""
            {"next_batch":"next","rooms":{"join":{"!room:example.org":{
              "state":{"events":[
                {"type":"m.room.topic","state_key":"","sender":"@alice:example.org","event_id":"$badts",
                 "origin_server_ts":9223372036854775807,"content":{"topic":"ignored"}},
                {"type":"m.room.name","state_key":"","sender":"@alice:example.org","event_id":"",
                 "origin_server_ts":1700000000000,"content":{"name":"ignored"}},
                {"type":"m.room.name","state_key":"","sender":"@alice:example.org","event_id":"$goodname",
                 "origin_server_ts":1700000000000,"content":{"name":"Valid"}}
              ]},
              "timeline":{"events":[
                {"type":"m.room.message","sender":"@alice:example.org","event_id":"",
                 "origin_server_ts":1700000000001,"content":{"msgtype":"m.text","body":"no id"}},
                {{Message}}
              ]}
            }}}}
            """.Replace("{{Message}}", Message));

        var room = context.Room();
        await Assert.That(room.Name).IsEqualTo("Valid");
        await Assert.That(room.Topic).IsNull();
        await Assert.That(room.StateEvents.ContainsKey(("m.room.topic", ""))).IsFalse();
        var messages = context.ReadMessages();
        await Assert.That(messages.Select(m => m.Id)).IsEquivalentTo(["$message"]);
    }

    private sealed class ThrowOnPresenceLogger : ILogger
    {
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, error).StartsWith("Unhandled PresenceEvent"))
                throw new InvalidOperationException("Simulated unexpected processing failure");
        }
    }
}
