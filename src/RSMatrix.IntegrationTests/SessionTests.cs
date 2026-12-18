using RSMatrix.Http;
using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class SessionTests
{
    [Test]
    public async Task Restart_ResumesSession_AndDeliversMessagesSentWhileOffline()
    {
        await using var server = new LocalHomeserver();
        var store = server.StoreRoot;
        // Alice is the only test user no other test connects with the client. Each connect sets
        // presence, which Synapse rate-limits per user.
        var bob = await server.LoginAsync("bob");
        // Alice is a shared test user, so the test must not give her a cross-signing identity.
        // The server creates the device ID, and the store keeps it.
        var first = await server.LoginClientAsync("alice", store, crossSign: false);

        var created = await LocalHomeserver.RequestAsync(bob, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", invite = new[] { "@alice:localhost" } });
        var roomId = created.GetProperty("room_id").GetString()!;
        var roomPath = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId)}";
        await AcceptInviteAsync(first, roomId, server.CancellationToken);
        var online = await SendTextAsync(bob, roomPath, "before restart");
        await ReceiveAsync(first, online, server.CancellationToken);
        await first.DisposeAsync();
        var tokenBefore = ReadSession(store).AccessToken;

        var offline = await SendTextAsync(bob, roomPath, "while offline");
        // An intact store resumes the session without the password.
        var restarted = await server.ResumeClientAsync("alice", store, crossSign: false);
        var received = await ReceiveAsync(restarted, offline, server.CancellationToken);
        await Assert.That(received.Body).IsEqualTo("while offline");
        await Assert.That(received.Room.Users.ContainsKey(UserId.Parse("@bob:localhost"))).IsTrue();
        await Assert.That(restarted.HttpClientParameters.BearerToken).IsEqualTo(tokenBefore);
    }

    [Test]
    public async Task Restart_WithRejectedSyncToken_ContinuesFromTheCurrentState()
    {
        await using var server = new LocalHomeserver();
        var store = server.StoreRoot;
        var first = await server.LoginClientAsync("alice", store, crossSign: false);
        await first.DisposeAsync();

        using (var session = SessionStore.Open(store, "@alice:localhost"))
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

        var restarted = await server.ResumeClientAsync("alice", store, crossSign: false);
        await restarted.DisposeAsync();
        var syncToken = ReadSession(store).SyncToken;
        await Assert.That(syncToken).IsNotNull();
        await Assert.That(syncToken).IsNotEqualTo("m1234~5.6");
    }

    [Test]
    public async Task Restart_KeepsTheNameOfAnUnnamedRoom()
    {
        await using var server = new LocalHomeserver();
        var store = server.StoreRoot;
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginAsync(aliceName);
        var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", invite = new[] { $"@{bobName}:localhost" } });
        var roomId = created.GetProperty("room_id").GetString()!;
        var bobRaw = await server.LoginAsync(bobName);
        await LocalHomeserver.RequestAsync(bobRaw, $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId)}/join", HttpMethod.Post, new { });

        var first = await server.LoginClientAsync(bobName, store, crossSign: false);
        await Assert.That(first.Rooms.Single().DisplayName).IsEqualTo(aliceName);
        await first.DisposeAsync();

        var restarted = await server.ResumeClientAsync(bobName, store, crossSign: false);
        var room = restarted.Rooms.Single();
        await Assert.That(room.JoinedMemberCount).IsEqualTo(2);
        await Assert.That(room.DisplayName).IsEqualTo(aliceName);
    }

    [Test]
    public async Task Restart_KeepsReadReceiptsFromBefore()
    {
        await using var server = new LocalHomeserver();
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

    [Test]
    public async Task Resume_RefreshesExpiredLegacyToken_WithoutPassword()
    {
        await using var server = new LocalHomeserver();
        var store = server.StoreRoot;
        var first = await server.LoginClientAsync("alice", store, crossSign: false);
        await first.DisposeAsync();

        var stored = ReadSession(store);
        await Assert.That(stored.RefreshToken).IsNotNull();
        var originalRefreshToken = stored.RefreshToken!;

        // Simulate an expired access token while keeping the valid refresh token.
        using (var session = SessionStore.Open(store, "@alice:localhost"))
        {
            session.Save(new SessionData
            {
                UserId = stored.UserId,
                DeviceId = stored.DeviceId,
                Homeserver = stored.Homeserver,
                AccessToken = "syt_expired_test_token",
                RefreshToken = originalRefreshToken,
                SyncToken = stored.SyncToken,
                Presence = stored.Presence,
            });
        }

        // Resuming without a password must refresh via POST /_matrix/client/v3/refresh and rotate both tokens.
        var restarted = await server.ResumeClientAsync("alice", store, crossSign: false, password: null);
        await restarted.DisposeAsync();

        var refreshed = ReadSession(store);
        await Assert.That(refreshed.AccessToken).IsNotEqualTo("syt_expired_test_token");
        await Assert.That(refreshed.AccessToken).IsNotEqualTo(stored.AccessToken);
        await Assert.That(refreshed.RefreshToken).IsNotNull();
        await Assert.That(refreshed.RefreshToken).IsNotEqualTo(originalRefreshToken);
    }

    [Test]
    public async Task Logout_EndsSessionOnServer_AndDeletesStore()
    {
        await using var server = new LocalHomeserver();
        var store = server.StoreRoot;
        var bob = await server.LoginAsync("bob");
        var client = await server.LoginClientAsync("alice", store, crossSign: false);
        var token = ReadSession(store).AccessToken;

        await client.LogoutAsync();

        await client.Updates.Completion.WaitAsync(server.CancellationToken);
        await Assert.That(SessionStore.Read(store, "@alice:localhost")).IsNull();
        var error = await Assert.ThrowsAsync<MatrixResponseException>(() =>
            LocalHomeserver.RequestAsync(bob with { BearerToken = token }, "/_matrix/client/v3/account/whoami", HttpMethod.Get));
        await Assert.That(error!.ErrorCode).IsEqualTo("M_UNKNOWN_TOKEN");
    }

    [Test]
    public async Task Register_CreatesAccountOnLegacySynapse_PersistsSession_AndMapsErrors()
    {
        await using var server = new LocalHomeserver();
        var baseUrl = server.BaseUri.AbsoluteUri;
        var store = server.StoreRoot;
        var ct = server.CancellationToken;

        var auth = await MatrixClient.GetAuthOptionsAsync(baseUrl, cancellationToken: ct);
        await Assert.That(auth.SupportsPasswordLogin).IsTrue();
        await Assert.That(auth.LegacyRegistration).IsNotNull();
        await Assert.That(auth.LegacyRegistration!.RequiresToken).IsFalse();

        // Duplicate and invalid usernames map cleanly to ArgumentException from live Synapse error codes.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            MatrixClient.RegisterAsync(baseUrl, "alice", LocalHomeserver.Password, cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            MatrixClient.RegisterAsync(baseUrl, "bad user!", LocalHomeserver.Password, cancellationToken: ct));

        var username = $"regtest_{Guid.NewGuid():N}"[..16];
        var expectedUserId = $"@{username}:localhost";
        await using (var registered = await MatrixClient.RegisterAsync(
            baseUrl, username, LocalHomeserver.Password,
            deviceDisplayName: "RSMatrix Register Test", storeDirectory: store, cancellationToken: ct))
        {
            await Assert.That(registered.UsesOAuth).IsFalse();
            await Assert.That(registered.CurrentUser.UserId.Full).IsEqualTo(expectedUserId);

            var devices = await registered.GetDevicesAsync(ct);
            await Assert.That(devices.Single(d => d.IsCurrent).DisplayName).IsEqualTo("RSMatrix Register Test");
        }

        var saved = SessionStore.Read(store, expectedUserId);
        await Assert.That(saved).IsNotNull();
        await Assert.That(saved!.RefreshToken).IsNotNull();

        // The stored session can be resumed and logged out cleanly.
        var storedSession = MatrixClient.GetStoredSession(store, expectedUserId)!;
        await using var resumed = await MatrixClient.ResumeAsync(storedSession, cancellationToken: ct);
        await Assert.That(resumed.CurrentUser.UserId.Full).IsEqualTo(expectedUserId);
        await resumed.LogoutAsync(ct);
        await Assert.That(SessionStore.Read(store, expectedUserId)).IsNull();
    }

    private static SessionData ReadSession(string store) => SessionStore.Read(store, "@alice:localhost")!;

    private static async Task<string> SendTextAsync(HttpClientParameters sender, string roomPath, string body)
    {
        var sent = await LocalHomeserver.RequestAsync(sender, $"{roomPath}/send/m.room.message/{Guid.NewGuid():N}",
            HttpMethod.Put, new { msgtype = "m.text", body });
        return sent.GetProperty("event_id").GetString()!;
    }
}
