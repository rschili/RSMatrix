using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class ReadStateTests
{
    private const string Own = "@bot:example.org";

    private static string Sync(string[] timeline, string? receipts = null, string? unread = null, bool limited = false)
    {
        var ephemeral = receipts == null ? "" : ""","ephemeral":{"events":[{"type":"m.receipt","content":""" + receipts + "}]}";
        var counts = unread == null ? "" : $$""","unread_notifications":{{unread}}""";
        var limitedJson = limited ? "true" : "false";
        return """{"next_batch":"next","rooms":{"join":{"!room:example.org":{"timeline":{"limited":""" + limitedJson
            + ""","events":[""" + string.Join(",", timeline) + "]}" + ephemeral + counts + "}}}}";
    }

    private static string Receipt(string eventId, string user = Own, string type = "m.read", string threadId = "")
        => $$"""{"{{eventId}}":{"{{type}}":{"{{user}}":{"ts":1700000000000{{threadId}}""" + "}}}}";

    private static string Join(string id, string user = "@carol:example.org")
        => Event(id, "m.room.member", """{"membership":"join"}""", user, extra: $$""","state_key":"{{user}}" """);

    private static List<RoomChanged> RoomChanges(MatrixTestContext context)
        => context.ReadUpdates().Select(update => update.Value).OfType<RoomChanged>().ToList();

    [Test]
    public async Task Counts_ComeFromTheServer_AndChangesAreReported()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi")], unread: """{"notification_count":2,"highlight_count":1}"""));
        var room = context.Room();
        await Assert.That(room.NotificationCount).IsEqualTo(2);
        await Assert.That(room.MentionCount).IsEqualTo(1);
        await Assert.That(room.HasUnread).IsTrue();
        await Assert.That(RoomChanges(context)).IsEmpty();

        await context.Process(Sync([], receipts: Receipt("$a"), unread: """{"notification_count":0,"highlight_count":0}"""));

        await Assert.That(room.NotificationCount).IsEqualTo(0);
        await Assert.That(room.HasUnread).IsFalse();
        await Assert.That(RoomChanges(context).Single().Change).IsEqualTo(RoomChange.Unread);
    }

    [Test]
    public async Task HasUnread_FollowsOurReceipt_AlsoOnEventsThatArentMessages()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi"), Join("$join")], receipts: Receipt("$join")));
        var room = context.Room();
        await Assert.That(room.HasUnread).IsFalse();

        await context.Process(Sync([Text("$b", "anyone?")]));
        await Assert.That(room.HasUnread).IsTrue();

        // An older receipt, for example from another device, doesn't move ours back.
        await context.Process(Sync([], receipts: Receipt("$b")));
        await context.Process(Sync([], receipts: Receipt("$a", type: "m.read.private")));
        await Assert.That(room.HasUnread).IsFalse();
    }

    [Test]
    public async Task HasUnread_IgnoresOtherUsersReceipts_AndThreadReceipts()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi")], receipts: Receipt("$a", user: "@alice:example.org")));
        await context.Process(Sync([], receipts: Receipt("$a", threadId: ""","thread_id":"$root" """)));
        await Assert.That(context.Room().HasUnread).IsTrue();

        await context.Process(Sync([], receipts: Receipt("$a", threadId: ""","thread_id":"main" """)));
        await Assert.That(context.Room().HasUnread).IsFalse();
    }

    [Test]
    public async Task HasUnread_OurOwnMessageCountsAsRead()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi"), Text("$own", "hello", sender: Own)]));
        await Assert.That(context.Room().HasUnread).IsFalse();
    }

    [Test]
    public async Task HasUnread_AfterAGap_CountsTheNewMessages()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi")], receipts: Receipt("$a")));
        await Assert.That(context.Room().HasUnread).IsFalse();

        await context.Process(Sync([Text("$z", "much later")], limited: true));
        await Assert.That(context.Room().HasUnread).IsTrue();
    }

    private const string ThreadReply = ""","m.relates_to":{"rel_type":"m.thread","event_id":"$a"}""";

    [Test]
    public async Task FirstUnread_IsTheFirstMainTimelineMessageAfterTheReceiptAndOurOwnMessages()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi"), Reaction("$r", "$a", "👍")], receipts: Receipt("$r")));
        var room = context.Room();
        await Assert.That(await room.GetFirstUnreadMessageAsync()).IsNull();

        await context.Process(Sync([Text("$t", "in thread", relatesTo: ThreadReply), Text("$b", "one"), Text("$c", "two")]));
        await Assert.That((await room.GetFirstUnreadMessageAsync())?.Id).IsEqualTo("$b");

        await context.Process(Sync([Text("$own", "me", sender: Own), Text("$d", "three")]));
        await Assert.That((await room.GetFirstUnreadMessageAsync())?.Id).IsEqualTo("$d");
        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task FirstUnread_WhenTheReceiptIsBeforeAGap_WalksForwardFromIt()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi")], receipts: Receipt("$a")));
        await context.Process(Sync([Text("$z", "much later")], limited: true));
        context.Send = (request, _) => Task.FromResult(MatrixTestContext.Json(request.RequestUri!.PathAndQuery switch
        {
            var path when path.Contains("/context/%24a") => """{"start":"s0","end":"e0"}""",
            var path when path.Contains("from=e0") => """{"start":"e0","end":"e1","chunk":[""" + string.Join(",",
                Reaction("$r", "$a", "👍"), Text("$b", "skipped by our own message"), Text("$own", "me", sender: Own)) + "]}",
            var path when path.Contains("from=e1") => """{"start":"e1","end":"e2","chunk":[""" + string.Join(",",
                Text("$t", "in thread", relatesTo: ThreadReply), Text("$c", "first unread"), Text("$d", "next")) + "]}",
            var path => throw new InvalidOperationException($"Unexpected request {path}"),
        }));

        var firstUnread = await context.Room().GetFirstUnreadMessageAsync();

        await Assert.That(firstUnread?.Id).IsEqualTo("$c");
        await Assert.That(firstUnread!.HasAllReactions).IsFalse();
    }

    [Test]
    public async Task ReadReceipts_OfOthers_SitOnTheNewestMessageAtOrBeforeTheirEvent()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi"), Reaction("$r", "$a", "👍"), Text("$b", "there", sender: Own)],
            receipts: Receipt("$r", "@carol:example.org")));
        var room = context.Room();
        await Assert.That(room.ReadReceipts.Single() is { MessageId: "$a", User.User.UserId.Full: "@carol:example.org" }).IsTrue();
        await Assert.That(RoomChanges(context)).IsEmpty();

        // Thread receipts go to GetThreadReadReceipts and emit Receipts, without touching main ReadReceipts.
        await context.Process(Sync([], receipts: Receipt("$b", "@carol:example.org", threadId: ""","thread_id":"$a" """)));
        await Assert.That(room.ReadReceipts.Single().MessageId).IsEqualTo("$a");
        await Assert.That(room.GetThreadReadReceipts("$a").Single() is { MessageId: "$b", User.User.UserId.Full: "@carol:example.org" }).IsTrue();
        await Assert.That(RoomChanges(context).Single().Change).IsEqualTo(RoomChange.Receipts);

        // Private receipts of others and our own aren't listed; an unknown event is kept as it is.
        await context.Process(Sync([], receipts: Receipt("$b", "@dave:example.org", type: "m.read.private")));
        await context.Process(Sync([], receipts: Receipt("$b")));
        await Assert.That(RoomChanges(context)).IsEmpty();
        await context.Process(Sync([], receipts: Receipt("$elsewhere", "@dave:example.org")));
        await Assert.That(room.ReadReceipts.Select(r => r.MessageId)).IsEquivalentTo(["$a", "$elsewhere"]);
        await Assert.That(RoomChanges(context).Single().Change).IsEqualTo(RoomChange.Receipts);

        await context.Process(Sync([], receipts: Receipt("$b", "@carol:example.org", threadId: ""","thread_id":"main" """)));
        await Assert.That(room.ReadReceipts.Single(r => r.User.User.UserId.Full == "@carol:example.org").MessageId).IsEqualTo("$b");
    }

    [Test]
    public async Task MarkAsRead_PointsAtTheNewestEventFromSomeoneElse_AndClearsTheCounts()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi"), Reaction("$r", "$a", "👍"), Text("$own", "hello", sender: Own)],
            unread: """{"notification_count":1,"highlight_count":1}"""));
        context.ReadUpdates();
        var room = context.Room();

        await room.MarkAsReadAsync();

        var receipt = context.Requests.Single(r => r.Path.Contains("/receipt/m.read/"));
        await Assert.That(receipt.Path).EndsWith("/receipt/m.read/%24r");
        await Assert.That(receipt.Body).IsEqualTo("""{"thread_id":"main"}""");
        var request = context.Requests.Single(r => r.Path.Contains("/read_markers"));
        await Assert.That(request.Body).IsEqualTo("""{"m.fully_read":"$r"}""");
        await Assert.That(room.NotificationCount).IsEqualTo(0);
        await Assert.That(room.MentionCount).IsEqualTo(0);
        await Assert.That(room.HasUnread).IsFalse();
        await Assert.That(RoomChanges(context).Single().Change).IsEqualTo(RoomChange.Unread);

        // Already marked, nothing to send.
        await room.MarkAsReadAsync();
        await Assert.That(context.Requests.Count(r => r.Path.Contains("/read_markers"))).IsEqualTo(1);
    }

    [Test]
    public async Task MarkAsRead_NeverMovesTheReceiptBack()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi"), Text("$b", "there")], receipts: Receipt("$b")));
        var older = (await context.Room().GetMessageAsync("$a"))!;

        await older.MarkAsReadAsync();

        await Assert.That(context.Requests.Where(r => r.Path.Contains("/read_markers"))).IsEmpty();
    }

    [Test]
    public async Task MarkAsRead_WhileARequestRuns_SendsOnlyTheNewestTargetNext()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "one")]));
        var firstRequest = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        context.Send = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/read_markers") && !firstRequest.Task.IsCompleted)
            {
                firstRequest.SetResult();
                await release.Task;
            }
            return MatrixTestContext.Json("{}");
        };
        var room = context.Room();

        var first = room.MarkAsReadAsync();
        await firstRequest.Task;
        await context.Process(Sync([Text("$b", "two")]));
        var second = room.MarkAsReadAsync();
        await context.Process(Sync([Text("$c", "three")]));
        var third = room.MarkAsReadAsync();
        release.SetResult();
        await Task.WhenAll(first, second, third);

        var targets = context.Requests.Where(r => r.Path.Contains("/read_markers")).Select(r => r.Body).ToList();
        await Assert.That(targets).IsEquivalentTo([
            """{"m.fully_read":"$a"}""",
            """{"m.fully_read":"$c"}"""]);
        await Assert.That(room.HasUnread).IsFalse();
    }

    [Test]
    public async Task MarkAsRead_WhenTheRequestFails_KeepsTheRoomUnread()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi")], unread: """{"notification_count":1,"highlight_count":0}"""));
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"errcode":"M_FORBIDDEN"}""", System.Net.HttpStatusCode.Forbidden));
        var room = context.Room();

        await Assert.ThrowsAsync<RSMatrix.Http.MatrixResponseException>(() => room.MarkAsReadAsync());

        await Assert.That(room.NotificationCount).IsEqualTo(1);
        await Assert.That(room.HasUnread).IsTrue();
    }

    [Test]
    public async Task MarkAsRead_WhenUnreadWithoutRecentSyncEvents_FetchesNewestFromOthersAndClearsCounts()
    {
        using var context = new MatrixTestContext();
        // Resumed sync: server reports unread notifications, with no new timeline events in memory.
        await context.Process(Sync([], unread: """{"notification_count":2,"highlight_count":1}"""));
        context.Send = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/messages"))
                return Task.FromResult(MatrixTestContext.Json($$"""{"start":"s","end":"e","chunk":[{{Text("$own", "reply", sender: "@bot:example.org")}},{{Text("$from-alice", "hello")}}]}"""));
            return Task.FromResult(MatrixTestContext.Json("{}"));
        };
        context.ReadUpdates();
        var room = context.Room();
        await Assert.That(room.HasUnread).IsTrue();

        await room.MarkAsReadAsync();

        var receipt = context.Requests.Single(r => r.Path.Contains("/receipt/m.read/"));
        await Assert.That(receipt.Path).EndsWith("/receipt/m.read/%24from-alice");
        await Assert.That(receipt.Body).IsEqualTo("""{"thread_id":"main"}""");
        var marker = context.Requests.Single(r => r.Path.Contains("/read_markers"));
        await Assert.That(marker.Body).IsEqualTo("""{"m.fully_read":"$from-alice"}""");
        await Assert.That(room.NotificationCount).IsEqualTo(0);
        await Assert.That(room.MentionCount).IsEqualTo(0);
        await Assert.That(room.HasUnread).IsFalse();
        await Assert.That(RoomChanges(context).Single().Change).IsEqualTo(RoomChange.Unread);
    }

    [Test]
    public async Task ThreadUnreadCounts_CombineIntoRoomTotals_AndClearIndependently()
    {
        using var context = new MatrixTestContext();
        var threadReply = Event("$reply1", "m.room.message",
            """{"msgtype":"m.text","body":"thread hi","m.relates_to":{"rel_type":"m.thread","event_id":"$root","is_falling_back":true,"m.in_reply_to":{"event_id":"$root"}}}""");
        await context.Process($$$"""
            {
                "next_batch": "s1",
                "rooms": {
                    "join": {
                        "!room:example.org": {
                            "timeline": { "events": [{{{Text("$root", "topic")}}}, {{{threadReply}}}] },
                            "unread_notifications": { "notification_count": 1, "highlight_count": 0 },
                            "unread_thread_notifications": {
                                "$root": { "notification_count": 2, "highlight_count": 1 }
                            }
                        }
                    }
                }
            }
            """);
        context.ReadUpdates();
        var room = context.Room();

        await Assert.That(room.NotificationCount).IsEqualTo(3);
        await Assert.That(room.MentionCount).IsEqualTo(1);
        await Assert.That(room.GetThreadUnreadCount("$root")).IsEqualTo(new UnreadCount(2, 1));
        await Assert.That(room.ThreadUnreadCounts.Keys).IsEquivalentTo(["$root"]);

        // Marking main timeline read clears only main counts, keeping thread unread.
        await room.MarkAsReadAsync();
        await Assert.That(room.NotificationCount).IsEqualTo(2);
        await Assert.That(room.MentionCount).IsEqualTo(1);
        await Assert.That(room.HasUnread).IsTrue();
        await Assert.That(room.GetThreadUnreadCount("$root")).IsEqualTo(new UnreadCount(2, 1));
        context.ReadUpdates();

        // Marking the thread read sends a threaded receipt and clears the thread count.
        await room.MarkThreadAsReadAsync("$root");
        var threadReceipt = context.Requests.Last(r => r.Path.Contains("/receipt/m.read/"));
        await Assert.That(threadReceipt.Path).EndsWith("/receipt/m.read/%24reply1");
        await Assert.That(threadReceipt.Body).IsEqualTo("""{"thread_id":"$root"}""");
        await Assert.That(room.NotificationCount).IsEqualTo(0);
        await Assert.That(room.MentionCount).IsEqualTo(0);
        await Assert.That(room.HasUnread).IsFalse();
        await Assert.That(room.ThreadUnreadCounts).IsEmpty();
        await Assert.That(RoomChanges(context).Single().Change).IsEqualTo(RoomChange.Unread);
    }

    [Test]
    public async Task GetThreadsAsync_PaginatesAndIncludesBundledThreadSummaries()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Text("$a", "hi")]));
        var room = context.Room();

        var call = 0;
        context.Send = (_, _) =>
        {
            call++;
            if (call == 1)
            {
                return Task.FromResult(MatrixTestContext.Json("""
                    {
                        "chunk": [
                            {
                                "event_id": "$root1",
                                "type": "m.room.message",
                                "sender": "@alice:example.org",
                                "origin_server_ts": 1700000000000,
                                "content": { "msgtype": "m.text", "body": "First thread" },
                                "unsigned": {
                                    "m.relations": {
                                        "m.thread": {
                                            "count": 3,
                                            "current_user_participated": true,
                                            "latest_event": {
                                                "event_id": "$r3",
                                                "type": "m.room.message",
                                                "sender": "@bob:example.org",
                                                "origin_server_ts": 1700000005000,
                                                "content": { "msgtype": "m.text", "body": "Latest reply" }
                                            }
                                        }
                                    }
                                }
                            }
                        ],
                        "next_batch": "t2"
                    }
                    """));
            }
            return Task.FromResult(MatrixTestContext.Json("""
                {
                    "chunk": [
                        {
                            "event_id": "$root2",
                            "type": "m.room.message",
                            "sender": "@bob:example.org",
                            "origin_server_ts": 1700000001000,
                            "content": { "msgtype": "m.text", "body": "Second thread" }
                        }
                    ]
                }
                """));
        };

        var page1 = await room.GetThreadsAsync(participatedOnly: true, limit: 1);
        await Assert.That(page1.Threads.Count).IsEqualTo(1);
        await Assert.That(page1.Threads[0].Id).IsEqualTo("$root1");
        await Assert.That(page1.Threads[0].Thread?.ReplyCount).IsEqualTo(3);
        await Assert.That(page1.Threads[0].Thread?.CurrentUserParticipated).IsTrue();
        await Assert.That(page1.Threads[0].Thread?.LatestReply?.Body).IsEqualTo("Latest reply");
        await Assert.That(page1.HasMore).IsTrue();

        var page2 = await page1.GetNextAsync();
        await Assert.That(page2.Threads.Single().Id).IsEqualTo("$root2");
        await Assert.That(page2.HasMore).IsFalse();
        await Assert.ThrowsAsync<InvalidOperationException>(() => page2.GetNextAsync());

        await Assert.That(context.Requests[0].Path).Contains("/threads?limit=1&include=participated");
        await Assert.That(context.Requests[1].Path).Contains("from=t2");
    }

    [Test]
    public async Task OwnReceipts_WithoutTimelineEvents_KeepTheNewerTimestamp()
    {
        using var context = new MatrixTestContext();
        // Resumed initial sync (timeline limit 0) carrying both a newer main-thread receipt (Element X)
        // and an older unthreaded receipt (RSMatrix) in either order.
        var receipts = $$$$"""
            {
              "$newer":{"m.read":{"{{{{Own}}}}":{"ts":1700000002000,"thread_id":"main"}}},
              "$older":{"m.read":{"{{{{Own}}}}":{"ts":1700000001000}}}
            }
            """;
        await context.Process(Sync([], receipts: receipts));
        await context.Process(Sync([Text("$after", "new message")]));
        context.Send = (request, _) => Task.FromResult(MatrixTestContext.Json(request.RequestUri!.PathAndQuery switch
        {
            var path when path.Contains("/context/%24newer") => """{"start":"s0","end":"e0"}""",
            var path when path.Contains("from=e0") => $$"""{"start":"e0","end":"e1","chunk":[{{Text("$after", "new message")}}]}""",
            var path => throw new InvalidOperationException($"Unexpected request {path}"),
        }));

        var firstUnread = await context.Room().GetFirstUnreadMessageAsync();

        await Assert.That(firstUnread?.Id).IsEqualTo("$after");
    }
}
