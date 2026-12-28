using System.Text.Json.Nodes;
using RSMatrix.Models;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Crypto;
using RSMatrix.Http;

namespace RSMatrix.Tests;

public class SessionResumeTests
{
    private const string User = "@bot:example.org";
    private const string Device = "BOT";

    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), $"rsmatrix-session-{Guid.NewGuid():N}");

    private static Task NoDelay(TimeSpan delay, CancellationToken token) => Task.CompletedTask;

    private static Task<MatrixClient> LoginAsync(FakeServer server, string? directory, string? deviceId = Device,
        string userId = User, CancellationToken cancellationToken = default)
        => MatrixClient.LoginWithHttpClientAsync(userId, "password", cancellationToken, deviceId, null, directory, null, NullLogger.Instance, null,
            new HttpClient(server, disposeHandler: false), NoDelay);

    private static Task<MatrixClient> ResumeAsync(FakeServer server, string directory, string? password = "password")
        => MatrixClient.ResumeWithHttpClientAsync(MatrixClient.GetStoredSession(directory, User)!, CancellationToken.None, password,
            NullLogger.Instance, null, new HttpClient(server, disposeHandler: false), NoDelay);

    /// <summary>The fake server ends the second sync with a terminal error, which also releases the store.</summary>
    private static async Task RunUntilEndAsync(Task<MatrixClient> starting)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await starting;
        await Assert.ThrowsAsync<MatrixResponseException>(() => client.Updates.Completion.WaitAsync(timeout.Token));
    }

    private static void StoreSession(string directory, string? syncToken = "stored-batch")
    {
        using var store = SessionStore.Open(directory, User);
        store.Save(new SessionData
        {
            UserId = User,
            DeviceId = Device,
            Homeserver = "https://matrix.example.org",
            AccessToken = "stored-token",
            SyncToken = syncToken,
        });
    }

    private static SessionData? ReadSession(string directory) => SessionStore.Read(directory, User);

    [Test]
    public async Task Resume_ContinuesStoredSession_WithoutLogin()
    {
        var directory = NewDirectory();
        try
        {
            var first = new FakeServer();
            await RunUntilEndAsync(LoginAsync(first, directory));
            await Assert.That(first.LoginCount).IsEqualTo(1);

            var session = MatrixClient.GetStoredSession(directory, User);
            await Assert.That(session!.UserId).IsEqualTo(UserId.Parse(User));
            await Assert.That(session.DeviceId).IsEqualTo(Device);
            await Assert.That(session.Homeserver).IsEqualTo(new Uri("https://matrix.example.org"));
            await Assert.That(session.StoreDirectory).IsEqualTo(directory);
            await Assert.That(session.ToString()).DoesNotContain("token");

            var second = new FakeServer { DeviceKeys = first.DeviceKeys };
            await RunUntilEndAsync(ResumeAsync(second, directory, password: null));
            await Assert.That(second.LoginCount).IsEqualTo(0);
            await Assert.That(second.WellKnownCount).IsEqualTo(0);
            await Assert.That(second.WhoAmICount).IsEqualTo(1);
            await Assert.That(second.Tokens.All(t => t == "token-1")).IsTrue();
            await Assert.That(first.CurrentStateQueries.Count).IsEqualTo(0);
            await Assert.That(second.CurrentStateQueries.Single()).DoesNotContain("since=");
            await Assert.That(Uri.UnescapeDataString(second.CurrentStateQueries.Single())).Contains("""
                "timeline":{"limit":1,"unread_thread_notifications":true}
                """);
            await Assert.That(second.SyncQueries[0]).Contains("since=batch-1");
            // Answers right away instead of waiting for news, so resuming doesn't hang when nothing happened offline.
            await Assert.That(second.SyncQueries[0]).DoesNotContain("timeout=");
            await Assert.That(second.SyncQueries[1]).Contains("timeout=60000");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_AppliesTimelineStateAndRedactionsInQuietRooms()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            var server = new FakeServer
            {
                CurrentStateResponse = """
                    {"next_batch":"current-state","rooms":{"join":{
                      "!renamed:example.org":{"timeline":{"events":[
                        {"type":"m.room.name","state_key":"","event_id":"$name","sender":"@alice:example.org","origin_server_ts":1,"content":{"name":"Renamed"}}
                      ]}},
                      "!encrypted:example.org":{"timeline":{"events":[
                        {"type":"m.room.encryption","state_key":"","event_id":"$encrypt","sender":"@alice:example.org","origin_server_ts":1,"content":{"algorithm":"m.megolm.v1.aes-sha2"}}
                      ]}},
                      "!redacted:example.org":{
                        "state":{"events":[{"type":"m.room.name","state_key":"","event_id":"$old","sender":"@alice:example.org","origin_server_ts":1,"content":{"name":"Old"}}]},
                        "timeline":{"events":[{"type":"m.room.redaction","event_id":"$delete","sender":"@alice:example.org","origin_server_ts":2,"content":{"redacts":"$old"}}]}
                      }
                    }}}
                    """,
                HangOnSync = 2,
            };
            await using var client = await ResumeAsync(server, directory);
            var rooms = client.Rooms.ToDictionary(room => room.RoomId.Full);
            await Assert.That(rooms["!renamed:example.org"].Name).IsEqualTo("Renamed");
            await Assert.That(rooms["!encrypted:example.org"].IsEncrypted).IsTrue();
            await Assert.That(rooms["!redacted:example.org"].Name).IsNull();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_QuietRoomHistoryStartsAtTheNewestMessage()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            var server = new FakeServer
            {
                CurrentStateResponse = """
                    {"next_batch":"current-state","rooms":{"join":{"!room:example.org":{
                      "timeline":{"prev_batch":"before-last","limited":true,"events":[
                        {"type":"m.room.message","event_id":"$last","sender":"@alice:example.org","origin_server_ts":1,"content":{"msgtype":"m.text","body":"Last"}}
                      ]}}}}}
                    """,
                HangOnSync = 2,
            };
            await using var client = await ResumeAsync(server, directory);
            var history = await client.Rooms.Single().GetMessagesAsync(limit: 1);
            await Assert.That(server.HistoryQuery).IsNotNull();
            await Assert.That(server.HistoryQuery!).DoesNotContain("from=");
            await Assert.That(history.Single().Id).IsEqualTo("$last");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_LoadsQuietRoomsWithTheirReceipts()
    {
        var directory = NewDirectory();
        try
        {
            await RunUntilEndAsync(LoginAsync(new FakeServer(), directory));
            var server = new FakeServer
            {
                CurrentStateResponse = """
                    {"next_batch":"current-state","rooms":{"join":{"!room:example.org":{
                      "ephemeral":{"events":[{"type":"m.receipt","content":{"$read":{"m.read":{"@alice:example.org":{"ts":1}}}}}]}}}}}
                    """,
            };
            await using var client = await ResumeAsync(server, directory);

            var receipt = client.Rooms.Single().ReadReceipts.Single();
            await Assert.That(receipt is { MessageId: "$read", User.User.UserId.Full: "@alice:example.org" }).IsTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task LoginAndResume_WithStore_PublishNoEncryptionKeys()
    {
        var directory = NewDirectory();
        try
        {
            var first = new FakeServer();
            await RunUntilEndAsync(LoginAsync(first, directory));
            var second = new FakeServer();
            await RunUntilEndAsync(ResumeAsync(second, directory));

            await Assert.That(first.KeyUploads + second.KeyUploads).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_StartsWithThePresenceSetBefore()
    {
        var directory = NewDirectory();
        try
        {
            var first = new FakeServer { HangOnSync = 2 };
            await using (var client = await LoginAsync(first, directory))
            {
                await first.SyncHanging.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await client.SetPresenceAsync(Presence.Offline);
            }
            await Assert.That(ReadSession(directory)!.Presence).IsEqualTo("offline");

            var second = new FakeServer { DeviceKeys = first.DeviceKeys };
            await RunUntilEndAsync(ResumeAsync(second, directory));
            await Assert.That(second.SyncQueries[0]).Contains("set_presence=offline");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task GetStoredSession_WithoutSession_ReturnsNull()
    {
        var directory = NewDirectory();
        await Assert.That(MatrixClient.GetStoredSession(directory, User)).IsNull();
        await Assert.That(Directory.Exists(directory)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Login_ReplacesStoredSession_AndLogsOutOldDevice(bool failLogout)
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            byte[] oldIdentityKey;
            using (var store = SessionStore.Open(directory, User))
                oldIdentityKey = EncryptionStore.Create(store.Directory, User, Device).Data.Account.IdentityKey;

            var server = new FakeServer { FailLogout = failLogout };
            await RunUntilEndAsync(LoginAsync(server, directory));
            await Assert.That(server.LoggedOutTokens).IsEquivalentTo(["stored-token"]);
            await Assert.That(server.LoginCount).IsEqualTo(1);
            await Assert.That(server.SyncQueries[0]).DoesNotContain("since=");

            using (var store = SessionStore.Open(directory, User))
            {
                await Assert.That(store.Session!.AccessToken).IsEqualTo("token-1");
                var identityKey = EncryptionStore.Open(store.Directory, User, Device).Data.Account.IdentityKey;
                await Assert.That(identityKey.SequenceEqual(oldIdentityKey)).IsFalse();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments("OTHER_DEVICE")]
    public async Task Login_WithWrongPassword_AndDifferentOrNullDeviceId_KeepsPreviousStoredSession(string? newDeviceId)
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            var server = new FakeServer { FailLogin = true };

            await Assert.ThrowsAsync<MatrixResponseException>(() => LoginAsync(server, directory, deviceId: newDeviceId));

            await Assert.That(server.LoggedOutTokens).IsEmpty();
            await Assert.That(MatrixClient.GetStoredSession(directory, User)?.DeviceId).IsEqualTo(Device);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Login_WithDifferentDeviceId_LogsOutPreviousSessionAfterLoginSucceeds()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            var server = new FakeServer();
            await RunUntilEndAsync(LoginAsync(server, directory, deviceId: "NEW_DEVICE"));

            await Assert.That(server.LoggedOutTokens).IsEquivalentTo(["stored-token"]);
            await Assert.That(server.LoginBeforeLogout).IsTrue();
            await Assert.That(MatrixClient.GetStoredSession(directory, User)?.DeviceId).IsEqualTo("NEW_DEVICE");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Login_WithoutDeviceId_StoresServerGeneratedDevice()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer();
            await RunUntilEndAsync(LoginAsync(server, directory, deviceId: null));
            var login = JsonNode.Parse(server.LoginBodies.Single())!;
            await Assert.That(login["device_id"]).IsNull();
            await Assert.That(login["initial_device_display_name"]!.GetValue<string>()).IsEqualTo("RSMatrix");
            await Assert.That(MatrixClient.GetStoredSession(directory, User)!.DeviceId).IsEqualTo(FakeServer.GeneratedDeviceId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Login_StoresSessionUnderConfirmedUserId()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer();
            await RunUntilEndAsync(LoginAsync(server, directory, userId: "@BOT:example.org"));
            await Assert.That(MatrixClient.GetStoredSession(directory, User)).IsNotNull();
            await Assert.That(MatrixClient.GetStoredSession(directory, "@BOT:example.org")).IsNull();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task TwoUsers_ShareOneStore()
    {
        var directory = NewDirectory();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var botServer = new FakeServer { HangOnSync = 2 };
            var otherServer = new FakeServer { HangOnSync = 2, ConfirmedUserId = "@other:example.org" };
            await using var bot = await LoginAsync(botServer, directory);
            await using var other = await LoginAsync(otherServer, directory, deviceId: "OTHER", userId: "@other:example.org");
            await botServer.SyncHanging.Task.WaitAsync(timeout.Token);
            await otherServer.SyncHanging.Task.WaitAsync(timeout.Token);

            await Assert.That(MatrixClient.GetStoredSession(directory, User)!.DeviceId).IsEqualTo(Device);
            await Assert.That(MatrixClient.GetStoredSession(directory, "@other:example.org")!.DeviceId).IsEqualTo("OTHER");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_AfterSoftLogout_LogsInAgainAndKeepsSyncPosition()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            var server = new FakeServer { WhoAmIError = """{"errcode":"M_UNKNOWN_TOKEN","soft_logout":true}""" };
            await RunUntilEndAsync(ResumeAsync(server, directory));
            await Assert.That(server.LoginCount).IsEqualTo(1);
            await Assert.That(server.WellKnownCount).IsEqualTo(0);
            await Assert.That(JsonNode.Parse(server.LoginBodies.Single())!["device_id"]!.GetValue<string>()).IsEqualTo(Device);
            await Assert.That(server.SyncQueries[0]).Contains("since=stored-batch");

            var stored = ReadSession(directory)!;
            await Assert.That(stored.AccessToken).IsEqualTo("token-1");
            await Assert.That(stored.SyncToken).IsEqualTo("batch-1");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_AfterHardLogout_ThrowsSessionEnded_AndDiscardsSession()
    {
        var directory = NewDirectory();
        try
        {
            await RunUntilEndAsync(LoginAsync(new FakeServer(), directory));

            // The server deleted the device together with its keys.
            var server = new FakeServer { WhoAmIError = """{"errcode":"M_UNKNOWN_TOKEN"}""" };
            await Assert.ThrowsAsync<SessionEndedException>(() => ResumeAsync(server, directory));
            await Assert.That(server.LoginCount).IsEqualTo(0);
            await Assert.That(MatrixClient.GetStoredSession(directory, User)).IsNull();
            using var store = SessionStore.Open(directory, User);
            await Assert.That(File.Exists(Path.Combine(store.Directory, "encryption.json"))).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task HardLogoutDuringSync_FaultsWithSessionEnded()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { HardLogoutOnSync = 2 };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using (var client = await LoginAsync(server, directory))
            {
                await Assert.ThrowsAsync<SessionEndedException>(() => client.Updates.Completion.WaitAsync(timeout.Token));
                await Assert.That(server.LoginCount).IsEqualTo(1);
            }
            await Assert.That(MatrixClient.GetStoredSession(directory, User)).IsNull();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task WaitForSync_ThrowsTheErrorThatEndedTheSync()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { HardLogoutOnSync = 2, HoldSync = 2 };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var client = await LoginAsync(server, directory);
            var waiting = client.WaitForSyncAsync(() => false, CancellationToken.None);

            server.ReleaseSync.SetResult();

            await Assert.ThrowsAsync<SessionEndedException>(() => waiting.WaitAsync(timeout.Token));
            await Assert.ThrowsAsync<SessionEndedException>(() => client.WaitForSyncAsync(() => false, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task SoftLogoutDuringSync_LogsInAgainAndSavesNewToken()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { SoftLogoutOnSync = 2 };
            await RunUntilEndAsync(LoginAsync(server, directory));
            await Assert.That(server.LoginCount).IsEqualTo(2);
            await Assert.That(server.SyncQueries[2]).Contains("since=batch-1");
            await Assert.That(ReadSession(directory)!.AccessToken).IsEqualTo("token-2");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_AfterSoftLogout_WithoutPassword_ThrowsPasswordRequired()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            var server = new FakeServer { WhoAmIError = """{"errcode":"M_UNKNOWN_TOKEN","soft_logout":true}""" };
            await Assert.ThrowsAsync<PasswordRequiredException>(() => ResumeAsync(server, directory, password: null));
            await Assert.That(server.LoginCount).IsEqualTo(0);

            // The store was released, and resuming again with the password continues where the session stopped.
            var retry = new FakeServer { WhoAmIError = """{"errcode":"M_UNKNOWN_TOKEN","soft_logout":true}""" };
            await RunUntilEndAsync(ResumeAsync(retry, directory));
            await Assert.That(retry.LoginCount).IsEqualTo(1);
            await Assert.That(retry.SyncQueries[0]).Contains("since=stored-batch");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task SoftLogoutDuringSync_WithoutPassword_FaultsWithPasswordRequired()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            var server = new FakeServer { SoftLogoutOnSync = 2 };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var client = await ResumeAsync(server, directory, password: null);
            await Assert.ThrowsAsync<PasswordRequiredException>(() => client.Updates.Completion.WaitAsync(timeout.Token));
            await Assert.That(server.LoginCount).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task LoginToken_OnlyCancelsConnecting()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer();
            using var connecting = new CancellationTokenSource();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var client = await LoginAsync(server, directory, cancellationToken: connecting.Token);
            connecting.Cancel();

            // The client keeps syncing until the fake server's terminal error on the second sync.
            await Assert.ThrowsAsync<MatrixResponseException>(() => client.Updates.Completion.WaitAsync(timeout.Token));
            await Assert.That(server.SyncQueries.Count).IsEqualTo(2);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Login_ThrowsTerminalErrorOfFirstSync_AndReleasesStore()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { HardLogoutOnSync = 1 };
            await Assert.ThrowsAsync<SessionEndedException>(() => LoginAsync(server, directory));
            await Assert.That(MatrixClient.GetStoredSession(directory, User)).IsNull();
            using var store = SessionStore.Open(directory, User);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task LoginToken_CancelsWaitingForFirstSync_AndReleasesStore()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { HangOnSync = 1 };
            using var connecting = new CancellationTokenSource();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var login = LoginAsync(server, directory, cancellationToken: connecting.Token);
            await server.SyncHanging.Task.WaitAsync(timeout.Token);
            await Assert.That(login.IsCompleted).IsFalse();

            connecting.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => login.WaitAsync(timeout.Token));
            using var store = SessionStore.Open(directory, User);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Dispose_CancelsWaitingSync_AndReleasesStore()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { HangOnSync = 2 };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var client = await LoginAsync(server, directory);
            await server.SyncHanging.Task.WaitAsync(timeout.Token);

            await client.DisposeAsync().AsTask().WaitAsync(timeout.Token);
            await client.Updates.Completion.WaitAsync(timeout.Token);
            // Reading to the end shows that the channel completed.
            await foreach (var unused in client.Updates.ReadAllAsync(timeout.Token)) { }
            await Assert.That(client.IsOnline).IsFalse();
            await client.DisposeAsync();

            RoomId.TryParse("!room:example.org", out var roomId);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetOrAddRoom(roomId!).SendMessageAsync("hi"));

            using var store = SessionStore.Open(directory, User);
            await Assert.That(store.Session!.SyncToken).IsEqualTo("batch-1");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Logout_LogsOutDevice_DeletesStore_AndCompletesUpdates()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { HangOnSync = 2 };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var client = await LoginAsync(server, directory);
            await server.SyncHanging.Task.WaitAsync(timeout.Token);

            await client.LogoutAsync().WaitAsync(timeout.Token);

            await Assert.That(server.LoggedOutTokens).IsEquivalentTo(["token-1"]);
            await client.Updates.Completion.WaitAsync(timeout.Token);
            await Assert.That(client.IsOnline).IsFalse();
            await Assert.That(MatrixClient.GetStoredSession(directory, User)).IsNull();
            await Assert.That(Directory.EnumerateFiles(directory, "encryption.json", SearchOption.AllDirectories).Any()).IsFalse();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.LogoutAsync());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task DeactivateAccount_DeletesStore_AndCompletesUpdates()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { HangOnSync = 2 };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var client = await LoginAsync(server, directory);
            await server.SyncHanging.Task.WaitAsync(timeout.Token);

            await client.DeactivateAccountAsync("password", erase: true).WaitAsync(timeout.Token);

            await client.Updates.Completion.WaitAsync(timeout.Token);
            await Assert.That(client.IsOnline).IsFalse();
            await Assert.That(MatrixClient.GetStoredSession(directory, User)).IsNull();
            await Assert.That(Directory.EnumerateFiles(directory, "encryption.json", SearchOption.AllDirectories).Any()).IsFalse();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.DeactivateAccountAsync("password"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Logout_WhenServerFails_Throws_AndKeepsRunning()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { HangOnSync = 2, FailLogout = true };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var client = await LoginAsync(server, directory);
            await server.SyncHanging.Task.WaitAsync(timeout.Token);

            await Assert.ThrowsAsync<MatrixResponseException>(() => client.LogoutAsync());

            await Assert.That(client.Updates.Completion.IsCompleted).IsFalse();
            await Assert.That(client.IsOnline).IsTrue();
            await client.DisposeAsync();
            await Assert.That(MatrixClient.GetStoredSession(directory, User)).IsNotNull();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task StoreInUse_IsRejected()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            using var held = SessionStore.Open(directory, User);
            var server = new FakeServer();
            await Assert.ThrowsAsync<InvalidOperationException>(() => LoginAsync(server, directory));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ResumeAsync(server, directory));
            await Assert.That(server.LoginCount).IsEqualTo(0);
            await Assert.That(server.WhoAmICount).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task FreshLogin_FailsOnTransientFailureBeforeLogin()
    {
        var directory = NewDirectory();
        try
        {
            var server = new FakeServer { FailWellKnownOnce = true };
            var error = await Assert.ThrowsAsync<MatrixResponseException>(() => LoginAsync(server, directory));
            await Assert.That(error!.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
            await Assert.That(server.WellKnownCount).IsEqualTo(1);
            await Assert.That(server.LoginCount).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_RetriesTransientFailures()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            var server = new FakeServer { FailWhoAmIOnce = true };
            await RunUntilEndAsync(ResumeAsync(server, directory));
            await Assert.That(server.WhoAmICount).IsEqualTo(2);
            await Assert.That(server.LoginCount).IsEqualTo(0);
            await Assert.That(server.SyncQueries[0]).Contains("since=stored-batch");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_MalformedCurrentState_RetriesAndKeepsTheStoredPosition()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory);
            var server = new FakeServer { CurrentStateResponse = "{}" };
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => ResumeAsync(server, directory));
            await Assert.That(server.CurrentStateQueries.Count).IsEqualTo(4);
            await Assert.That(server.CurrentStateQueries.Distinct().Count()).IsEqualTo(1);
            await Assert.That(server.SyncQueries).IsEmpty();
            await Assert.That(ReadSession(directory)!.SyncToken).IsEqualTo("stored-batch");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resume_WithRejectedSyncToken_ContinuesFromTheCurrentState()
    {
        var directory = NewDirectory();
        try
        {
            StoreSession(directory, syncToken: "broken");
            var server = new FakeServer { RejectedSyncToken = "broken" };
            await RunUntilEndAsync(ResumeAsync(server, directory));
            await Assert.That(server.LoginCount).IsEqualTo(0);
            await Assert.That(server.SyncQueries[0]).Contains("since=broken");
            await Assert.That(server.SyncQueries[1]).Contains("since=current-state");
            await Assert.That(server.SyncQueries[2]).Contains("since=batch-1");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public const string GeneratedDeviceId = "GENERATED";

        public string ConfirmedUserId { get; init; } = User;
        public string? WhoAmIError { get; init; }
        public int? SoftLogoutOnSync { get; init; }
        public bool FailWellKnownOnce { get; init; }
        public bool FailWhoAmIOnce { get; init; }
        public bool FailLogout { get; init; }
        public bool FailLogin { get; init; }
        public bool LoginBeforeLogout { get; private set; }
        public string? RejectedSyncToken { get; init; }
        public int? HangOnSync { get; init; }
        public int? HardLogoutOnSync { get; init; }
        /// <summary>The sync with this number waits for <see cref="ReleaseSync"/>.</summary>
        public int? HoldSync { get; init; }
        public TaskCompletionSource ReleaseSync { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>The device keys the client published, so a second server instance can answer like the first.</summary>
        public JsonNode? DeviceKeys { get; set; }
        public int KeyUploads { get; private set; }
        public TaskCompletionSource SyncHanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int LoginCount { get; private set; }
        public List<string> LoginBodies { get; } = [];
        public List<string> LoggedOutTokens { get; } = [];
        public int WellKnownCount { get; private set; }
        public int WhoAmICount { get; private set; }
        public List<string?> Tokens { get; } = [];
        public List<string> SyncQueries { get; } = [];
        public List<string> CurrentStateQueries { get; } = [];
        public string? HistoryQuery { get; private set; }
        public string CurrentStateResponse { get; init; } = """{"next_batch":"current-state"}""";
        private int _acceptedSyncs;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/.well-known/matrix/client")
            {
                WellKnownCount++;
                if (FailWellKnownOnce && WellKnownCount == 1)
                    return Json("""{"errcode":"M_UNKNOWN"}""", HttpStatusCode.ServiceUnavailable);
                return Json("""{"m.homeserver":{"base_url":"https://matrix.example.org/"}}""");
            }
            if (path == "/_matrix/client/versions")
                return Json("""{"versions":["v1.19"]}""");
            if (path == "/_matrix/client/v1/auth_metadata")
                return Json("""{"errcode":"M_UNRECOGNIZED","error":"Unrecognized request"}""", HttpStatusCode.NotFound);
            if (path == "/_matrix/client/v3/login" && request.Method == HttpMethod.Get)
                return Json("""{"flows":[{"type":"m.login.password"}]}""");
            if (path == "/_matrix/client/v3/login" && request.Method == HttpMethod.Post)
            {
                LoginCount++;
                if (FailLogin)
                    return Json("""{"errcode":"M_FORBIDDEN","error":"Invalid password"}""", HttpStatusCode.Forbidden);
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                LoginBodies.Add(body);
                var deviceId = JsonNode.Parse(body)!["device_id"]?.GetValue<string>() ?? GeneratedDeviceId;
                return Json(new JsonObject
                {
                    ["access_token"] = $"token-{LoginCount}",
                    ["device_id"] = deviceId,
                    ["user_id"] = ConfirmedUserId,
                }.ToJsonString());
            }

            Tokens.Add(request.Headers.Authorization?.Parameter);
            if (path == "/_matrix/client/v3/logout")
            {
                if (LoginCount > 0 && LoggedOutTokens.Count == 0)
                    LoginBeforeLogout = true;
                LoggedOutTokens.Add(request.Headers.Authorization?.Parameter ?? "");
                return FailLogout ? Json("""{"errcode":"M_UNKNOWN"}""", HttpStatusCode.InternalServerError) : Json("{}");
            }
            if (path == "/_matrix/client/v3/account/deactivate")
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                return body.Contains("\"auth\"")
                    ? Json("""{"id_server_unbind_result":"success"}""")
                    : Json("""{"session":"s","flows":[{"stages":["m.login.password"]}]}""", HttpStatusCode.Unauthorized);
            }
            if (path == "/_matrix/client/v3/account/whoami")
            {
                WhoAmICount++;
                if (FailWhoAmIOnce && WhoAmICount == 1)
                    return Json("""{"errcode":"M_UNKNOWN"}""", HttpStatusCode.ServiceUnavailable);
                return WhoAmIError != null
                    ? Json(WhoAmIError, HttpStatusCode.Unauthorized)
                    : Json($$"""{"user_id":"{{ConfirmedUserId}}","device_id":"{{Device}}"}""");
            }
            if (path == "/_matrix/client/v3/capabilities")
                return Json("""{"capabilities":{}}""");
            if (path == "/_matrix/client/v1/media/config")
                return Json("""{"m.upload.size":1000}""");
            if (path == "/_matrix/client/v3/keys/upload")
            {
                KeyUploads++;
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                if (body["device_keys"] is { } published)
                    DeviceKeys ??= published.DeepClone();
                return Json("{}");
            }
            if (path == "/_matrix/client/v3/keys/query")
                return Json(new JsonObject { ["device_keys"] = new JsonObject { [ConfirmedUserId] = DeviceKeys == null
                    ? new JsonObject() : new JsonObject { [DeviceKeys["device_id"]!.GetValue<string>()] = DeviceKeys.DeepClone() } } }.ToJsonString());
            if (path.StartsWith("/_matrix/client/v3/keys/", StringComparison.Ordinal))
                return Json("{}");
            if (path.EndsWith("/status", StringComparison.Ordinal))
                return Json("{}");
            if (path.StartsWith("/_matrix/client/v3/profile/", StringComparison.Ordinal))
                return Json("{}");
            if (path.EndsWith("/filter", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
                return Json("""{"filter_id":"filter1"}""");
            if (path.EndsWith("/messages", StringComparison.Ordinal))
            {
                HistoryQuery = request.RequestUri.Query;
                return Json($$"""{"start":"now","chunk":[{{MessageUpdateTests.Text("$last", "Last")}}]}""");
            }
            // A resumed session loads the current state with an inline filter.
            if (path == "/_matrix/client/v3/sync" && request.RequestUri.Query.Contains("filter=%7B"))
            {
                CurrentStateQueries.Add(request.RequestUri.Query);
                return Json(CurrentStateResponse);
            }
            if (path == "/_matrix/client/v3/sync")
            {
                SyncQueries.Add(request.RequestUri.Query);
                if (RejectedSyncToken != null && request.RequestUri.Query.Contains($"since={RejectedSyncToken}"))
                    return Json("""{"errcode":"M_UNKNOWN","error":"Invalid stream token"}""", HttpStatusCode.BadRequest);
                var syncCount = ++_acceptedSyncs;
                if (syncCount == HoldSync)
                    await ReleaseSync.Task.WaitAsync(cancellationToken);
                if (syncCount == HangOnSync)
                {
                    SyncHanging.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                if (syncCount == SoftLogoutOnSync)
                    return Json("""{"errcode":"M_UNKNOWN_TOKEN","soft_logout":true}""", HttpStatusCode.Unauthorized);
                if (syncCount == HardLogoutOnSync)
                {
                    // The server deletes the device together with its keys.
                    DeviceKeys = null;
                    return Json("""{"errcode":"M_UNKNOWN_TOKEN"}""", HttpStatusCode.Unauthorized);
                }
                if (syncCount == 1)
                    return Json("""{"next_batch":"batch-1"}""");
                if (syncCount == 2 && SoftLogoutOnSync == null)
                    return Json("""{"errcode":"M_FORBIDDEN"}""", HttpStatusCode.Forbidden);
                if (syncCount == 3)
                    return Json("""{"errcode":"M_FORBIDDEN"}""", HttpStatusCode.Forbidden);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
