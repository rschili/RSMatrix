using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class ReadStateTests
{
    [Test, MatrixDataSource]
    public async Task Counts_FollowTheReadReceipt(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginAsync(aliceName);
        var bobRaw = await server.LoginAsync(bobName);
        var bobId = $"@{bobName}:localhost";

        // A public room, so Bob joins without an invite. Synapse sometimes counts an invite as a notification.
        var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "public_chat" });
        var roomPath = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(created.GetProperty("room_id").GetString()!)}";
        await LocalHomeserver.RequestAsync(bobRaw, $"{roomPath}/join", HttpMethod.Post, new { });
        async Task<string> SendAsync(object content) => (await LocalHomeserver.RequestAsync(alice,
            $"{roomPath}/send/m.room.message/{Guid.NewGuid():N}", HttpMethod.Put, content)).GetProperty("event_id").GetString()!;
        await SendAsync(new { msgtype = "m.text", body = "hello" });

        var bob = await server.LoginClientAsync(bobName);
        var room = bob.Rooms.Single();
        await Assert.That(room.NotificationCount).IsEqualTo(1);
        await Assert.That(room.MentionCount).IsEqualTo(0);
        await Assert.That(room.HasUnread).IsTrue();

        await SendAsync(new { msgtype = "m.text", body = "look at this" });
        await SendAsync(new Dictionary<string, object>
        {
            ["msgtype"] = "m.text",
            ["body"] = "bob, look at this",
            ["m.mentions"] = new { user_ids = new[] { bobId } },
        });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Change == RoomChange.Unread && room.MentionCount == 1, server.CancellationToken);
        await Assert.That(room.NotificationCount).IsEqualTo(3);

        await room.MarkAsReadAsync(server.CancellationToken);
        await Assert.That(room.NotificationCount).IsEqualTo(0);
        await Assert.That(room.HasUnread).IsFalse();

        // The server counts from the new receipt.
        var oneMore = await SendAsync(new { msgtype = "m.text", body = "one more" });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Change == RoomChange.Unread && room.NotificationCount > 0, server.CancellationToken);
        await Assert.That(room.NotificationCount).IsEqualTo(1);
        await Assert.That(room.MentionCount).IsEqualTo(0);
        await Assert.That(room.HasUnread).IsTrue();

        // Bob reads on another device.
        await LocalHomeserver.RequestAsync(bobRaw, $"{roomPath}/receipt/m.read/{Uri.EscapeDataString(oneMore)}", HttpMethod.Post, new { });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Change == RoomChange.Unread && !room.HasUnread, server.CancellationToken);
        await Assert.That(room.NotificationCount).IsEqualTo(0);

        // A private receipt from another device counts as well.
        var privately = await SendAsync(new { msgtype = "m.text", body = "read me quietly" });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Change == RoomChange.Unread && room.HasUnread, server.CancellationToken);
        await LocalHomeserver.RequestAsync(bobRaw, $"{roomPath}/receipt/m.read.private/{Uri.EscapeDataString(privately)}", HttpMethod.Post, new { });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Change == RoomChange.Unread && !room.HasUnread, server.CancellationToken);
        await Assert.That(room.NotificationCount).IsEqualTo(0);
    }

    [Test, MatrixDataSource]
    public async Task Typing_ComesThrough_UnlessLeftOut(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var botName = await server.RegisterUserAsync("carol");
        var alice = await server.LoginAsync(aliceName);
        var aliceId = $"@{aliceName}:localhost";

        var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", invite = new[] { $"@{bobName}:localhost", $"@{botName}:localhost" } });
        var roomPath = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(created.GetProperty("room_id").GetString()!)}";
        foreach (var name in new[] { bobName, botName })
            await LocalHomeserver.RequestAsync(await server.LoginAsync(name), $"{roomPath}/join", HttpMethod.Post, new { });

        var bob = await server.LoginClientAsync(bobName);
        var aliceClient = await server.LoginClientAsync(aliceName);
        var bot = await server.LoginClientAsync(botName, null, deviceId: $"RSMATRIX-{Guid.NewGuid():N}",
            optionalUpdates: OptionalUpdates.None);

        await LocalHomeserver.RequestAsync(alice, $"{roomPath}/typing/{Uri.EscapeDataString(aliceId)}", HttpMethod.Put,
            new { typing = true, timeout = 30000 });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Change == RoomChange.Typing && c.Room.TypingUsers.Any(), server.CancellationToken);
        await Assert.That(bob.Rooms.Single().TypingUsers.Single().User.UserId.Full).IsEqualTo(aliceId);

        // Both get the message while Alice still types; only Bob knows about the typing.
        var sent = await LocalHomeserver.RequestAsync(alice, $"{roomPath}/send/m.room.message/{Guid.NewGuid():N}", HttpMethod.Put,
            new { msgtype = "m.text", body = "hi" });
        var sentId = sent.GetProperty("event_id").GetString()!;
        await ReceiveAsync(bob, sentId, server.CancellationToken);
        await ReceiveAsync(bot, sentId, server.CancellationToken);
        await Assert.That(bob.Rooms.Single().TypingUsers.Count).IsEqualTo(1);
        await Assert.That(bot.Rooms.Single().TypingUsers).IsEmpty();

        // Bob types and stops, Alice's client sees both.
        var bobRoom = bob.Rooms.Single();
        await bobRoom.SetTypingAsync(true, server.CancellationToken);
        await ReceiveUpdateAsync<RoomChanged>(aliceClient,
            c => c.Change == RoomChange.Typing && c.Room.TypingUsers.Any(u => u.User.UserId.Full == $"@{bobName}:localhost"), server.CancellationToken);
        await bobRoom.SetTypingAsync(false, server.CancellationToken);
        await ReceiveUpdateAsync<RoomChanged>(aliceClient,
            c => c.Change == RoomChange.Typing && c.Room.TypingUsers.All(u => u.User.UserId.Full != $"@{bobName}:localhost"), server.CancellationToken);
    }

    [Test, MatrixDataSource]
    public async Task Threads_ListUnreadCountsAndThreadedReceipts(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var ct = server.CancellationToken;
        var alice = await server.LoginClientAsync(await server.RegisterUserAsync("alice"));
        var bob = await server.LoginClientAsync(await server.RegisterUserAsync("bob"));

        var aliceRoom = await alice.CreateRoomAsync("Thread Room", joinRule: JoinRule.Public, cancellationToken: ct);
        var bobRoom = await bob.JoinRoomAsync(aliceRoom.RoomId.Full, ct);

        var rootId = await aliceRoom.SendMessageAsync("Thread root", cancellationToken: ct);
        await ReceiveAsync(bob, rootId, ct);
        await bobRoom.MarkAsReadAsync(ct);

        var replyId = await aliceRoom.SendMessageAsync("Reply one", threadRootId: rootId, cancellationToken: ct);
        await ReceiveUpdateAsync<RoomChanged>(bob,
            c => c.Change == RoomChange.Unread && bobRoom.GetThreadUnreadCount(rootId).NotificationCount > 0, ct);
        await Assert.That(bobRoom.GetThreadUnreadCount(rootId).NotificationCount).IsEqualTo(1);
        await Assert.That(bobRoom.NotificationCount).IsEqualTo(1);

        var threads = await bobRoom.GetThreadsAsync(cancellationToken: ct);
        await Assert.That(threads.Threads.Single().Id).IsEqualTo(rootId);
        await Assert.That(threads.Threads.Single().Thread?.ReplyCount).IsEqualTo(1);

        await bobRoom.MarkThreadAsReadAsync(rootId, ct);
        await Assert.That(bobRoom.GetThreadUnreadCount(rootId)).IsEqualTo(UnreadCount.Zero);
        await Assert.That(bobRoom.NotificationCount).IsEqualTo(0);

        await ReceiveUpdateAsync<RoomChanged>(alice,
            c => c.Change == RoomChange.Receipts && aliceRoom.GetThreadReadReceipts(rootId).Any(r => r.MessageId == replyId), ct);
    }

    [Test, MatrixDataSource]
    public async Task Threads_MainReadPreservesUnreadThreads_PagingParticipatedAndResume(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var ct = server.CancellationToken;
        var bobStore = Path.Combine(server.StoreRoot, "bob");
        var alice = await server.LoginClientAsync(await server.RegisterUserAsync("alice"));
        var bobUser = await server.RegisterUserAsync("bob");
        var bob = await server.LoginClientAsync(bobUser, bobStore);

        var aliceRoom = await alice.CreateRoomAsync("Multi Thread Room", joinRule: JoinRule.Public, cancellationToken: ct);
        var bobRoom = await bob.JoinRoomAsync(aliceRoom.RoomId.Full, ct);

        var root1 = await aliceRoom.SendMessageAsync("Root one", cancellationToken: ct);
        var root2 = await aliceRoom.SendMessageAsync("Root two", cancellationToken: ct);
        await ReceiveAsync(bob, root2, ct);
        await bobRoom.MarkAsReadAsync(ct);

        await aliceRoom.SendMessageAsync("Reply in one", threadRootId: root1, cancellationToken: ct);
        var reply2Id = await aliceRoom.SendMessageAsync("Reply in two", threadRootId: root2, cancellationToken: ct);
        var mainAfter = await aliceRoom.SendMessageAsync("Main message after threads", cancellationToken: ct);
        await ReceiveUpdateAsync<RoomChanged>(bob,
            c => c.Change == RoomChange.Unread && bobRoom.NotificationCount == 3
                && bobRoom.GetThreadUnreadCount(root1).NotificationCount == 1
                && bobRoom.GetThreadUnreadCount(root2).NotificationCount == 1, ct);

        // Marking the main timeline read must leave both unread threads unread (and Alice sees Bob's main receipt).
        await bobRoom.MarkAsReadAsync(ct);
        await Assert.That(bobRoom.GetThreadUnreadCount(root1).NotificationCount).IsEqualTo(1);
        await Assert.That(bobRoom.GetThreadUnreadCount(root2).NotificationCount).IsEqualTo(1);
        await Assert.That(bobRoom.NotificationCount).IsEqualTo(2);
        await ReceiveUpdateAsync<RoomChanged>(alice,
            c => c.Change == RoomChange.Receipts && aliceRoom.ReadReceipts.Any(r => r.MessageId == mainAfter), ct);

        // A resumed session using the current-state sync filter still gets the server's thread unread counts.
        await bob.DisposeAsync();
        var bobResumed = await server.ResumeClientAsync(bobUser, bobStore);
        var resumedRoom = bobResumed.Rooms.Single(r => r.RoomId.Equals(aliceRoom.RoomId));
        await Assert.That(resumedRoom.GetThreadUnreadCount(root1).NotificationCount).IsEqualTo(1);
        await Assert.That(resumedRoom.GetThreadUnreadCount(root2).NotificationCount).IsEqualTo(1);
        await Assert.That(resumedRoom.NotificationCount).IsEqualTo(2);

        // Bob participates only in root1.
        await resumedRoom.SendMessageAsync("Bob joins thread one", threadRootId: root1, cancellationToken: ct);
        var participated = await resumedRoom.GetThreadsAsync(participatedOnly: true, cancellationToken: ct);
        await Assert.That(participated.Threads.Single().Id).IsEqualTo(root1);
        await Assert.That(participated.Threads.Single().Thread?.CurrentUserParticipated).IsTrue();

        // Paging through all threads one at a time returns both roots.
        var page1 = await resumedRoom.GetThreadsAsync(participatedOnly: false, limit: 1, cancellationToken: ct);
        await Assert.That(page1.Threads.Count).IsEqualTo(1);
        await Assert.That(page1.HasMore).IsTrue();
        var page2 = await page1.GetNextAsync(ct);
        await Assert.That(page2.Threads.Count).IsEqualTo(1);
        var listedIds = page1.Threads.Concat(page2.Threads).Select(m => m.Id).ToHashSet();
        await Assert.That(listedIds).Contains(root1);
        await Assert.That(listedIds).Contains(root2);

        // Marking a thread reply read clears that thread's unread count without clobbering Alice's main-timeline receipt.
        var replies = await resumedRoom.GetThreadMessagesAsync(root2, limit: 10, cancellationToken: ct);
        var reply2 = replies.Single(m => m.Id == reply2Id);
        await reply2.MarkAsReadAsync(ct);
        await Assert.That(resumedRoom.GetThreadUnreadCount(root2)).IsEqualTo(UnreadCount.Zero);
        await Assert.That(resumedRoom.GetThreadUnreadCount(root1).NotificationCount).IsEqualTo(1);

        await ReceiveUpdateAsync<RoomChanged>(alice,
            c => c.Change == RoomChange.Receipts && aliceRoom.GetThreadReadReceipts(root2).Any(r => r.MessageId == reply2Id), ct);
        await Assert.That(aliceRoom.ReadReceipts.Any(r => r.MessageId == mainAfter)).IsTrue();
    }

    [Test, MatrixDataSource]
    public async Task Threads_EncryptedRoom_ListsAndDecryptsThreads(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var ct = server.CancellationToken;
        var alice = await server.LoginClientAsync(await server.RegisterUserAsync("alice"), Path.Combine(server.StoreRoot, "alice"));
        var bob = await server.LoginClientAsync(await server.RegisterUserAsync("bob"), Path.Combine(server.StoreRoot, "bob"));

        var aliceRoom = await alice.CreateRoomAsync("Secret Threads", invite: [bob.CurrentUser.UserId], encrypted: true, cancellationToken: ct);
        await AcceptInviteAsync(bob, aliceRoom.RoomId.Full, ct);
        var bobRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(aliceRoom.RoomId) && c.Room.IsJoined, ct)).Room;
        await ReceiveUpdateAsync<RoomChanged>(alice,
            c => c.Room.RoomId.Equals(aliceRoom.RoomId) && aliceRoom.Users.TryGetValue(bob.CurrentUser.UserId, out var u) && u.Membership == Membership.Join, ct);

        var rootId = await aliceRoom.SendMessageAsync("Encrypted root", cancellationToken: ct);
        var replyId = await aliceRoom.SendMessageAsync("Encrypted reply", threadRootId: rootId, cancellationToken: ct);
        await ReceiveAsync(bob, replyId, ct);

        var threads = await bobRoom.GetThreadsAsync(cancellationToken: ct);
        var root = threads.Threads.Single();
        await Assert.That(root.Id).IsEqualTo(rootId);
        await Assert.That(root.Body).IsEqualTo("Encrypted root");
        await Assert.That(root.IsEncrypted).IsTrue();
        await Assert.That(root.Thread?.ReplyCount).IsEqualTo(1);
        await Assert.That(root.Thread?.LatestReply?.Body).IsEqualTo("Encrypted reply");
    }
}
