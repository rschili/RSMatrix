using RSMatrix.Http;
using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class SessionTests
{
    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), $"rsmatrix-it-session-{Guid.NewGuid():N}");

    [Test]
    public async Task Restart_ResumesSession_AndDeliversMessagesSentWhileOffline()
    {
        await using var server = new LocalHomeserver();
        var store = NewDirectory();
        try
        {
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
            await Assert.That(received.Room.Users.ContainsKey("@bob:localhost")).IsTrue();
            await Assert.That(restarted.HttpClientParameters.BearerToken).IsEqualTo(tokenBefore);
        }
        finally
        {
            DeleteDirectory(store);
        }
    }

    [Test]
    public async Task Restart_WithRejectedSyncToken_ContinuesFromTheCurrentState()
    {
        await using var server = new LocalHomeserver();
        var store = NewDirectory();
        try
        {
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
        finally
        {
            DeleteDirectory(store);
        }
    }

    [Test]
    public async Task Restart_KeepsTheNameOfAnUnnamedRoom()
    {
        await using var server = new LocalHomeserver();
        var store = NewDirectory();
        try
        {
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
        finally
        {
            DeleteDirectory(store);
        }
    }

    [Test]
    public async Task Restart_KeepsReadReceiptsFromBefore()
    {
        await using var server = new LocalHomeserver();
        var store = NewDirectory();
        try
        {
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
        finally
        {
            DeleteDirectory(store);
        }
    }

    [Test]
    public async Task Logout_EndsSessionOnServer_AndDeletesStore()
    {
        await using var server = new LocalHomeserver();
        var store = NewDirectory();
        try
        {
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
        finally
        {
            DeleteDirectory(store);
        }
    }

    private static SessionData ReadSession(string store) => SessionStore.Read(store, "@alice:localhost")!;

    private static async Task<string> SendTextAsync(HttpClientParameters sender, string roomPath, string body)
    {
        var sent = await LocalHomeserver.RequestAsync(sender, $"{roomPath}/send/m.room.message/{Guid.NewGuid():N}",
            HttpMethod.Put, new { msgtype = "m.text", body });
        return sent.GetProperty("event_id").GetString()!;
    }

    private static void DeleteDirectory(string directory)
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }
}
