using RSMatrix.Http;
using RSMatrix.Models;
using TUnit.Assertions.Enums;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class SessionTests
{
    [Test, MatrixDataSource]
    public async Task Restart_ResumesSession_AndDeliversMessagesSentWhileOffline(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var ct = server.CancellationToken;
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var first = await server.LoginClientAsync(aliceName, server.StoreRoot, crossSign: false);
        var bob = await server.LoginClientAsync(bobName, server.StoreRoot, crossSign: false);
        var aliceId = first.CurrentUser.UserId;

        var quiet = await first.CreateRoomAsync("Initial", cancellationToken: ct);
        await quiet.SetNameAsync("Renamed", ct);
        var active = await bob.CreateRoomAsync("Active", invite: [aliceId], cancellationToken: ct);
        await AcceptInviteAsync(first, active.RoomId.Full, ct);
        var older = await active.SendMessageAsync("Before restart", cancellationToken: ct);
        await ReceiveAsync(first, older, ct);
        await first.DisposeAsync();
        var tokenBefore = SessionStore.Read(server.StoreRoot, aliceId.Full)!.AccessToken;

        var a = await active.SendMessageAsync("A", cancellationToken: ct);
        var b = await active.SendMessageAsync("B", cancellationToken: ct);
        var c = await active.SendMessageAsync("C", cancellationToken: ct);

        var restarted = await server.ResumeClientAsync(aliceName, server.StoreRoot, crossSign: false);
        await Assert.That(restarted.HttpClientParameters.BearerToken).IsEqualTo(tokenBefore);
        var restored = restarted.Rooms.Single(r => r.RoomId.Equals(quiet.RoomId));
        await Assert.That(restored.Name).IsEqualTo("Renamed");
        var room = restarted.Rooms.Single(r => r.RoomId.Equals(active.RoomId));
        await Assert.That(room.Users.ContainsKey(bob.CurrentUser.UserId)).IsTrue();
        var history = await room.GetMessagesAsync(limit: 10, cancellationToken: ct);
        await Assert.That(history.Select(m => m.Id)).IsEquivalentTo([older, a, b, c], CollectionOrdering.Matching);

        // Resume waits for the catch-up sync. Drain the completed channel to catch trailing duplicates too.
        await restarted.DisposeAsync();
        List<Message> delivered = [];
        await foreach (var update in restarted.Updates.ReadAllAsync(ct))
            if (update.Value is NewMessage { Message: var message } && message.Room == room)
                delivered.Add(message);
        await Assert.That(delivered.Select(m => m.Id)).IsEquivalentTo([a, b, c], CollectionOrdering.Matching);
        await Assert.That(delivered.Select(m => m.Body)).IsEquivalentTo(["A", "B", "C"], CollectionOrdering.Matching);
    }

    [Test, MatrixDataSource]
    public async Task Restart_WithRejectedSyncToken_ContinuesFromTheCurrentState(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var store = server.StoreRoot;
        var aliceName = await server.RegisterUserAsync("alice");
        var first = await server.LoginClientAsync(aliceName, store, crossSign: false);
        await first.DisposeAsync();

        using (var session = SessionStore.Open(store, first.CurrentUser.UserId.Full))
        {
            var stored = session.Session!;
            session.Save(new SessionData
            {
                UserId = stored.UserId,
                DeviceId = stored.DeviceId,
                Homeserver = stored.Homeserver,
                AccessToken = stored.AccessToken,
                SyncToken = "m1234~5.6",
            });
        }

        var restarted = await server.ResumeClientAsync(aliceName, store, crossSign: false);
        await restarted.DisposeAsync();
        var syncToken = SessionStore.Read(store, first.CurrentUser.UserId.Full)!.SyncToken;
        await Assert.That(syncToken).IsNotNull();
        await Assert.That(syncToken).IsNotEqualTo("m1234~5.6");
    }

    [Test, MatrixDataSource]
    public async Task Restart_NamesAnUnnamedRoomFromAvailableMembers(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var store = server.StoreRoot;
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginAsync(aliceName, displayName: "Alice");
        var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", invite = new[] { $"@{bobName}:localhost" } });
        var roomId = created.GetProperty("room_id").GetString()!;
        var bobRaw = await server.LoginAsync(bobName);
        await LocalHomeserver.RequestAsync(bobRaw, $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId)}/join", HttpMethod.Post, new { });

        var first = await server.LoginClientAsync(bobName, store, crossSign: false);
        await Assert.That(first.Rooms.Single().DisplayName).IsEqualTo("Alice");
        await first.DisposeAsync();

        var restarted = await server.ResumeClientAsync(bobName, store, crossSign: false);
        var room = restarted.Rooms.Single();
        await Assert.That(room.JoinedMemberCount).IsEqualTo(2);
        var aliceId = UserId.Parse($"@{aliceName}:localhost");
        if (!room.Users.ContainsKey(aliceId))
        {
            await Assert.That(room.DisplayName).IsEqualTo(aliceId.Full);
            await room.GetMembersAsync(server.CancellationToken);
        }
        await Assert.That(room.DisplayName).IsEqualTo("Alice");
    }

    [Test, MatrixDataSource]
    public async Task Restart_KeepsReadReceiptsFromBefore(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var store = server.StoreRoot;
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginAsync(aliceName);
        var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", invite = new[] { $"@{bobName}:localhost" } });
        var roomPath = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(created.GetProperty("room_id").GetString()!)}";
        var bob = await server.LoginAsync(bobName);
        await LocalHomeserver.RequestAsync(bob, $"{roomPath}/join", HttpMethod.Post, new { });
        var messageId = await SendTextAsync(alice, roomPath, "read me");
        await LocalHomeserver.RequestAsync(bob, $"{roomPath}/receipt/m.read/{Uri.EscapeDataString(messageId)}", HttpMethod.Post, new { });

        // The receipt comes before the stored position, so the sync from that position doesn't bring it.
        var first = await server.LoginClientAsync(aliceName, store, crossSign: false);
        await first.DisposeAsync();

        var restarted = await server.ResumeClientAsync(aliceName, store, crossSign: false);
        var receipt = restarted.Rooms.Single().ReadReceipts.Single();
        await Assert.That(receipt.User.User.UserId.Full).IsEqualTo($"@{bobName}:localhost");
        await Assert.That(receipt.MessageId).IsEqualTo(messageId);
    }

    [Test, MatrixDataSource]
    public async Task Logout_EndsSessionOnServer_AndDeletesStore(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var store = server.StoreRoot;
        var bob = await server.LoginAsync(await server.RegisterUserAsync("bob"));
        var client = await server.LoginClientAsync(await server.RegisterUserAsync("alice"), store, crossSign: false);
        var aliceId = client.CurrentUser.UserId.Full;
        var token = SessionStore.Read(store, aliceId)!.AccessToken;

        await client.LogoutAsync();

        await client.Updates.Completion.WaitAsync(server.CancellationToken);
        await Assert.That(SessionStore.Read(store, aliceId)).IsNull();
        var error = await Assert.ThrowsAsync<MatrixResponseException>(() =>
            LocalHomeserver.RequestAsync(bob with { BearerToken = token }, "/_matrix/client/v3/account/whoami", HttpMethod.Get));
        await Assert.That(error!.ErrorCode).IsEqualTo("M_UNKNOWN_TOKEN");
    }

    [Test, MatrixDataSource]
    public async Task Register_CreatesAccount_PersistsSession_AndMapsErrors(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var baseUrl = server.BaseUri.AbsoluteUri;
        var store = server.StoreRoot;
        var ct = server.CancellationToken;

        var auth = await MatrixClient.GetAuthOptionsAsync(baseUrl, cancellationToken: ct);
        await Assert.That(auth.SupportsPasswordLogin).IsTrue();
        await Assert.That(auth.PasswordAccountCreation).IsNotNull();
        await Assert.That(auth.PasswordAccountCreation!.RequiresToken).IsEqualTo(server.RegistrationToken != null);

        var taken = await server.RegisterUserAsync("taken");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            MatrixClient.CreateAccountAsync(baseUrl, taken, LocalHomeserver.Password, server.RegistrationToken, cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            MatrixClient.CreateAccountAsync(baseUrl, "bad user!", LocalHomeserver.Password, server.RegistrationToken, cancellationToken: ct));

        var username = $"regtest_{Guid.NewGuid():N}"[..16];
        var expectedUserId = $"@{username}:localhost";
        await using (var registered = await MatrixClient.CreateAccountAsync(
            baseUrl, username, LocalHomeserver.Password, server.RegistrationToken,
            deviceDisplayName: "RSMatrix Register Test", storeDirectory: store, cancellationToken: ct))
        {
            await Assert.That(registered.ManagesAccountInBrowser).IsFalse();
            await Assert.That(registered.CurrentUser.UserId.Full).IsEqualTo(expectedUserId);

            var devices = await registered.GetDevicesAsync(ct);
            await Assert.That(devices.Single(d => d.IsCurrent).DisplayName).IsEqualTo("RSMatrix Register Test");
        }

        var saved = SessionStore.Read(store, expectedUserId);
        await Assert.That(saved).IsNotNull();
        await Assert.That(saved!.OAuth).IsNull();

        // The stored session can be resumed and logged out cleanly.
        var storedSession = MatrixClient.GetStoredSession(store, expectedUserId)!;
        await using var resumed = await MatrixClient.ResumeAsync(storedSession, cancellationToken: ct);
        await Assert.That(resumed.CurrentUser.UserId.Full).IsEqualTo(expectedUserId);
        await resumed.LogoutAsync(ct);
        await Assert.That(SessionStore.Read(store, expectedUserId)).IsNull();
    }

    private static async Task<string> SendTextAsync(HttpClientParameters sender, string roomPath, string body)
    {
        var sent = await LocalHomeserver.RequestAsync(sender, $"{roomPath}/send/m.room.message/{Guid.NewGuid():N}",
            HttpMethod.Put, new { msgtype = "m.text", body });
        return sent.GetProperty("event_id").GetString()!;
    }
}
