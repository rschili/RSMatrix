using System.Net.Http.Json;
using RSMatrix.Http;
using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class RoomDiscoveryTests
{
    [Test, MatrixDataSource]
    public async Task RoomPreview_AndKnocking_FullFlow(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var ct = server.CancellationToken;

        var alias = $"knock-{Guid.NewGuid():N}"[..16];
        var room = await alice.CreateRoomAsync("Secret Garden", topic: "Ask nicely", alias: alias, cancellationToken: ct);
        await Assert.That(room.JoinRule).IsEqualTo(JoinRule.Invite);
        await Assert.That(room.Permissions.ChangeJoinRules).IsTrue();

        await room.SetJoinRuleAsync(JoinRule.Knock, ct);
        await Assert.That(room.JoinRule).IsEqualTo(JoinRule.Knock);

        // Bob previews the room by alias. Synapse updates room_stats_state asynchronously under heavy load, so wait briefly for the name to appear.
        var preview = await PollUntilAsync(
            () => bob.GetRoomPreviewAsync($"#{alias}:localhost", ct),
            p => p.DisplayName == "Secret Garden", ct);
        await Assert.That(preview.RoomId).IsEqualTo(room.RoomId);
        await Assert.That(preview.DisplayName).IsEqualTo("Secret Garden");
        await Assert.That(preview.Topic).IsEqualTo("Ask nicely");
        await Assert.That(preview.JoinRule).IsEqualTo(JoinRule.Knock);
        await Assert.That(preview.IsEncrypted).IsFalse();
        await Assert.That(preview.MemberCount).IsEqualTo(1);

        // Bob knocks with a reason -> Alice gets JoinRequest -> Alice declines.
        var knock = await bob.KnockAsync($"#{alias}:localhost", reason: "May I enter?", cancellationToken: ct);
        await Assert.That(knock.RoomId).IsEqualTo(room.RoomId);
        await Assert.That(knock.DisplayName).IsEqualTo("Secret Garden");
        await Assert.That(bob.KnockedRooms.Select(k => k.RoomId)).Contains(room.RoomId);

        var firstRequest = await ReceiveRequestAsync<JoinRequest>(alice, r => r.Room.RoomId.Equals(room.RoomId), ct);
        await Assert.That(firstRequest.From.User.UserId.Full).IsEqualTo($"@{bobName}:localhost");
        await Assert.That(firstRequest.Reason).IsEqualTo("May I enter?");

        await firstRequest.DeclineAsync("Try again later", ct);
        await ReceiveUpdateAsync<KnockedRoomsChanged>(bob, _ => !bob.KnockedRooms.Any(k => k.RoomId.Equals(room.RoomId)), ct);
        await Assert.That(bob.KnockedRooms).IsEmpty();

        // Bob knocks again and withdraws it himself.
        var knock2 = await bob.KnockAsync(room.RoomId.Full, reason: "Second try", cancellationToken: ct);
        await ReceiveRequestAsync<JoinRequest>(alice, r => r.Room.RoomId.Equals(room.RoomId), ct);
        await knock2.WithdrawAsync(ct);
        await Assert.That(bob.KnockedRooms).IsEmpty();

        // Bob knocks a third time; Alice accepts -> Bob gets invite and joins.
        await bob.KnockAsync(room.RoomId.Full, reason: "Third time's the charm", cancellationToken: ct);
        var thirdRequest = await ReceiveRequestAsync<JoinRequest>(alice, r => r.Room.RoomId.Equals(room.RoomId), ct);
        await thirdRequest.AcceptAsync(ct);

        await AcceptInviteAsync(bob, room.RoomId.Full, ct);
        var joined = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId) && c.Room.IsJoined, ct)).Room;
        await Assert.That(joined.DisplayName).IsEqualTo("Secret Garden");
        await Assert.That(bob.KnockedRooms).IsEmpty();
    }

    [Test, MatrixDataSource]
    public async Task PendingKnock_DeliveredOnFreshLogin(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var ct = server.CancellationToken;

        var room = await alice.CreateRoomAsync("Offline Knock Room", cancellationToken: ct);
        await room.SetJoinRuleAsync(JoinRule.Knock, ct);
        await bob.KnockAsync(room.RoomId.Full, reason: "Hello while you were away", cancellationToken: ct);
        await ReceiveRequestAsync<JoinRequest>(alice, r => r.Room.RoomId.Equals(room.RoomId), ct);

        // Fresh login for Alice sees the pending knock immediately via the first sync.
        var aliceAgain = await server.LoginClientAsync(aliceName);
        var pending = await ReceiveRequestAsync<JoinRequest>(aliceAgain, r => r.Room.RoomId.Equals(room.RoomId), ct);
        await Assert.That(pending.From.User.UserId.Full).IsEqualTo($"@{bobName}:localhost");
        await Assert.That(pending.Reason).IsEqualTo("Hello while you were away");

        // Fresh login for Bob sees the pending knock in KnockedRooms.
        var bobAgain = await server.LoginClientAsync(bobName);
        await Assert.That(bobAgain.KnockedRooms.Single().RoomId).IsEqualTo(room.RoomId);
    }

    [Test, MatrixDataSource]
    public async Task PublicRoomDirectory_QueriesRoomsAndSpaces(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var aliceParams = await server.LoginAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var ct = server.CancellationToken;

        var tag = $"dir{Guid.NewGuid():N}"[..12];
        var created = await HttpClientHelper.SendAsync<RoomIdResponse>(aliceParams, "/_matrix/client/v3/createRoom",
            HttpMethod.Post, JsonContent.Create(new
            {
                name = $"Lobby {tag}",
                topic = "Public lobby",
                preset = "public_chat",
                visibility = "public",
                room_alias_name = tag,
            }), cancellationToken: ct);
        RoomId.TryParse(created.RoomId, out var roomId);

        var visibility = await HttpClientHelper.SendAsync<System.Text.Json.JsonElement>(aliceParams,
            $"/_matrix/client/v3/directory/list/room/{Uri.EscapeDataString(created.RoomId)}", cancellationToken: ct);
        var isPublished = visibility.TryGetProperty("visibility", out var vis) && vis.GetString() == "public";

        var roomsPage = isPublished
            ? await PollUntilAsync(
                () => bob.BrowseRoomDirectoryAsync(searchTerm: tag, kind: RoomDirectoryKind.Rooms, cancellationToken: ct),
                page => page.Rooms.Any(r => r.RoomId.Equals(roomId) && r.DisplayName == $"Lobby {tag}"), ct)
            : await bob.BrowseRoomDirectoryAsync(searchTerm: tag, kind: RoomDirectoryKind.Rooms, cancellationToken: ct);
        var spacesPage = await bob.BrowseRoomDirectoryAsync(searchTerm: tag, kind: RoomDirectoryKind.Spaces, cancellationToken: ct);
        await Assert.That(spacesPage.Rooms.Any(r => r.RoomId.Equals(roomId))).IsFalse();
        if (isPublished)
            await Assert.That(roomsPage.Rooms.Any(r => r.RoomId.Equals(roomId) && r.DisplayName == $"Lobby {tag}")).IsTrue();
    }

    private static async Task<T> PollUntilAsync<T>(Func<Task<T>> fetch, Func<T, bool> ready, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        T last;
        while (true)
        {
            last = await fetch();
            if (ready(last) || DateTimeOffset.UtcNow >= deadline)
                return last;
            await Task.Delay(100, cancellationToken);
        }
    }

    private static async Task<T> ReceiveRequestAsync<T>(MatrixClient client, Func<T, bool> match, CancellationToken cancellationToken)
        where T : class
    {
        var request = await ReceiveUpdateAsync<Request>(client, r => r.Value is T typed && match(typed), cancellationToken);
        return (T)request.Value!;
    }
}
