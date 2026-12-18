using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Http;

namespace RSMatrix.Tests;

public class TokenRefreshTests
{
    private const string User = "@bot:example.org";
    private const string Device = "BOT";

    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), $"rsmatrix-refresh-{Guid.NewGuid():N}");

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
                SyncToken = "batch-42",
                Presence = "unavailable",
                OAuth = Session("refresh-1"),
            });

            var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshCount = 0;
            var handler = new DelegateHandler(async (request, ct) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/oauth2/token")
                {
                    Interlocked.Increment(ref refreshCount);
                    var body = await request.Content!.ReadAsStringAsync(ct);
                    await Assert.That(body).Contains("refresh_token=refresh-1");
                    await Assert.That(request.Headers.Authorization).IsNull();
                    refreshStarted.TrySetResult();
                    await refreshGate.Task.WaitAsync(ct);
                    return Json("""{"access_token":"access-2","token_type":"Bearer","expires_in":300,"refresh_token":"refresh-2"}""");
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
                TokenRefresher = new TokenRefresher(Session("refresh-1")) { Store = store },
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
            await Assert.That(http.TokenRefresher.Session.RefreshToken).IsEqualTo("refresh-2");

            var saved = SessionStore.Read(directory, User)!;
            await Assert.That(saved.AccessToken).IsEqualTo("access-2");
            await Assert.That(saved.OAuth!.RefreshToken).IsEqualTo("refresh-2");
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
            if (request.RequestUri!.AbsolutePath == "/oauth2/token")
            {
                refreshAttempts++;
                if (refreshAttempts == 1)
                    return Task.FromResult(Json("""{"error":"temporarily_unavailable"}""", HttpStatusCode.BadGateway));
                // Without a new refresh token, the old one stays valid.
                return Task.FromResult(Json("""{"access_token":"access-2","token_type":"Bearer"}"""));
            }
            if (request.Headers.Authorization?.Parameter == "access-1")
                return Task.FromResult(Json("""{"errcode":"M_UNKNOWN_TOKEN","error":"expired"}""", HttpStatusCode.Unauthorized));
            return Task.FromResult(Json("""{"user_id":"@bot:example.org"}"""));
        });

        var http = new HttpClientParameters(new HttpClient(handler), "https://matrix.example.org", "access-1",
            NullLogger.Instance, CancellationToken.None)
        {
            TokenRefresher = new TokenRefresher(Session("refresh-1")),
        };

        var transientError = await Assert.ThrowsAsync<MatrixResponseException>(() => MatrixHelper.GetWhoAmIAsync(http));
        await Assert.That(transientError!.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That(http.TokenRefresher.Session.RefreshToken).IsEqualTo("refresh-1");

        var whoAmI = await MatrixHelper.GetWhoAmIAsync(http);
        await Assert.That(whoAmI.UserId).IsEqualTo(User);
        await Assert.That(http.BearerToken).IsEqualTo("access-2");
        await Assert.That(http.TokenRefresher.Session.RefreshToken).IsEqualTo("refresh-1");
    }

    [Test]
    public async Task NonAuth4xxRefreshFailure_PreservesRefreshToken_While400ClearsIt()
    {
        var tokenStatus = HttpStatusCode.RequestTimeout;
        var handler = new DelegateHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/oauth2/token")
                return Task.FromResult(Json("""{"error":"invalid_grant"}""", tokenStatus));
            return Task.FromResult(Json("""{"errcode":"M_UNKNOWN_TOKEN","error":"expired"}""", HttpStatusCode.Unauthorized));
        });

        var http = new HttpClientParameters(new HttpClient(handler), "https://matrix.example.org", "access-1",
            NullLogger.Instance, CancellationToken.None)
        {
            TokenRefresher = new TokenRefresher(Session("refresh-1")),
        };

        var timeoutError = await Assert.ThrowsAsync<MatrixResponseException>(() => MatrixHelper.GetWhoAmIAsync(http));
        await Assert.That(timeoutError!.StatusCode).IsEqualTo(HttpStatusCode.RequestTimeout);
        await Assert.That(timeoutError.ErrorCode).IsNotEqualTo("M_UNKNOWN_TOKEN");
        await Assert.That(http.TokenRefresher.Session.RefreshToken).IsEqualTo("refresh-1");

        tokenStatus = HttpStatusCode.BadRequest;
        var invalidGrant = await Assert.ThrowsAsync<MatrixResponseException>(() => MatrixHelper.GetWhoAmIAsync(http));
        await Assert.That(invalidGrant!.ErrorCode).IsEqualTo("M_UNKNOWN_TOKEN");
        await Assert.That(invalidGrant.SoftLogout).IsFalse();
        await Assert.That(http.TokenRefresher.Session.RefreshToken).IsNull();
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
                    SyncToken = "batch-1",
                    OAuth = Session("oauth-refresh-1"),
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
            await Assert.That(persisted.OAuth!.RefreshToken).IsEqualTo("oauth-refresh-2");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static OAuthSession Session(string refreshToken) => new()
    {
        ClientId = "client-1",
        TokenEndpoint = "https://auth.example.org/oauth2/token",
        RevocationEndpoint = "https://auth.example.org/oauth2/revoke",
        RefreshToken = refreshToken,
    };

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
