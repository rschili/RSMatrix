using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Http;

namespace RSMatrix.Tests;

public class TokenRefreshTests
{
    private const string User = "@bot:example.org";
    private const string Device = "BOT";

    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), $"rsmatrix-refresh-{Guid.NewGuid():N}");

    [Test]
    public async Task Login_RequestsRefreshToken_AndPersistsIt()
    {
        var directory = NewDirectory();
        try
        {
            using var handler = new RefreshFakeServer();
            await using var client = await MatrixClient.LoginWithHttpClientAsync(
                User, "password", CancellationToken.None, Device, null, directory, null,
                NullLogger.Instance, null, new HttpClient(handler, disposeHandler: false), (_, _) => Task.CompletedTask);

            await Assert.That(handler.LoginRequestedRefreshToken).IsTrue();
            var stored = SessionStore.Read(directory, User);
            await Assert.That(stored).IsNotNull();
            await Assert.That(stored!.AccessToken).IsEqualTo("access-1");
            await Assert.That(stored.RefreshToken).IsEqualTo("refresh-1");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task ExpiredAccessToken_RefreshesOnceForConcurrentRequests_AndPersistsRotatedTokens()
    {
        var directory = NewDirectory();
        try
        {
            using var store = SessionStore.Open(directory, User);
            store.Save(new SessionData
            {
                UserId = User,
                DeviceId = Device,
                Homeserver = "https://matrix.example.org",
                AccessToken = "access-1",
                RefreshToken = "refresh-1",
                SyncToken = "batch-42",
                Presence = "unavailable",
            });

            var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshCount = 0;
            var handler = new DelegateHandler(async (request, ct) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/_matrix/client/v3/refresh")
                {
                    Interlocked.Increment(ref refreshCount);
                    var body = await request.Content!.ReadAsStringAsync(ct);
                    await Assert.That(body).Contains("\"refresh_token\":\"refresh-1\"");
                    await Assert.That(request.Headers.Authorization).IsNull();
                    refreshStarted.TrySetResult();
                    await refreshGate.Task.WaitAsync(ct);
                    return Json("""{"access_token":"access-2","refresh_token":"refresh-2","expires_in_ms":60000}""");
                }
                if (request.Headers.Authorization?.Parameter == "access-1")
                    return Json("""{"errcode":"M_UNKNOWN_TOKEN","error":"expired","soft_logout":true}""", HttpStatusCode.Unauthorized);
                if (request.Headers.Authorization?.Parameter == "access-2")
                    return Json("""{"user_id":"@bot:example.org","device_id":"BOT"}""");
                return Json("""{"errcode":"M_UNKNOWN"}""", HttpStatusCode.InternalServerError);
            });

            var http = new HttpClientParameters(new HttpClient(handler), "https://matrix.example.org", "access-1",
                NullLogger.Instance, CancellationToken.None)
            {
                TokenRefresher = new TokenRefresher("refresh-1", onTokensRefreshed: SessionLogin.CreateTokenSaveCallback(store)),
            };

            var first = MatrixHelper.GetWhoAmIAsync(http);
            await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = MatrixHelper.GetWhoAmIAsync(http);
            var third = MatrixHelper.GetWhoAmIAsync(http);
            refreshGate.SetResult();

            var results = await Task.WhenAll(first, second, third);
            await Assert.That(refreshCount).IsEqualTo(1);
            await Assert.That(results.All(r => r.UserId == User)).IsTrue();
            await Assert.That(http.BearerToken).IsEqualTo("access-2");
            await Assert.That(http.TokenRefresher.RefreshToken).IsEqualTo("refresh-2");

            var saved = SessionStore.Read(directory, User)!;
            await Assert.That(saved.AccessToken).IsEqualTo("access-2");
            await Assert.That(saved.RefreshToken).IsEqualTo("refresh-2");
            await Assert.That(saved.SyncToken).IsEqualTo("batch-42");
            await Assert.That(saved.Presence).IsEqualTo("unavailable");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task TransientRefreshFailure_KeepsOldRefreshToken_AndSucceedsOnRetry()
    {
        var refreshAttempts = 0;
        var handler = new DelegateHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/_matrix/client/v3/refresh")
            {
                refreshAttempts++;
                if (refreshAttempts == 1)
                    return Task.FromResult(Json("""{"errcode":"M_UNKNOWN","error":"temporary"}""", HttpStatusCode.BadGateway));
                // Server omits refresh_token -> spec says old refresh token stays valid.
                return Task.FromResult(Json("""{"access_token":"access-2"}"""));
            }
            if (request.Headers.Authorization?.Parameter == "access-1")
                return Task.FromResult(Json("""{"errcode":"M_UNKNOWN_TOKEN","error":"expired"}""", HttpStatusCode.Unauthorized));
            return Task.FromResult(Json("""{"user_id":"@bot:example.org"}"""));
        });

        var http = new HttpClientParameters(new HttpClient(handler), "https://matrix.example.org", "access-1",
            NullLogger.Instance, CancellationToken.None)
        {
            TokenRefresher = new TokenRefresher("refresh-1"),
        };

        var transientError = await Assert.ThrowsAsync<MatrixResponseException>(() => MatrixHelper.GetWhoAmIAsync(http));
        await Assert.That(transientError!.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That(http.TokenRefresher.RefreshToken).IsEqualTo("refresh-1");

        var whoAmI = await MatrixHelper.GetWhoAmIAsync(http);
        await Assert.That(whoAmI.UserId).IsEqualTo(User);
        await Assert.That(http.BearerToken).IsEqualTo("access-2");
        await Assert.That(http.TokenRefresher.RefreshToken).IsEqualTo("refresh-1");
    }

    [Test]
    public async Task Resume_RefreshesExpiredAccessToken_WithoutPassword()
    {
        var directory = NewDirectory();
        try
        {
            using (var store = SessionStore.Open(directory, User))
            {
                store.Save(new SessionData
                {
                    UserId = User,
                    DeviceId = Device,
                    Homeserver = "https://matrix.example.org",
                    AccessToken = "access-expired",
                    RefreshToken = "refresh-1",
                    SyncToken = "batch-1",
                });
            }

            using var server = new RefreshFakeServer { ValidAccessToken = "access-2" };
            var session = MatrixClient.GetStoredSession(directory, User)!;
            await using var client = await MatrixClient.ResumeWithHttpClientAsync(
                session, CancellationToken.None, password: null, NullLogger.Instance, null,
                new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask);

            await Assert.That(server.RefreshCount).IsEqualTo(1);
            await Assert.That(client.HttpClientParameters.BearerToken).IsEqualTo("access-2");
            var saved = SessionStore.Read(directory, User)!;
            await Assert.That(saved.AccessToken).IsEqualTo("access-2");
            await Assert.That(saved.RefreshToken).IsEqualTo("refresh-2");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Resume_WhenRefreshTokenRejected_HandlesHardAndSoftLogout(bool softLogout)
    {
        var directory = NewDirectory();
        try
        {
            using (var store = SessionStore.Open(directory, User))
            {
                store.Save(new SessionData
                {
                    UserId = User,
                    DeviceId = Device,
                    Homeserver = "https://matrix.example.org",
                    AccessToken = "access-expired",
                    RefreshToken = "refresh-dead",
                    SyncToken = "batch-1",
                });
            }

            using var server = new RefreshFakeServer
            {
                ValidAccessToken = "access-other",
                RefreshFailure = (HttpStatusCode.Unauthorized,
                    $$"""{"errcode":"M_UNKNOWN_TOKEN","error":"invalid refresh","soft_logout":{{(softLogout ? "true" : "false")}}}"""),
            };

            var session = MatrixClient.GetStoredSession(directory, User)!;
            if (softLogout)
            {
                await Assert.ThrowsAsync<PasswordRequiredException>(() => MatrixClient.ResumeWithHttpClientAsync(
                    session, CancellationToken.None, password: null, NullLogger.Instance, null,
                    new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask));
                // Soft logout keeps the store so the user can resume with a password.
                await Assert.That(SessionStore.Read(directory, User)).IsNotNull();
            }
            else
            {
                await Assert.ThrowsAsync<SessionEndedException>(() => MatrixClient.ResumeWithHttpClientAsync(
                    session, CancellationToken.None, password: null, NullLogger.Instance, null,
                    new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask));
                await Assert.That(SessionStore.Read(directory, User)).IsNull();
            }
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task MidSync_OAuthTokenExpiry_RefreshesTransparently_AndSaveSessionPreservesRotatedTokens()
    {
        var directory = NewDirectory();
        try
        {
            using (var store = SessionStore.Open(directory, User))
            {
                store.Save(new SessionData
                {
                    UserId = User,
                    DeviceId = Device,
                    Homeserver = "https://matrix.example.org",
                    AccessToken = "oauth-access-1",
                    RefreshToken = "oauth-refresh-1",
                    SyncToken = "batch-1",
                    AuthMode = "oauth",
                    OAuthClientId = "client-1",
                    OAuthTokenEndpoint = "https://auth.example.org/oauth2/token",
                    OAuthRevocationEndpoint = "https://auth.example.org/oauth2/revoke",
                });
            }

            var syncsCompleted = 0;
            var secondSyncObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var validToken = "oauth-access-1";
            var refreshCount = 0;

            var handler = new DelegateHandler(async (request, ct) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/_matrix/client/v1/auth_metadata")
                {
                    return Json("""
                        {
                          "issuer": "https://auth.example.org/",
                          "authorization_endpoint": "https://auth.example.org/authorize",
                          "token_endpoint": "https://auth.example.org/oauth2/token",
                          "revocation_endpoint": "https://auth.example.org/oauth2/revoke",
                          "registration_endpoint": "https://auth.example.org/oauth2/registration",
                          "response_types_supported": ["code"],
                          "grant_types_supported": ["authorization_code", "refresh_token"],
                          "response_modes_supported": ["query", "fragment"],
                          "code_challenge_methods_supported": ["S256"]
                        }
                        """);
                }
                if (path == "/_matrix/client/versions")
                    return Json("""{"versions":["v1.19"]}""");
                if (path == "/oauth2/token")
                {
                    Interlocked.Increment(ref refreshCount);
                    validToken = "oauth-access-2";
                    return Json("""{"access_token":"oauth-access-2","token_type":"Bearer","expires_in":300,"refresh_token":"oauth-refresh-2"}""");
                }
                if (request.Headers.Authorization?.Parameter != validToken)
                    return Json("""{"errcode":"M_UNKNOWN_TOKEN","error":"expired"}""", HttpStatusCode.Unauthorized);
                if (path == "/_matrix/client/v3/account/whoami")
                    return Json("""{"user_id":"@bot:example.org","device_id":"BOT"}""");
                if (path == "/_matrix/client/v3/capabilities")
                    return Json("""{"capabilities":{}}""");
                if (path == "/_matrix/client/v1/media/config")
                    return Json("""{"m.upload.size":1000}""");
                if (path.EndsWith("/filter", StringComparison.Ordinal))
                    return Json("""{"filter_id":"f1"}""");
                if (path == "/_matrix/client/v3/sync")
                {
                    var n = Interlocked.Increment(ref syncsCompleted);
                    if (n == 1)
                    {
                        // Expire the access token right before the second sync so the running sync loop must refresh.
                        validToken = "expired-force-refresh";
                        return Json("""{"next_batch":"batch-2"}""");
                    }
                    if (n == 2)
                    {
                        // Second sync arrives after refreshing to oauth-access-2; advance next_batch so SaveSession runs.
                        secondSyncObserved.TrySetResult();
                        return Json("""{"next_batch":"batch-3"}""");
                    }
                    await Task.Delay(Timeout.Infinite, ct);
                }
                return Json("""{}""");
            });

            var session = MatrixClient.GetStoredSession(directory, User)!;
            await using var client = await MatrixClient.ResumeWithHttpClientAsync(
                session, CancellationToken.None, password: null, NullLogger.Instance, null,
                new HttpClient(handler), (_, _) => Task.CompletedTask);

            await secondSyncObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Give SaveSession a moment to persist batch-3 after handling the second sync response.
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            SessionData? persisted;
            do
            {
                persisted = SessionStore.Read(directory, User);
                if (persisted?.SyncToken == "batch-3")
                    break;
                await Task.Delay(20);
            } while (DateTimeOffset.UtcNow < deadline);

            await Assert.That(refreshCount).IsEqualTo(1);
            await Assert.That(persisted).IsNotNull();
            await Assert.That(persisted!.SyncToken).IsEqualTo("batch-3");
            await Assert.That(persisted.AccessToken).IsEqualTo("oauth-access-2");
            await Assert.That(persisted.RefreshToken).IsEqualTo("oauth-refresh-2");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class RefreshFakeServer : HttpMessageHandler
    {
        public bool LoginRequestedRefreshToken { get; private set; }
        public int RefreshCount { get; private set; }
        public string ValidAccessToken { get; set; } = "access-1";
        public (HttpStatusCode Status, string Body)? RefreshFailure { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/.well-known/matrix/client")
                return Json("""{"m.homeserver":{"base_url":"https://matrix.example.org"}}""");
            if (path == "/_matrix/client/versions")
                return Json("""{"versions":["v1.19"]}""");
            if (path == "/_matrix/client/v3/login" && request.Method == HttpMethod.Get)
                return Json("""{"flows":[{"type":"m.login.password"}]}""");
            if (path == "/_matrix/client/v3/login" && request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                LoginRequestedRefreshToken = doc.RootElement.TryGetProperty("refresh_token", out var rt) && rt.GetBoolean();
                return Json("""{"user_id":"@bot:example.org","device_id":"BOT","access_token":"access-1","refresh_token":"refresh-1","expires_in_ms":300000}""");
            }
            if (path == "/_matrix/client/v3/refresh")
            {
                RefreshCount++;
                if (RefreshFailure is { } fail)
                    return Json(fail.Body, fail.Status);
                return Json($$"""{"access_token":"{{ValidAccessToken}}","refresh_token":"refresh-2","expires_in_ms":300000}""");
            }

            if (request.Headers.Authorization?.Parameter != ValidAccessToken)
                return Json("""{"errcode":"M_UNKNOWN_TOKEN","error":"expired","soft_logout":true}""", HttpStatusCode.Unauthorized);

            if (path == "/_matrix/client/v3/account/whoami")
                return Json("""{"user_id":"@bot:example.org","device_id":"BOT"}""");
            if (path == "/_matrix/client/v3/capabilities")
                return Json("""{"capabilities":{}}""");
            if (path == "/_matrix/client/v1/media/config")
                return Json("""{"m.upload.size":1000}""");
            if (path.EndsWith("/filter", StringComparison.Ordinal))
                return Json("""{"filter_id":"f1"}""");
            if (path.Contains("/profile/", StringComparison.Ordinal))
                return Json("""{}""");
            if (path.Contains("/presence/", StringComparison.Ordinal))
                return Json("""{"presence":"online"}""");
            if (path == "/_matrix/client/v3/sync")
            {
                if (request.RequestUri.Query.Contains("timeout=60000", StringComparison.Ordinal))
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                return Json("""{"next_batch":"batch-2"}""");
            }
            return Json("""{}""");
        }
    }
}
