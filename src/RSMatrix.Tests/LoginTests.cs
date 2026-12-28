using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class LoginTests
{
    [Test]
    [Arguments(OptionalUpdates.All, null, false)]
    [Arguments(OptionalUpdates.None, "m.receipt\",\"m.typing", true)]
    [Arguments(OptionalUpdates.Typing, "m.receipt", true)]
    public async Task OptionalUpdates_FilterRequestsAndIgnoreUnrequestedEvents(OptionalUpdates optionalUpdates, string? ephemeralNotTypes, bool withoutPresence)
    {
        using var handler = new LoginHandler(failInitialization: false)
        {
            InitialSync = """
                {"next_batch":"next","presence":{"events":[
                  {"type":"m.presence","sender":"@bot:example.org","content":{"presence":"online"}}
                ]},"rooms":{"join":{"!room:example.org":{"ephemeral":{"events":[
                  {"type":"m.typing","content":{"user_ids":["@alice:example.org"]}},
                  {"type":"m.receipt","content":{"$message":{"m.read":{"@alice:example.org":{"ts":1}}}}}
                ]}}}}}
                """
        };
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await MatrixClient.LoginWithHttpClientAsync("@bot:example.org", "test-password", lifetime.Token,
            "fixed-device", null, null, null, NullLogger.Instance, null, new HttpClient(handler, disposeHandler: false),
            (_, _) => Task.CompletedTask, optionalUpdates);

        using var filter = JsonDocument.Parse(handler.FilterBody!);
        var ephemeral = filter.RootElement.GetProperty("room").TryGetProperty("ephemeral", out var e) ? e.GetRawText() : null;
        await Assert.That(ephemeral).IsEqualTo(ephemeralNotTypes == null ? null : $$"""{"not_types":["{{ephemeralNotTypes}}"]}""");
        await Assert.That(filter.RootElement.TryGetProperty("presence", out _)).IsEqualTo(withoutPresence);
        await Assert.That(handler.PresenceCount).IsEqualTo(withoutPresence ? 0 : 1);
        await Assert.That(client.MaxUploadSize).IsEqualTo(1000L);
        var room = client.Rooms.Single();
        await Assert.That(room.TypingUsers.Any()).IsEqualTo(optionalUpdates.HasFlag(OptionalUpdates.Typing));
        await Assert.That(room.ReadReceipts.Any()).IsEqualTo(optionalUpdates.HasFlag(OptionalUpdates.Receipts));
        await Assert.That(client.CurrentUser.Presence == Presence.Online).IsEqualTo(!withoutPresence);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Login_RetriesWithinSession_AndLogsInAgainOnlyAfterSoftLogout(bool failInitialization)
    {
        using var handler = new LoginHandler(failInitialization);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var delays = new List<TimeSpan>();
        await using var client = await MatrixClient.LoginWithHttpClientAsync("@bot:example.org", "test-password", lifetime.Token,
            "fixed-device", null, null, null, NullLogger.Instance, null, new HttpClient(handler, disposeHandler: false), (delay, token) =>
            {
                token.ThrowIfCancellationRequested();
                delays.Add(delay);
                return Task.CompletedTask;
            });

        // The fake server keeps answering sync with a soft logout. The client logs in once more
        // with the same device and sync position. A rejection right after that login is terminal
        // and must reach the channel, rather than looping on logins or leaving a background loop.
        var error = await Assert.ThrowsAsync<MatrixResponseException>(async () =>
        {
            await foreach (var _ in client.Updates.ReadAllAsync(lifetime.Token)) { }
        });
        await Assert.That(error!.ErrorCode).IsEqualTo("M_UNKNOWN_TOKEN");
        await Assert.That(handler.LoginCount).IsEqualTo(2);
        await Assert.That(handler.CapabilitiesCount).IsEqualTo(failInitialization ? 2 : 1);
        await Assert.That(handler.PresenceCount).IsEqualTo(failInitialization ? 2 : 1);
        await Assert.That(delays.Count).IsEqualTo(failInitialization ? 3 : 0);
        await Assert.That(handler.SyncQueries.Count).IsEqualTo(failInitialization ? 4 : 3);
        await Assert.That(handler.SyncQueries[0].Contains("since=")).IsFalse();
        await Assert.That(handler.SyncQueries.Skip(1).All(q => q.Contains("since=cursor%26one"))).IsTrue();
        await Assert.That(handler.AuthenticatedTokens.All(t => t == "session-token")).IsTrue();
        await Assert.That(client.IsOnline).IsFalse();
        await Assert.That(client.HttpClientParameters.BearerToken).IsEqualTo("session-token");
        await Assert.That(client.FilterId).IsEqualTo("filter1");
        await Assert.That(handler.SyncQueries.All(q => q.Contains("filter=filter1"))).IsTrue();

        using var login = JsonDocument.Parse(handler.LoginBody!);
        await Assert.That(login.RootElement.GetProperty("type").GetString()).IsEqualTo("m.login.password");
        await Assert.That(login.RootElement.GetProperty("identifier").GetProperty("user").GetString()).IsEqualTo("@bot:example.org");
        await Assert.That(login.RootElement.GetProperty("device_id").GetString()).IsEqualTo("fixed-device");
        await Assert.That(login.RootElement.GetProperty("initial_device_display_name").GetString()).IsEqualTo("RSMatrix");
    }

    [Test]
    public async Task Discovery_TriesTheHost_WhenItHasNoWellKnownFile_AndSkipsUnknownVersions()
    {
        using var handler = new LoginHandler(failInitialization: false, wellKnownStatus: HttpStatusCode.NotFound,
            versions: """["v1.12","totally-new-format"]""");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await MatrixClient.LoginWithHttpClientAsync("@bot:example.org:8448", "test-password", lifetime.Token,
            "fixed-device", null, null, null, NullLogger.Instance, null, new HttpClient(handler, disposeHandler: false),
            (_, _) => Task.CompletedTask);

        await Assert.That(client.Homeserver).IsEqualTo(new Uri("https://example.org"));
        await Assert.That(client.ServerSpecVersions).IsEquivalentTo(new[] { "v1.12" });
        await Assert.That(handler.Requests.Take(2).ToList()).IsEquivalentTo(new[]
        {
            "https://example.org/.well-known/matrix/client",
            "https://example.org/_matrix/client/versions",
        });
    }

    [Test]
    [Arguments("""["v1.9","v1.11"]""", false)]
    [Arguments("""["v1.12","r0.6.1"]""", true)]
    [Arguments("""["v1.21"]""", true)]
    [Arguments("""["unknown"]""", null)]
    public async Task Login_ChecksTheNewestRecognizedVersionWithoutRejectingOlderServers(string versions, bool? meetsMinimum)
    {
        using var handler = new LoginHandler(failInitialization: false, versions: versions);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await MatrixClient.LoginWithHttpClientAsync("@bot:example.org", "test-password", lifetime.Token,
            "fixed-device", null, null, null, NullLogger.Instance, null, new HttpClient(handler, disposeHandler: false),
            (_, _) => Task.CompletedTask);

        await Assert.That(client.MeetsMinimumSpecVersion).IsEqualTo(meetsMinimum);
    }

    [Test]
    [Arguments(HttpStatusCode.OK, """{"m.homeserver":{"base_url":"https://matrix.example.org/"}}""", "https://matrix.example.org doesn't answer")]
    [Arguments(HttpStatusCode.OK, """{"m.homeserver":{"base_url":"not a url"}}""", "names no valid homeserver address")]
    [Arguments(HttpStatusCode.OK, "{}", "is broken")]
    [Arguments(HttpStatusCode.Forbidden, "{}", "is broken")]
    [Arguments(HttpStatusCode.OK, """{"m.homeserver":{"base_url":"http://matrix.example.org"}}""", "names the unencrypted address http://matrix.example.org")]
    public async Task Discovery_FailsWithAClearMessage(HttpStatusCode status, string wellKnown, string expectedMessage)
    {
        using var handler = new LoginHandler(failInitialization: false, wellKnownStatus: status, wellKnown: wellKnown, versionsHost: "example.org");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => MatrixClient.LoginWithHttpClientAsync("@bot:example.org", "test-password",
            lifetime.Token, "fixed-device", null, null, null, NullLogger.Instance, null, new HttpClient(handler, disposeHandler: false),
            (_, _) => Task.CompletedTask));

        await Assert.That(error!.Message).Contains(expectedMessage);
        await Assert.That(handler.LoginCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{"m.homeserver":{"base_url":"https://matrix.example.org/"}}""", null, "https://matrix.example.org")]
    [Arguments("""{"m.homeserver":{"base_url":"https://matrix.example.org"}}""", "example.org", "https://example.org")]
    [Arguments("""{"m.homeserver":{"base_url":"not a url"}}""", null, "https://example.org")]
    [Arguments("""{"m.homeserver":{"base_url":"http://matrix.example.org"}}""", null, "https://example.org")]
    public async Task Login_MovesToTheHomeserverTheLoginResponseNames_WhenItAnswers(string loginWellKnown, string? versionsHost, string expectedHomeserver)
    {
        using var handler = new LoginHandler(failInitialization: false, versionsHost: versionsHost, loginWellKnown: loginWellKnown);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await MatrixClient.LoginWithHttpClientAsync("@bot:example.org", "test-password", lifetime.Token,
            "fixed-device", null, null, null, NullLogger.Instance, null, new HttpClient(handler, disposeHandler: false),
            (_, _) => Task.CompletedTask);

        await Assert.That(client.Homeserver).IsEqualTo(new Uri(expectedHomeserver));
        await Assert.That(handler.Requests.Last(r => r.Contains("/sync"))).StartsWith(expectedHomeserver + "/");
        // Probing a well_known host in UseLoginWellKnownAsync must not send the bearer token.
        var confirmedHost = new Uri(expectedHomeserver).Host;
        await Assert.That(handler.VersionsRequests.Where(r => r.Host != confirmedHost).All(r => r.Token == null)).IsTrue();
        if (loginWellKnown.Contains("https://matrix.example.org"))
        {
            var probe = handler.VersionsRequests.First(r => r.Host == "matrix.example.org");
            await Assert.That(probe.Token).IsNull();
        }
    }

    [Test]
    public async Task Login_AtAnHttpHomeserver_FollowsTheLoginResponseToAnotherHttpAddress()
    {
        using var handler = new LoginHandler(failInitialization: false, loginWellKnown: """{"m.homeserver":{"base_url":"http://matrix.example.org"}}""");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await MatrixClient.LoginWithHttpClientAsync("@bot:example.org", "test-password", lifetime.Token,
            "fixed-device", null, null, new Uri("http://example.org"), NullLogger.Instance, null, new HttpClient(handler, disposeHandler: false),
            (_, _) => Task.CompletedTask);

        await Assert.That(client.Homeserver).IsEqualTo(new Uri("http://matrix.example.org"));
    }

    [Test]
    public async Task Sync_EndsWithAccountLocked_AndKeepsTheStoredSession()
    {
        var store = Directory.CreateTempSubdirectory("rsmatrix-locked-").FullName;
        try
        {
            using var handler = new LoginHandler(failInitialization: false, lockAfterFirstSync: true);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var client = await MatrixClient.LoginWithHttpClientAsync("@bot:example.org", "test-password", lifetime.Token,
                null, null, store, null, NullLogger.Instance, null, new HttpClient(handler, disposeHandler: false),
                (_, _) => Task.CompletedTask);

            var error = await Assert.ThrowsAsync<AccountLockedException>(async () =>
            {
                await foreach (var _ in client.Updates.ReadAllAsync(lifetime.Token)) { }
            });
            await Assert.That(error!.Message).IsEqualTo("This account is locked: Spam reports. Sign in again once the server's administrator lifts the lock.");
            await Assert.That(handler.LoginCount).IsEqualTo(1);
            await Assert.That(MatrixClient.GetStoredSession(store, "@bot:example.org")).IsNotNull();
        }
        finally
        {
            Directory.Delete(store, recursive: true);
        }
    }

    private sealed class LoginHandler(bool failInitialization, HttpStatusCode wellKnownStatus = HttpStatusCode.OK,
        string wellKnown = """{"m.homeserver":{"base_url":"https://example.org"}}""", string versions = """["v1.12"]""",
        string? versionsHost = null, string? loginWellKnown = null, bool lockAfterFirstSync = false) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public int LoginCount { get; private set; }
        public int CapabilitiesCount { get; private set; }
        public int PresenceCount { get; private set; }
        public string? LoginBody { get; private set; }
        public List<string?> AuthenticatedTokens { get; } = [];
        public List<(string Host, string? Token)> VersionsRequests { get; } = [];
        public List<string> SyncQueries { get; } = [];
        public string? FilterBody { get; private set; }
        public string InitialSync { get; init; } = """{"next_batch":"cursor&one"}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(request.RequestUri.AbsoluteUri);
            if (path == "/.well-known/matrix/client")
                return Json(wellKnown, wellKnownStatus);
            if (path == "/_matrix/client/versions")
            {
                VersionsRequests.Add((request.RequestUri.Host, request.Headers.Authorization?.Parameter));
                if (versionsHost != null && request.RequestUri.Host != versionsHost)
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>Not found</html>") };
                return Json($$"""{"versions":{{versions}}}""");
            }
            if (path == "/_matrix/client/v1/auth_metadata")
                return Json("""{"errcode":"M_UNRECOGNIZED","error":"Unrecognized request"}""", HttpStatusCode.NotFound);
            if (path == "/_matrix/client/v3/login" && request.Method == HttpMethod.Get)
                return Json("""{"flows":[{"type":"m.login.password"}]}""");
            if (path == "/_matrix/client/v3/login" && request.Method == HttpMethod.Post)
            {
                LoginCount++;
                LoginBody ??= await request.Content!.ReadAsStringAsync(cancellationToken);
                var wellKnownField = loginWellKnown == null ? "" : $$""","well_known":{{loginWellKnown}}""";
                return Json($$"""{"access_token":"session-token","device_id":"fixed-device","user_id":"@bot:example.org"{{wellKnownField}}}""");
            }

            AuthenticatedTokens.Add(request.Headers.Authorization?.Parameter);
            if (path == "/_matrix/client/v3/capabilities")
            {
                CapabilitiesCount++;
                if (failInitialization && CapabilitiesCount == 1)
                    return Json("""{"errcode":"M_UNKNOWN","error":"Temporarily unavailable"}""", HttpStatusCode.ServiceUnavailable);
                return Json("""{"capabilities":{}}""");
            }
            if (path == "/_matrix/client/v3/keys/query")
                return Json("""{"device_keys":{}}""");
            if (path == "/_matrix/client/v3/keys/upload")
                return Json("""{"one_time_key_counts":{}}""");
            if (path == "/_matrix/client/v1/media/config")
                return Json("""{"m.upload.size":1000}""");
            if (path.EndsWith("/status", StringComparison.Ordinal))
            {
                PresenceCount++;
                if (failInitialization && PresenceCount == 1)
                    throw new HttpRequestException("Temporary network failure after login");
                return Json("{}");
            }
            if (path.StartsWith("/_matrix/client/v3/profile/", StringComparison.Ordinal))
                return Json("{}");
            if (path.EndsWith("/filter", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                FilterBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return Json("""{"filter_id":"filter1"}""");
            }
            if (path == "/_matrix/client/v3/sync")
            {
                SyncQueries.Add(request.RequestUri.Query);
                if (SyncQueries.Count == 1)
                    return Json(InitialSync);
                if (lockAfterFirstSync)
                    return Json("""{"errcode":"M_USER_LOCKED","error":"Spam reports","soft_logout":true}""", HttpStatusCode.Unauthorized);
                if (failInitialization && SyncQueries.Count == 2)
                    return Json("""{"errcode":"M_UNKNOWN"}""", HttpStatusCode.ServiceUnavailable);
                return Json("""{"errcode":"M_UNKNOWN_TOKEN","soft_logout":true}""", HttpStatusCode.Unauthorized);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
