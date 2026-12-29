using RSMatrix.Models;
using TUnit.Assertions.Enums;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class MessageTests
{
    [Test, MatrixDataSource]
    public async Task PlainRoom_ThreadEditReactionsAndDeletion_ComeLive_AndFromHistory(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var token = server.CancellationToken;
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        UserId.TryParse($"@{bobName}:localhost", out var bobId);

        var room = await alice.CreateRoomAsync("Book club", invite: [bobId!], cancellationToken: token);
        await AcceptInviteAsync(bob, room.RoomId.Full, token);
        var rootId = await room.SendMessageAsync("Chapter one");
        var bobRoom = (await ReceiveAsync(bob, rootId, token)).Room;

        var threadReplyId = await bobRoom.SendMessageAsync("Loved the ending", threadRootId: rootId);
        var threadChanged = await ReceiveUpdateAsync<MessageChanged>(alice,
            u => u.Reference.Id == rootId && u.Change == MessageChange.Thread, token);
        await Assert.That(threadChanged.Message!.Thread!.ReplyCount).IsEqualTo(1);
        await Assert.That(threadChanged.Message.Thread.LatestReply!.Id).IsEqualTo(threadReplyId);
        await Assert.That(threadChanged.Message.Thread.LatestReply.ThreadRoot?.Id).IsEqualTo(rootId);

        await threadChanged.Message.EditAsync("Chapter one and two");
        var edited = await ReceiveUpdateAsync<MessageChanged>(bob, u => u.Reference.Id == rootId && u.Change == MessageChange.Edited, token);
        await Assert.That(edited.Message!.Body).IsEqualTo("Chapter one and two");
        await Assert.That(edited.Message.EditedAt).IsNotNull();

        // Removing a reaction needs the message with our reaction on it, so Bob waits for both to come back.
        await edited.Message.SendReactionAsync("👍");
        await edited.Message.SendReactionAsync("🎉");
        bool HasReactions(MessageChanged u, params string[] keys) => u.Reference.Id == rootId && u.Change == MessageChange.Reactions
            && u.Message!.Reactions.Select(r => r.Key).SequenceEqual(keys);
        var bothOnBob = await ReceiveUpdateAsync<MessageChanged>(bob, u => HasReactions(u, "👍", "🎉"), token);
        await ReceiveUpdateAsync<MessageChanged>(alice, u => HasReactions(u, "👍", "🎉"), token);
        await bothOnBob.Message!.RemoveReactionAsync("🎉");
        await ReceiveUpdateAsync<MessageChanged>(alice, u => HasReactions(u, "👍"), token);

        var deletedId = await room.SendMessageAsync("Spoiler: the butler did it");
        await ReceiveAsync(bob, deletedId, token);
        await (await room.GetMessageAsync(deletedId, token))!.RedactAsync("Spoilers");
        var deleted = await ReceiveUpdateAsync<MessageChanged>(bob, u => u.Reference.Id == deletedId && u.Change == MessageChange.Deleted, token);
        await Assert.That(deleted.Message!.IsDeleted).IsTrue();
        await Assert.That(deleted.Message.Body).IsEmpty();

        // Enough newer messages that a new login's first sync doesn't reach back to the ones above.
        List<string> fillerIds = [];
        for (var i = 0; i < 15; i++)
            fillerIds.Add(await room.SendMessageAsync($"Filler {i}"));
        var newLogin = await server.LoginClientAsync(bobName);
        var newRoom = newLogin.Rooms.Single(r => r.RoomId.Equals(room.RoomId));

        // Loaded on its own, the message comes with the edit and thread summary the server bundles with it.
        var loaded = await newRoom.GetMessageAsync(rootId, token);
        await Assert.That(loaded!.Body).IsEqualTo("Chapter one and two");
        await Assert.That(loaded.EditedAt).IsNotNull();
        await Assert.That(loaded.Thread!.ReplyCount).IsEqualTo(1);
        await Assert.That(loaded.Thread.LatestReply!.Id).IsEqualTo(threadReplyId);
        var reactions = await loaded.GetReactionsAsync(token);
        await Assert.That(reactions.Select(r => r.Key)).IsEquivalentTo(["👍"]);
        await Assert.That(reactions.Single().Users.Single().User.UserId).IsEqualTo(bobId!);
        var thread = await newRoom.GetThreadMessagesAsync(rootId, limit: 10, cancellationToken: token);
        await Assert.That(thread.Select(m => m.Body)).IsEquivalentTo(["Loved the ending"]);

        // Reading back from the newest message crosses into what the first sync left out.
        var history = await newRoom.GetMessagesAsync(limit: 50, cancellationToken: token);
        await Assert.That(history.Select(m => m.Id)).IsEquivalentTo([rootId, threadReplyId, deletedId, .. fillerIds], CollectionOrdering.Matching);
        var root = history[0];
        await Assert.That(root.Body).IsEqualTo("Chapter one and two");
        await Assert.That(root.HasAllReactions).IsTrue();
        await Assert.That(root.Reactions.Select(r => r.Key)).IsEquivalentTo(["👍"]);
        await Assert.That(root.Thread!.ReplyCount).IsEqualTo(1);
        await Assert.That(history[1].ThreadRoot?.Id).IsEqualTo(rootId);
        await Assert.That(history[2].IsDeleted).IsTrue();
        await Assert.That(history[2].Body).IsEmpty();
    }

    [Test, MatrixDataSource]
    public async Task JoiningAfterModeration_LoadsHistoryWithoutReportingRedactedEvents(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var ct = server.CancellationToken;
        var alice = await server.LoginClientAsync(await server.RegisterUserAsync("alice"));
        var bob = await server.LoginClientAsync(await server.RegisterUserAsync("bob"));
        var carol = await server.LoginClientAsync(await server.RegisterUserAsync("carol"));
        var alias = $"public-{Guid.NewGuid():N}";
        var room = await alice.CreateRoomAsync("Public discussion", alias: alias, joinRule: JoinRule.Public, cancellationToken: ct);
        var address = $"#{alias}:localhost";
        var bobRoom = await bob.JoinRoomAsync(address, ct);
        var first = await room.SendMessageAsync("Before");
        var message = await ReceiveAsync(bob, first, ct);
        await message.SendReactionAsync("👍", ct);
        var reacted = await ReceiveUpdateAsync<MessageChanged>(bob, u => u.Reference.Id == first && u.Change == MessageChange.Reactions, ct);
        await reacted.Message!.RemoveReactionAsync("👍", ct);
        var removed = await bobRoom.SendMessageAsync("Spam");
        await (await ReceiveAsync(alice, removed, ct)).RedactAsync("Moderation");
        var last = await room.SendMessageAsync("After");

        var preview = await carol.GetRoomPreviewAsync(address, ct);
        await Assert.That(preview.JoinRule).IsEqualTo(JoinRule.Public);
        var joined = await carol.JoinRoomAsync(address, ct);
        var history = await joined.GetMessagesAsync(50, cancellationToken: ct);
        await Assert.That(history.Select(m => m.Id)).IsEquivalentTo([first, removed, last], CollectionOrdering.Matching);
        await Assert.That(history[0].Reactions).IsEmpty();
        await Assert.That(history[1].IsDeleted).IsTrue();
        await Assert.That(ReadIssues(carol)).IsEmpty();
    }

    [Test, MatrixDataSource]
    public async Task TransactionId_ComesBack_ToTheSender_ButNotToOtherUsers(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var token = server.CancellationToken;
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var aliceElsewhere = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        UserId.TryParse($"@{bobName}:localhost", out var bobId);
        var room = await alice.CreateRoomAsync("Notes", invite: [bobId!], cancellationToken: token);
        await AcceptInviteAsync(bob, room.RoomId.Full, token);

        var eventId = await room.SendMessageAsync("Hello", transactionId: "rsmatrix-test-1", cancellationToken: token);

        await Assert.That((await ReceiveAsync(alice, eventId, token)).TransactionId).IsEqualTo("rsmatrix-test-1");
        var otherDevice = await ReceiveAsync(aliceElsewhere, eventId, token);
        await Assert.That(otherDevice.TransactionId is null or "rsmatrix-test-1").IsTrue();
        await Assert.That((await ReceiveAsync(bob, eventId, token)).TransactionId).IsNull();
    }
}
