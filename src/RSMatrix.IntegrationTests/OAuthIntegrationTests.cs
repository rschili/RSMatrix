using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Models;

namespace RSMatrix.IntegrationTests;

public class OAuthIntegrationTests
{
    private static readonly OAuthClientInfo TestClient = new("RSMatrix Integration Test", new Uri("https://github.com/rschili/RSMatrix"));

    private static string GetOAuthServerUrl()
    {
        var address = Environment.GetEnvironmentVariable("RSMATRIX_OAUTH_INTEGRATION_URL");
        TUnit.Core.Skip.When(address is null,
            "OAuth integration tests are opt-in. Start the local servers with make matrix-up and run make test-integration.");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "http" || !uri.IsLoopback)
            throw new InvalidOperationException("RSMATRIX_OAUTH_INTEGRATION_URL must be a loopback http URL like http://127.0.0.1:8009.");
        return address.TrimEnd('/');
    }

    private static string NewStore() => Path.Combine(Path.GetTempPath(), $"rsmatrix-oauth-it-{Guid.NewGuid():N}");

    [Test]
    public async Task GetAuthOptions_DistinguishesLegacyAndOAuthServers()
    {
        var legacyUrl = LocalHomeserver.GetBaseUri(Environment.GetEnvironmentVariable("RSMATRIX_INTEGRATION_URL")).AbsoluteUri;
        var oauthUrl = GetOAuthServerUrl();

        var legacy = await MatrixClient.GetAuthOptionsAsync(legacyUrl);
        await Assert.That(legacy.SupportsPasswordLogin).IsTrue();
        await Assert.That(legacy.SupportsBrowserLogin).IsFalse();
        await Assert.That(legacy.SupportsDeviceLogin).IsFalse();
        await Assert.That(legacy.LegacyRegistration).IsNotNull();
        await Assert.That(legacy.LegacyRegistration!.RequiresToken).IsFalse();
        await Assert.That(legacy.LegacyRegistration.Policies).IsEmpty();

        var oauth = await MatrixClient.GetAuthOptionsAsync(oauthUrl);
        await Assert.That(oauth.SupportsBrowserLogin).IsTrue();
        await Assert.That(oauth.SupportsBrowserAccountCreation).IsTrue();
        await Assert.That(oauth.SupportsDeviceLogin).IsTrue();
        await Assert.That(oauth.SupportsPasswordLogin).IsFalse();
        await Assert.That(oauth.LegacyRegistration).IsNull();
    }

    [Test]
    public async Task BrowserLogin_WithRegisterTrue_RoutesToMasAccountCreationPage()
    {
        var oauthUrl = GetOAuthServerUrl();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var redirectUri = new Uri("http://127.0.0.1:49154/callback");
        using var login = await MatrixClient.StartBrowserLoginAsync(
            oauthUrl, redirectUri, TestClient, register: true, cancellationToken: timeout.Token);

        await Assert.That(login.Url.Query).Contains("prompt=create");

        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            UseProxy = false,
            CookieContainer = cookies,
            AllowAutoRedirect = false,
        };
        using var http = new HttpClient(handler);
        var (finalUrl, html) = await GetFollowingMasRedirectsAsync(http, login.Url, redirectUri, timeout.Token);
        await Assert.That(finalUrl.AbsolutePath).Contains("/register");
        await Assert.That(html).Contains("Create an account");
    }

    [Test]
    public async Task BrowserLogin_ResumeWithRefresh_AndRevokeOnLogout_AgainstMas()
    {
        var oauthUrl = GetOAuthServerUrl();
        var store = NewStore();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var redirectUri = new Uri("http://127.0.0.1:49152/callback");
            using var login = await MatrixClient.StartBrowserLoginAsync(
                oauthUrl, redirectUri, TestClient, register: false, loginHint: "mxid:@alice:localhost",
                cancellationToken: timeout.Token);

            var callbackUri = await DriveMasBrowserConsentAsync(login.Url, redirectUri, "alice", LocalHomeserver.Password, timeout.Token);

            await using var client = await login.CompleteAsync(callbackUri, storeDirectory: store,
                deviceDisplayName: "RSMatrix OAuth Test", cancellationToken: timeout.Token);

            await Assert.That(client.UsesOAuth).IsTrue();
            await Assert.That(client.CurrentUser.UserId.Full).IsEqualTo("@alice:localhost");

            var devices = await client.GetDevicesAsync(timeout.Token);
            var thisDevice = devices.Single(d => d.IsCurrent);
            await Assert.That(thisDevice.DisplayName).IsEqualTo("RSMatrix OAuth Test");
            await client.DisposeAsync();

            var stored = SessionStore.Read(store, "@alice:localhost")!;
            await Assert.That(stored.AuthMode).IsEqualTo("oauth");
            await Assert.That(stored.RefreshToken).IsNotNull();
            var oldAccess = stored.AccessToken;
            var oldRefresh = stored.RefreshToken!;

            // Overwrite access_token to simulate expiry; ResumeAsync must refresh via MAS's /oauth2/token.
            using (var sessionStore = SessionStore.Open(store, "@alice:localhost"))
            {
                sessionStore.Update(s => new SessionData
                {
                    UserId = s.UserId,
                    DeviceId = s.DeviceId,
                    Homeserver = s.Homeserver,
                    AccessToken = "mat_expired_test_token",
                    RefreshToken = s.RefreshToken,
                    SyncToken = s.SyncToken,
                    Presence = s.Presence,
                    AuthMode = s.AuthMode,
                    OAuthClientId = s.OAuthClientId,
                    OAuthTokenEndpoint = s.OAuthTokenEndpoint,
                    OAuthRevocationEndpoint = s.OAuthRevocationEndpoint,
                    OAuthAccountManagementUri = s.OAuthAccountManagementUri,
                    OAuthAccountManagementActions = s.OAuthAccountManagementActions,
                });
            }

            var storedSession = MatrixClient.GetStoredSession(store, "@alice:localhost")!;
            await using var resumed = await MatrixClient.ResumeAsync(storedSession, cancellationToken: timeout.Token);
            await Assert.That(resumed.UsesOAuth).IsTrue();

            var refreshed = SessionStore.Read(store, "@alice:localhost")!;
            await Assert.That(refreshed.AccessToken).IsNotEqualTo("mat_expired_test_token");
            await Assert.That(refreshed.AccessToken).IsNotEqualTo(oldAccess);
            await Assert.That(refreshed.RefreshToken).IsNotNull();
            await Assert.That(refreshed.RefreshToken).IsNotEqualTo(oldRefresh);

            // Logout must revoke the OAuth session at MAS and delete the store.
            var revokedRefreshToken = refreshed.RefreshToken!;
            var tokenEndpoint = refreshed.OAuthTokenEndpoint!;
            var clientId = refreshed.OAuthClientId!;
            await resumed.LogoutAsync(timeout.Token);
            await Assert.That(SessionStore.Read(store, "@alice:localhost")).IsNull();

            // Revoked session must immediately fail refresh at MAS (RFC 7009 revokes both access and refresh tokens).
            using var checkHttp = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var refreshRes = await checkHttp.PostAsync(tokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = revokedRefreshToken,
                ["client_id"] = clientId,
            }), timeout.Token);
            await Assert.That(refreshRes.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            var refreshBody = await refreshRes.Content.ReadAsStringAsync(timeout.Token);
            await Assert.That(refreshBody).Contains("invalid_grant");
        }
        finally
        {
            if (Directory.Exists(store))
                Directory.Delete(store, recursive: true);
        }
    }

    [Test]
    public async Task DeviceLogin_CompletesAfterUserApprovesAtMasLinkPage()
    {
        var oauthUrl = GetOAuthServerUrl();
        var store = NewStore();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            using var login = await MatrixClient.StartDeviceLoginWithHttpClientAsync(
                oauthUrl, TestClient, NullLogger.Instance,
                new HttpClient(new HttpClientHandler { UseProxy = false }),
                // Poll faster in tests than the server's 5s default so the test finishes quickly.
                (_, ct) => Task.Delay(250, ct),
                timeout.Token);

            await Assert.That(login.UserCode).IsNotEmpty();
            await Assert.That(login.VerificationUri).IsNotNull();

            // Approve the code at MAS's /link page while CompleteAsync is polling.
            var approval = DriveMasDeviceApprovalAsync(login.VerificationUri, login.UserCode, "bob", LocalHomeserver.Password, timeout.Token);
            await using var client = await login.CompleteAsync(storeDirectory: store, deviceDisplayName: "RSMatrix Headless Bot",
                cancellationToken: timeout.Token);
            await approval;

            await Assert.That(client.UsesOAuth).IsTrue();
            await Assert.That(client.CurrentUser.UserId.Full).IsEqualTo("@bob:localhost");
            await client.LogoutAsync(timeout.Token);
        }
        finally
        {
            if (Directory.Exists(store))
                Directory.Delete(store, recursive: true);
        }
    }

    [Test]
    public async Task EncryptionReset_WithMOAuthUia_AndAccountManagementUrls_AgainstMas()
    {
        var oauthUrl = GetOAuthServerUrl();
        var store = NewStore();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var redirectUri = new Uri("http://127.0.0.1:49153/callback");
            using var login = await MatrixClient.StartBrowserLoginAsync(
                oauthUrl, redirectUri, TestClient, register: false, loginHint: "mxid:@carol:localhost",
                cancellationToken: timeout.Token);

            var callbackUri = await DriveMasBrowserConsentAsync(login.Url, redirectUri, "carol", LocalHomeserver.Password, timeout.Token);
            await using var client = await login.CompleteAsync(callbackUri, storeDirectory: store,
                deviceDisplayName: "RSMatrix Reset Test", cancellationToken: timeout.Token);

            var devices = await client.GetDevicesAsync(timeout.Token);
            var thisDevice = devices.Single(d => d.IsCurrent);

            // Verify live MAS account management deep links.
            await Assert.That(client.GetAccountManagementUrl()).IsNotNull();
            var profileUrl = client.GetAccountManagementUrl(AccountManagementAction.Profile);
            await Assert.That(profileUrl?.Query).Contains("action=org.matrix.profile");
            var deleteUrl = client.GetAccountManagementUrl(AccountManagementAction.DeviceDelete, thisDevice.DeviceId);
            await Assert.That(deleteUrl?.Query).Contains("action=org.matrix.device_delete");
            await Assert.That(deleteUrl?.Query).Contains($"device_id={Uri.EscapeDataString(thisDevice.DeviceId)}");

            // Ensure carol has cross-signing keys so resetting them requires m.oauth UIA from Synapse + MAS.
            if (client.EncryptionState == EncryptionState.AccountNotSetUp)
                await client.SetUpEncryptionAsync(timeout.Token);

            var reset = await client.StartEncryptionResetAsync(timeout.Token);
            // If a previous test run within MAS's 10-minute reset window didn't already unlock it, MAS requires browser approval.
            if (reset.ApprovalUrl != null)
            {
                await Assert.That(reset.ApprovalUrl.Query).Contains("action=org.matrix.cross_signing_reset");
                var approvalTask = ApproveMasCrossSigningResetAsync(reset.ApprovalUrl, "carol", LocalHomeserver.Password, timeout.Token);
                var newRecoveryKey = await reset.CompleteAsync(timeout.Token);
                await approvalTask;
                await Assert.That(newRecoveryKey).IsNotEmpty();
            }
            else
            {
                var newRecoveryKey = await reset.CompleteAsync(timeout.Token);
                await Assert.That(newRecoveryKey).IsNotEmpty();
            }

            await Assert.That(client.EncryptionState).IsEqualTo(EncryptionState.Operational);
            await Assert.That(client.HasRecoveryKey).IsTrue();
            await client.LogoutAsync(timeout.Token);
        }
        finally
        {
            if (Directory.Exists(store))
                Directory.Delete(store, recursive: true);
        }
    }

    private static async Task ApproveMasCrossSigningResetAsync(Uri approvalUrl, string username, string password,
        CancellationToken cancellationToken)
    {
        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            UseProxy = false,
            CookieContainer = cookies,
            AllowAutoRedirect = true,
        };
        using var http = new HttpClient(handler);

        var masOrigin = approvalUrl.GetLeftPart(UriPartial.Authority);
        using var loginGet = await http.GetAsync($"{masOrigin}/login", cancellationToken);
        var loginCsrf = ExtractCsrf(await loginGet.Content.ReadAsStringAsync(cancellationToken));
        using var loginPost = await http.PostAsync(loginGet.RequestMessage!.RequestUri, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrf"] = loginCsrf,
            ["username"] = username,
            ["password"] = password,
        }), cancellationToken);
        loginPost.EnsureSuccessStatusCode();

        // MAS's account SPA approves cross-signing reset via the same-origin GraphQL mutation.
        using var viewerReq = new HttpRequestMessage(HttpMethod.Post, $"{masOrigin}/graphql")
        {
            Content = JsonContent.Create(new { query = "{ viewer { ... on User { id } } }" }),
        };
        viewerReq.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var viewerRes = await http.SendAsync(viewerReq, cancellationToken);
        viewerRes.EnsureSuccessStatusCode();
        using var viewerDoc = JsonDocument.Parse(await viewerRes.Content.ReadAsStringAsync(cancellationToken));
        var masUserId = viewerDoc.RootElement.GetProperty("data").GetProperty("viewer").GetProperty("id").GetString()!;

        using var allowReq = new HttpRequestMessage(HttpMethod.Post, $"{masOrigin}/graphql")
        {
            Content = JsonContent.Create(new
            {
                query = "mutation($userId: ID!) { allowUserCrossSigningReset(input: { userId: $userId }) { user { id } } }",
                variables = new { userId = masUserId },
            }),
        };
        allowReq.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var allowRes = await http.SendAsync(allowReq, cancellationToken);
        allowRes.EnsureSuccessStatusCode();
        var allowBody = await allowRes.Content.ReadAsStringAsync(cancellationToken);
        using var allowDoc = JsonDocument.Parse(allowBody);
        if (allowDoc.RootElement.TryGetProperty("errors", out var errors))
            throw new InvalidOperationException($"MAS allowUserCrossSigningReset failed: {errors.GetRawText()}");
    }

    /// <summary>Submits MAS's HTML login and consent forms and returns the final redirect URI sent to <paramref name="redirectUri"/>.</summary>
    private static async Task<Uri> DriveMasBrowserConsentAsync(Uri authorizeUrl, Uri redirectUri, string username,
        string password, CancellationToken cancellationToken)
    {
        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            UseProxy = false,
            CookieContainer = cookies,
            AllowAutoRedirect = false,
        };
        using var http = new HttpClient(handler);

        var (loginUrl, loginHtml) = await GetFollowingMasRedirectsAsync(http, authorizeUrl, redirectUri, cancellationToken);
        var loginCsrf = ExtractCsrf(loginHtml);
        var (consentUrl, consentHtml) = await PostFormFollowingMasRedirectsAsync(http, loginUrl,
            new Dictionary<string, string>
            {
                ["csrf"] = loginCsrf,
                ["username"] = username,
                ["password"] = password,
            }, redirectUri, cancellationToken);

        var consentCsrf = ExtractCsrf(consentHtml);
        using var consentResponse = await http.PostAsync(consentUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrf"] = consentCsrf,
        }), cancellationToken);

        var location = GetRedirectLocation(consentResponse, consentUrl)
            ?? throw new InvalidOperationException($"Expected redirect after MAS consent, got HTTP {(int)consentResponse.StatusCode}.");
        // MAS may redirect through /authorize/complete before landing on our callback URI.
        while (!IsCallbackRedirect(location, redirectUri))
        {
            using var hop = await http.GetAsync(location, cancellationToken);
            location = GetRedirectLocation(hop, location)
                ?? throw new InvalidOperationException($"Expected callback redirect, got HTTP {(int)hop.StatusCode} at {location}.");
        }
        return location;
    }

    private static async Task DriveMasDeviceApprovalAsync(Uri verificationUri, string userCode, string username,
        string password, CancellationToken cancellationToken)
    {
        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            UseProxy = false,
            CookieContainer = cookies,
            AllowAutoRedirect = true,
        };
        using var http = new HttpClient(handler);

        var masOrigin = verificationUri.GetLeftPart(UriPartial.Authority);
        using var loginGet = await http.GetAsync($"{masOrigin}/login", cancellationToken);
        var loginCsrf = ExtractCsrf(await loginGet.Content.ReadAsStringAsync(cancellationToken));
        using var loginPost = await http.PostAsync(loginGet.RequestMessage!.RequestUri, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrf"] = loginCsrf,
            ["username"] = username,
            ["password"] = password,
        }), cancellationToken);
        loginPost.EnsureSuccessStatusCode();

        using var linkGet = await http.GetAsync(verificationUri, cancellationToken);
        var linkCsrf = ExtractCsrf(await linkGet.Content.ReadAsStringAsync(cancellationToken));
        using var codePost = await http.PostAsync(linkGet.RequestMessage!.RequestUri, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrf"] = linkCsrf,
            ["code"] = userCode,
        }), cancellationToken);
        codePost.EnsureSuccessStatusCode();

        var confirmCsrf = ExtractCsrf(await codePost.Content.ReadAsStringAsync(cancellationToken));
        using var confirmPost = await http.PostAsync(codePost.RequestMessage!.RequestUri, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrf"] = confirmCsrf,
            ["confirm_device"] = "on",
            ["action"] = "consent",
        }), cancellationToken);
        confirmPost.EnsureSuccessStatusCode();
    }

    private static async Task<(Uri FinalUrl, string Html)> GetFollowingMasRedirectsAsync(HttpClient http, Uri start,
        Uri callbackUri, CancellationToken cancellationToken)
    {
        var current = start;
        for (var i = 0; i < 10; i++)
        {
            using var res = await http.GetAsync(current, cancellationToken);
            if (GetRedirectLocation(res, current) is { } next && !IsCallbackRedirect(next, callbackUri))
            {
                current = next;
                continue;
            }
            return (current, await res.Content.ReadAsStringAsync(cancellationToken));
        }
        throw new InvalidOperationException("Too many redirects from MAS.");
    }

    private static async Task<(Uri FinalUrl, string Html)> PostFormFollowingMasRedirectsAsync(HttpClient http, Uri target,
        Dictionary<string, string> form, Uri callbackUri, CancellationToken cancellationToken)
    {
        using var res = await http.PostAsync(target, new FormUrlEncodedContent(form), cancellationToken);
        if (GetRedirectLocation(res, target) is { } next && !IsCallbackRedirect(next, callbackUri))
            return await GetFollowingMasRedirectsAsync(http, next, callbackUri, cancellationToken);
        return (target, await res.Content.ReadAsStringAsync(cancellationToken));
    }

    private static Uri? GetRedirectLocation(HttpResponseMessage response, Uri requestUri)
    {
        if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location == null)
            return null;
        return response.Headers.Location.IsAbsoluteUri
            ? response.Headers.Location
            : new Uri(requestUri, response.Headers.Location);
    }

    private static bool IsCallbackRedirect(Uri candidate, Uri redirectUri)
        => candidate.Scheme == redirectUri.Scheme && candidate.Host == redirectUri.Host &&
           candidate.Port == redirectUri.Port && candidate.AbsolutePath == redirectUri.AbsolutePath;

    private static string ExtractCsrf(string html)
    {
        var match = Regex.Match(html, @"name=""csrf""\s+value=""([^""]+)""");
        if (!match.Success)
            throw new InvalidOperationException("Could not find MAS CSRF token in HTML form.");
        return match.Groups[1].Value;
    }
}
