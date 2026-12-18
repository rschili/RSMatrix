using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class OAuthTests
{
    private static readonly OAuthClientInfo TestClient = new("RSMatrix", new Uri("https://github.com/rschili/RSMatrix"));

    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), $"rsmatrix-oauth-{Guid.NewGuid():N}");

    [Test]
    public async Task GetAuthOptions_DetectsOAuthAndLegacySeparately()
    {
        using var oauthOnly = new OAuthFakeServer { SupportsPassword = false };
        var oauthOptions = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
            "https://matrix.example.org", NullLogger.Instance, new HttpClient(oauthOnly, disposeHandler: false), CancellationToken.None);

        await Assert.That(oauthOptions.Homeserver).IsEqualTo(new Uri("https://matrix.example.org"));
        await Assert.That(oauthOptions.SupportsBrowserLogin).IsTrue();
        await Assert.That(oauthOptions.SupportsBrowserAccountCreation).IsTrue();
        await Assert.That(oauthOptions.SupportsDeviceLogin).IsTrue();
        await Assert.That(oauthOptions.SupportsPasswordLogin).IsFalse();

        using var legacyOnly = new OAuthFakeServer { SupportsOAuth = false, SupportsPassword = true };
        var legacyOptions = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
            "https://matrix.example.org", NullLogger.Instance, new HttpClient(legacyOnly, disposeHandler: false), CancellationToken.None);

        await Assert.That(legacyOptions.SupportsBrowserLogin).IsFalse();
        await Assert.That(legacyOptions.SupportsBrowserAccountCreation).IsFalse();
        await Assert.That(legacyOptions.SupportsDeviceLogin).IsFalse();
        await Assert.That(legacyOptions.SupportsPasswordLogin).IsTrue();

        // Older servers returning 400 M_UNRECOGNIZED for /auth_metadata are still detected as legacy.
        using var oldLegacy = new OAuthFakeServer { AuthMetadataStatus = HttpStatusCode.BadRequest, SupportsOAuth = false, SupportsPassword = true };
        var oldOptions = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
            "https://matrix.example.org", NullLogger.Instance, new HttpClient(oldLegacy, disposeHandler: false), CancellationToken.None);
        await Assert.That(oldOptions.SupportsBrowserLogin).IsFalse();
        await Assert.That(oldOptions.SupportsPasswordLogin).IsTrue();

        // OAuth-only servers returning 403 M_FORBIDDEN on disabled /login still report OAuth options.
        using var forbiddenLegacy = new OAuthFakeServer { SupportsPassword = false, DisabledLoginStatus = HttpStatusCode.Forbidden };
        var forbiddenOptions = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
            "https://matrix.example.org", NullLogger.Instance, new HttpClient(forbiddenLegacy, disposeHandler: false), CancellationToken.None);
        await Assert.That(forbiddenOptions.SupportsBrowserLogin).IsTrue();
        await Assert.That(forbiddenOptions.SupportsPasswordLogin).IsFalse();
    }

    [Test]
    public async Task Login_WhenAuthMetadataReturnsForbiddenOrHtml_FallsBackToInAppAccountManagement()
    {
        foreach (var (status, body) in new[]
        {
            (HttpStatusCode.Forbidden, """{"errcode":"M_FORBIDDEN","error":"blocked"}"""),
            (HttpStatusCode.OK, "<html>not json</html>"),
        })
        {
            using var server = new OAuthFakeServer
            {
                SupportsOAuth = false,
                SupportsPassword = true,
                AuthMetadataStatus = status,
                AuthMetadataRawBody = body,
            };
            await using var client = await MatrixClient.LoginWithHttpClientAsync(
                "@alice:example.org", "secret", CancellationToken.None, "LEGACYDEV01", null, null, new Uri("https://matrix.example.org"),
                NullLogger.Instance, null, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask);
            await Assert.That(client.ManagesAccountInBrowser).IsFalse();
        }
    }

    [Test]
    public async Task BrowserLogin_WhenStoreIsLocked_RevokesObtainedOAuthSession()
    {
        var directory = NewDirectory();
        try
        {
            using var heldLock = SessionStore.Open(directory, "@alice:example.org");
            using var server = new OAuthFakeServer();
            var redirectUri = new Uri("http://127.0.0.1:54321/callback");
            using var login = await MatrixClient.StartBrowserLoginWithHttpClientAsync(
                "https://matrix.example.org", redirectUri, TestClient, createAccount: false, loginHint: null,
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);

            var query = ParseQuery(login.Url.Query);
            var callback = new Uri($"http://127.0.0.1:54321/callback?code=auth-code-1&state={query["state"]}");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                login.CompleteAsync(callback, storeDirectory: directory, cancellationToken: CancellationToken.None));
            await Assert.That(server.RevocationCount).IsEqualTo(1);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task BrowserLogin_LoopbackFlow_RegistersPortlessUri_VerifiesPkce_AndPersistsOAuthSession()
    {
        var directory = NewDirectory();
        try
        {
            using var server = new OAuthFakeServer();
            var redirectUri = new Uri("http://127.0.0.1:54321/callback");
            using var login = await MatrixClient.StartBrowserLoginWithHttpClientAsync(
                "https://matrix.example.org", redirectUri, TestClient, createAccount: true, loginHint: "mxid:@alice:example.org",
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);

            // Registration must strip the port for loopback URIs per RFC 8252.
            using var regDoc = JsonDocument.Parse(server.LastRegistrationBody!);
            await Assert.That(regDoc.RootElement.GetProperty("application_type").GetString()).IsEqualTo("native");
            await Assert.That(regDoc.RootElement.GetProperty("token_endpoint_auth_method").GetString()).IsEqualTo("none");
            await Assert.That(regDoc.RootElement.GetProperty("redirect_uris")[0].GetString()).IsEqualTo("http://127.0.0.1/callback");

            // Authorization URL must keep the exact bound port, PKCE S256, query response_mode, prompt=create, login_hint.
            var query = ParseQuery(login.Url.Query);
            await Assert.That(query["response_type"]).IsEqualTo("code");
            await Assert.That(query["client_id"]).IsEqualTo("client-1");
            await Assert.That(query["redirect_uri"]).IsEqualTo("http://127.0.0.1:54321/callback");
            await Assert.That(query["response_mode"]).IsEqualTo("query");
            await Assert.That(query["code_challenge_method"]).IsEqualTo("S256");
            await Assert.That(query["prompt"]).IsEqualTo("create");
            await Assert.That(query["login_hint"]).IsEqualTo("mxid:@alice:example.org");
            await Assert.That(query["scope"]).StartsWith("urn:matrix:client:api:* urn:matrix:client:device:");
            var expectedDeviceId = query["scope"].Split("urn:matrix:client:device:")[1];
            await Assert.That(expectedDeviceId.Length).IsGreaterThanOrEqualTo(10);

            var callbackUri = new Uri($"http://127.0.0.1:54321/callback?state={Uri.EscapeDataString(query["state"])}&code=auth-code-1#");
            await using var client = await login.CompleteAsync(callbackUri, deviceDisplayName: "My Laptop", storeDirectory: directory);

            await Assert.That(client.UsesOAuth).IsTrue();
            await Assert.That(client.CurrentUser.UserId.Full).IsEqualTo("@alice:example.org");
            await Assert.That(server.LastDeviceDisplayName).IsEqualTo("My Laptop");

            // Verify PKCE verifier hashes to the challenge sent in the authorization URL.
            var tokenForm = ParseQuery(server.LastTokenFormBody!);
            await Assert.That(tokenForm["grant_type"]).IsEqualTo("authorization_code");
            await Assert.That(tokenForm["code"]).IsEqualTo("auth-code-1");
            await Assert.That(tokenForm["redirect_uri"]).IsEqualTo("http://127.0.0.1:54321/callback");
            var verifierHash = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(tokenForm["code_verifier"])))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            await Assert.That(verifierHash).IsEqualTo(query["code_challenge"]);

            // Verify session.json persisted OAuth metadata and refresh token.
            var stored = SessionStore.Read(directory, "@alice:example.org")!;
            await Assert.That(stored.OAuth).IsEqualTo(new OAuthSession
            {
                ClientId = "client-1",
                TokenEndpoint = "https://auth.example.org/oauth2/token",
                RevocationEndpoint = "https://auth.example.org/oauth2/revoke",
                RefreshToken = "oauth-refresh-1",
            });

            // Logout must revoke the refresh token via RFC 7009 revocation endpoint, not legacy /logout.
            await client.LogoutAsync();
            await Assert.That(server.RevocationCount).IsEqualTo(1);
            await Assert.That(server.LegacyLogoutCount).IsEqualTo(0);
            var revocationForm = ParseQuery(server.LastRevocationFormBody!);
            await Assert.That(revocationForm["token"]).IsEqualTo("oauth-refresh-1");
            await Assert.That(revocationForm["token_type_hint"]).IsEqualTo("refresh_token");
            await Assert.That(SessionStore.Read(directory, "@alice:example.org")).IsNull();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task BrowserLogin_HttpsRedirect_UsesWebFragmentMode()
    {
        using var server = new OAuthFakeServer();
        var redirectUri = new Uri("https://app.example.org/callback");
        using var login = await MatrixClient.StartBrowserLoginWithHttpClientAsync(
            "https://matrix.example.org", redirectUri, TestClient, createAccount: false, loginHint: null,
            NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);

        using var regDoc = JsonDocument.Parse(server.LastRegistrationBody!);
        await Assert.That(regDoc.RootElement.GetProperty("application_type").GetString()).IsEqualTo("web");

        var query = ParseQuery(login.Url.Query);
        await Assert.That(query["response_mode"]).IsEqualTo("fragment");
        await Assert.That(query.ContainsKey("prompt")).IsFalse();

        var callbackUri = new Uri($"https://app.example.org/callback#state={Uri.EscapeDataString(query["state"])}&code=frag-code");
        await using var client = await login.CompleteAsync(callbackUri);
        await Assert.That(client.UsesOAuth).IsTrue();
    }

    [Test]
    public async Task BrowserLogin_RejectsMismatchedState_AndOAuthErrors()
    {
        using var server = new OAuthFakeServer();
        using var login1 = await MatrixClient.StartBrowserLoginWithHttpClientAsync(
            "https://matrix.example.org", new Uri("http://127.0.0.1:50000/callback"), TestClient, createAccount: false, loginHint: null,
            NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            login1.CompleteAsync(new Uri("http://127.0.0.1:50000/callback?state=wrong-state&code=abc")));

        using var login2 = await MatrixClient.StartBrowserLoginWithHttpClientAsync(
            "https://matrix.example.org", new Uri("http://127.0.0.1:50000/callback"), TestClient, createAccount: false, loginHint: null,
            NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);
        var state = ParseQuery(login2.Url.Query)["state"];

        var err = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            login2.CompleteAsync(new Uri($"http://127.0.0.1:50000/callback?state={state}&error=access_denied&error_description=User+cancelled")));
        await Assert.That(err!.Message).Contains("access_denied");
    }

    [Test]
    public async Task DeviceLogin_PollsPendingAndSlowDown_ThenCompletes()
    {
        using var server = new OAuthFakeServer { DevicePendingPolls = 1, DeviceSlowDownPolls = 1 };
        var delays = new List<TimeSpan>();
        using var login = await MatrixClient.StartDeviceLoginWithHttpClientAsync(
            "https://matrix.example.org", TestClient, NullLogger.Instance,
            new HttpClient(server, disposeHandler: false), (delay, _) => { delays.Add(delay); return Task.CompletedTask; },
            CancellationToken.None);

        await Assert.That(login.VerificationUri).IsEqualTo(new Uri("https://auth.example.org/link"));
        await Assert.That(login.UserCode).IsEqualTo("WDJB-MJHT");

        await using var client = await login.CompleteAsync(deviceDisplayName: "Headless Bot");
        await Assert.That(client.UsesOAuth).IsTrue();
        await Assert.That(server.LastDeviceDisplayName).IsEqualTo("Headless Bot");
        // Initial interval 5s, pending keeps 5s, slow_down bumps to 10s.
        await Assert.That(delays).IsEquivalentTo([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)]);
    }

    [Test]
    public async Task OAuthResume_RefreshesExpiredAccessToken_AndHandlesInvalidGrant()
    {
        var directory = NewDirectory();
        try
        {
            using (var store = SessionStore.Open(directory, "@alice:example.org"))
            {
                store.Save(new SessionData
                {
                    UserId = "@alice:example.org",
                    DeviceId = "OAUTHDEV01",
                    Homeserver = "https://matrix.example.org",
                    AccessToken = "oauth-expired",
                    SyncToken = "batch-1",
                    OAuth = new OAuthSession
                    {
                        ClientId = "client-1",
                        TokenEndpoint = "https://auth.example.org/oauth2/token",
                        RevocationEndpoint = "https://auth.example.org/oauth2/revoke",
                        RefreshToken = "oauth-refresh-1",
                    },
                });
            }

            using var server = new OAuthFakeServer { ValidAccessToken = "oauth-access-2" };
            var session = MatrixClient.GetStoredSession(directory, "@alice:example.org")!;
            await using var client = await MatrixClient.ResumeWithHttpClientAsync(
                session, CancellationToken.None, password: null, NullLogger.Instance, null,
                new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask);

            await Assert.That(client.UsesOAuth).IsTrue();
            await Assert.That(server.OAuthRefreshCount).IsEqualTo(1);
            var saved = SessionStore.Read(directory, "@alice:example.org")!;
            await Assert.That(saved.AccessToken).IsEqualTo("oauth-access-2");
            await Assert.That(saved.OAuth!.RefreshToken).IsEqualTo("oauth-refresh-2");
            await client.DisposeAsync();

            // When the OAuth server rejects the refresh token with 400 invalid_grant, ResumeAsync deletes the store and throws SessionEndedException.
            using var deadServer = new OAuthFakeServer
            {
                ValidAccessToken = "some-other-token",
                FailOAuthRefresh = (HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"revoked"}"""),
            };
            var session2 = MatrixClient.GetStoredSession(directory, "@alice:example.org")!;
            await Assert.ThrowsAsync<SessionEndedException>(() => MatrixClient.ResumeWithHttpClientAsync(
                session2, CancellationToken.None, password: null, NullLogger.Instance, null,
                new HttpClient(deadServer, disposeHandler: false), (_, _) => Task.CompletedTask));
            await Assert.That(SessionStore.Read(directory, "@alice:example.org")).IsNull();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Discovery_RejectsHttpOAuthEndpoints_OnHttpsHomeserver()
    {
        using var server = new OAuthFakeServer { AuthBaseUrl = "http://auth.example.org" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => MatrixClient.GetAuthOptionsWithHttpClientAsync(
            "https://matrix.example.org", NullLogger.Instance, new HttpClient(server, disposeHandler: false), CancellationToken.None));
    }

    [Test]
    public async Task GetAccountManagementUrl_AddsListedActions_AndFallsBackToTheAccountPage()
    {
        var metadata = new OAuthServerMetadata
        {
            AccountManagementUri = "https://auth.example.org/account/?from=app",
            AccountManagementActionsSupported = ["org.matrix.profile", "org.matrix.device_view", "org.matrix.device_delete"],
        };

        await Assert.That(OAuthHelper.BuildAccountManagementUrl(metadata, null, null))
            .IsEqualTo(new Uri("https://auth.example.org/account/?from=app"));
        await Assert.That(OAuthHelper.BuildAccountManagementUrl(metadata, AccountManagementAction.Profile, null))
            .IsEqualTo(new Uri("https://auth.example.org/account/?from=app&action=org.matrix.profile"));
        await Assert.That(OAuthHelper.BuildAccountManagementUrl(metadata, AccountManagementAction.DeviceView, "DEV 1"))
            .IsEqualTo(new Uri("https://auth.example.org/account/?from=app&action=org.matrix.device_view&device_id=DEV%201"));
        await Assert.That(OAuthHelper.BuildAccountManagementUrl(metadata, AccountManagementAction.DeviceDelete, "DEV1"))
            .IsEqualTo(new Uri("https://auth.example.org/account/?from=app&action=org.matrix.device_delete&device_id=DEV1"));

        // Actions the server doesn't list open the account page itself.
        await Assert.That(OAuthHelper.BuildAccountManagementUrl(metadata, AccountManagementAction.AccountDeactivate, null))
            .IsEqualTo(new Uri("https://auth.example.org/account/?from=app"));
        var withoutActions = new OAuthServerMetadata { AccountManagementUri = "https://auth.example.org/account/" };
        await Assert.That(OAuthHelper.BuildAccountManagementUrl(withoutActions, AccountManagementAction.CrossSigningReset, null))
            .IsEqualTo(new Uri("https://auth.example.org/account/"));

        await Assert.That(() => OAuthHelper.BuildAccountManagementUrl(metadata, AccountManagementAction.DeviceView, null))
            .Throws<ArgumentException>();
        await Assert.That(() => OAuthHelper.BuildAccountManagementUrl(metadata, AccountManagementAction.DeviceDelete, " "))
            .Throws<ArgumentException>();

        // Without an account page there is nothing to open.
        await Assert.That(OAuthHelper.BuildAccountManagementUrl(null, AccountManagementAction.Profile, null)).IsNull();
        await Assert.That(OAuthHelper.BuildAccountManagementUrl(new OAuthServerMetadata(), null, null)).IsNull();

        // No explicit default port :443 in the returned address.
        var profileUrl = OAuthHelper.BuildAccountManagementUrl(metadata, AccountManagementAction.Profile, null)!;
        await Assert.That(profileUrl.OriginalString).IsEqualTo("https://auth.example.org/account/?from=app&action=org.matrix.profile");
    }

    [Test]
    public async Task BrowserLogin_CustomScheme_AutoPrefixesLoginHint_AndValidatesClientInfo()
    {
        using var server = new OAuthFakeServer();
        var customUri = new Uri("com.example.app:/callback");
        using var login = await MatrixClient.StartBrowserLoginWithHttpClientAsync(
            "https://matrix.example.org", customUri, TestClient, createAccount: false, loginHint: "@alice:example.org",
            NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);

        using var regDoc = JsonDocument.Parse(server.LastRegistrationBody!);
        await Assert.That(regDoc.RootElement.GetProperty("application_type").GetString()).IsEqualTo("native");
        await Assert.That(regDoc.RootElement.GetProperty("redirect_uris")[0].GetString()).IsEqualTo("com.example.app:/callback");
        var query = ParseQuery(login.Url.Query);
        await Assert.That(query["response_mode"]).IsEqualTo("query");
        await Assert.That(query["login_hint"]).IsEqualTo("mxid:@alice:example.org");

        // Invalid client info and redirect URIs are rejected before hitting the network.
        await Assert.ThrowsAsync<ArgumentException>(() => MatrixClient.StartBrowserLoginWithHttpClientAsync(
            "https://matrix.example.org", customUri, new OAuthClientInfo("App", new Uri("http://insecure.example.org")),
            false, null, NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => MatrixClient.StartBrowserLoginWithHttpClientAsync(
            "https://matrix.example.org", new Uri("http://example.org/callback"), TestClient,
            false, null, NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => MatrixClient.StartBrowserLoginWithHttpClientAsync(
            "https://matrix.example.org", new Uri("com.example.app://host/callback"), TestClient,
            false, null, NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None));
    }

    [Test]
    public async Task DeviceLogin_HandlesDeniedExpiredAndTransientNetworkError()
    {
        // Survives transient HttpRequestException during polling.
        using (var server = new OAuthFakeServer { DeviceNetworkErrorPolls = 1 })
        {
            using var login = await MatrixClient.StartDeviceLoginWithHttpClientAsync(
                "https://matrix.example.org", TestClient, NullLogger.Instance,
                new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);
            await using var client = await login.CompleteAsync();
            await Assert.That(client.UsesOAuth).IsTrue();
        }

        // access_denied fails cleanly.
        using (var denied = new OAuthFakeServer { DeviceTerminalError = "access_denied" })
        {
            using var login = await MatrixClient.StartDeviceLoginWithHttpClientAsync(
                "https://matrix.example.org", TestClient, NullLogger.Instance,
                new HttpClient(denied, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => login.CompleteAsync());
            await Assert.That(ex!.Message).Contains("denied");
        }

        // expired_token throws TimeoutException.
        using (var expired = new OAuthFakeServer { DeviceTerminalError = "expired_token" })
        {
            using var login = await MatrixClient.StartDeviceLoginWithHttpClientAsync(
                "https://matrix.example.org", TestClient, NullLogger.Instance,
                new HttpClient(expired, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);
            await Assert.ThrowsAsync<TimeoutException>(() => login.CompleteAsync());
        }
    }

    [Test]
    public async Task OAuthClient_FollowsServerCapabilities_GuardsPasswordMethods_AndLogsOutWithoutRevocationEndpoint()
    {
        var directory = NewDirectory();
        try
        {
            using var server = new OAuthFakeServer { IncludeRevocationEndpoint = false };
            await using var client = await LoginOAuthClientAsync(server, directory);

            await Assert.That(client.ManagesAccountInBrowser).IsTrue();
            await Assert.That(client.Capabilities.ChangePassword).IsFalse();
            await Assert.That(client.Capabilities.ChangeContactAddresses).IsFalse();

            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResetEncryptionAsync("pw"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.DeleteDeviceAsync("OTHER", "pw"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ChangePasswordAsync("old", "new"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartAddEmailAsync("a@example.org"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.RemoveContactAddressAsync(
                new ContactAddress(ContactKind.Email, "a@example.org", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.DeactivateAccountAsync("pw"));

            // Logout succeeds and clears local store even when the server omitted revocation_endpoint.
            await client.LogoutAsync();
            await Assert.That(server.RevocationCount).IsEqualTo(0);
            await Assert.That(SessionStore.Read(directory, "@alice:example.org")).IsNull();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task PasswordLogin_OnOAuthServer_RevokesStoredOAuthSession_AndManagesAccountInBrowser()
    {
        var directory = NewDirectory();
        try
        {
            using var server = new OAuthFakeServer { SupportsPassword = true };
            await using (var oauthClient = await LoginOAuthClientAsync(server, directory))
            {
                await Assert.That(oauthClient.UsesOAuth).IsTrue();
            }

            // Now log in with password on the same dual-mode server using the same store directory.
            await using var passwordClient = await MatrixClient.LoginWithHttpClientAsync(
                "@alice:example.org", "secret", CancellationToken.None, deviceId: null, deviceDisplayName: null,
                storeDirectory: directory, homeserver: new Uri("https://matrix.example.org"), NullLogger.Instance,
                recoveryKey: null, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask);

            await Assert.That(passwordClient.UsesOAuth).IsFalse();
            await Assert.That(server.RevocationCount).IsEqualTo(1);
            await Assert.That(server.LegacyLogoutCount).IsEqualTo(0);

            // Signed in with a password, but the server still manages the account in the browser.
            await Assert.That(passwordClient.ManagesAccountInBrowser).IsTrue();
            await Assert.That(passwordClient.GetAccountManagementUrl(AccountManagementAction.DeviceDelete, "OTHER"))
                .IsEqualTo(new Uri("https://auth.example.org/account/?action=org.matrix.device_delete&device_id=OTHER"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => passwordClient.DeleteDeviceAsync("OTHER", "secret"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => passwordClient.ResetEncryptionAsync("secret"));
            await Assert.That(SessionStore.Read(directory, "@alice:example.org")!.OAuth).IsNull();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task StartEncryptionReset_PollsMOAuthUia_AndCompletes()
    {
        var directory = NewDirectory();
        try
        {
            using var server = new OAuthFakeServer { SigningUploadPendingPolls = 2, SigningUploadUiaStage = "m.oauth" };
            await using var client = await LoginOAuthClientAsync(server, directory);

            await Assert.That(client.GetAccountManagementUrl(AccountManagementAction.Profile))
                .IsEqualTo(new Uri("https://auth.example.org/account/?action=org.matrix.profile"));

            var reset = await client.StartEncryptionResetAsync();
            await Assert.That(reset.ApprovalUrl).IsEqualTo(new Uri("https://auth.example.org/account/?action=org.matrix.cross_signing_reset"));

            var recoveryKey = await reset.CompleteAsync();
            await Assert.That(recoveryKey).IsNotEmpty();
            await Assert.ThrowsAsync<InvalidOperationException>(() => reset.CompleteAsync());
            await Assert.That(client.EncryptionState).IsEqualTo(EncryptionState.Operational);
            await Assert.That(client.HasRecoveryKey).IsTrue();
            // 1 initial attempt + 2 pending polls + 1 succeeding poll.
            await Assert.That(server.SigningUploadAttempts).IsEqualTo(4);
            await Assert.That(server.LastSigningUploadAuthSession).IsEqualTo("uia-session-1");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task StartEncryptionReset_SupportsLegacyCrossSigningResetStage_AndImmediateSuccess()
    {
        var directory = NewDirectory();
        try
        {
            using var server = new OAuthFakeServer
            {
                SigningUploadPendingPolls = 1,
                SigningUploadUiaStage = "org.matrix.cross_signing_reset",
            };
            await using var client = await LoginOAuthClientAsync(server, directory);

            var reset = await client.StartEncryptionResetAsync();
            await Assert.That(reset.ApprovalUrl).IsEqualTo(new Uri("https://auth.example.org/account/?action=org.matrix.cross_signing_reset"));
            var key = await reset.CompleteAsync();
            await Assert.That(key).IsNotEmpty();

            // When the server accepts the keys right away, the reset is finished before the handle comes back.
            server.SigningUploadRequiresUia = false;
            var defaultKeyWritesBefore = server.DefaultKeyWrites;
            var immediate = await client.StartEncryptionResetAsync();
            await Assert.That(immediate.ApprovalUrl).IsNull();
            await Assert.That(server.DefaultKeyWrites).IsEqualTo(defaultKeyWritesBefore + 1);
            var immediateKey = await immediate.CompleteAsync();
            await Assert.That(immediateKey).IsNotEqualTo(key);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task StartEncryptionReset_PasswordOnlyUia_ThrowsClearError()
    {
        var directory = NewDirectory();
        try
        {
            using var server = new OAuthFakeServer { SigningUploadUiaStage = "m.login.password" };
            await using var client = await LoginOAuthClientAsync(server, directory);

            var err = await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartEncryptionResetAsync());
            await Assert.That(err!.Message).Contains("ResetEncryptionAsync");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task StartEncryptionReset_SupportsCancellationAndTimeout()
    {
        var directory = NewDirectory();
        try
        {
            using var server = new OAuthFakeServer { SigningUploadPendingPolls = 1000, SigningUploadUiaStage = "m.oauth" };
            await using var client = await LoginOAuthClientAsync(server, directory);

            var cancelledReset = await client.StartEncryptionResetAsync();
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => cancelledReset.CompleteAsync(cts.Token));
            }

            // With mock zero-delay polling, exceeding the poll attempt cap throws TimeoutException.
            var timedOutReset = await client.StartEncryptionResetAsync();
            await Assert.ThrowsAsync<TimeoutException>(() => timedOutReset.CompleteAsync());
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<MatrixClient> LoginOAuthClientAsync(OAuthFakeServer server, string storeDirectory)
    {
        var redirectUri = new Uri("http://127.0.0.1:54321/callback");
        using var login = await MatrixClient.StartBrowserLoginWithHttpClientAsync(
            "https://matrix.example.org", redirectUri, TestClient, createAccount: false, loginHint: null,
            NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask, CancellationToken.None);
        var state = ParseQuery(login.Url.Query)["state"];
        return await login.CompleteAsync(new Uri($"http://127.0.0.1:54321/callback?state={Uri.EscapeDataString(state)}&code=code-1"),
            storeDirectory: storeDirectory);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?', '#').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            result[Uri.UnescapeDataString(part[..idx].Replace('+', ' '))] =
                Uri.UnescapeDataString(part[(idx + 1)..].Replace('+', ' '));
        }
        return result;
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class OAuthFakeServer : HttpMessageHandler
    {
        public bool SupportsOAuth { get; set; } = true;
        public HttpStatusCode AuthMetadataStatus { get; set; } = HttpStatusCode.NotFound;
        public string? AuthMetadataRawBody { get; set; }
        public HttpStatusCode DisabledLoginStatus { get; set; } = HttpStatusCode.NotFound;
        public bool IncludeRevocationEndpoint { get; set; } = true;
        public bool SupportsPassword { get; set; } = false;
        public string AuthBaseUrl { get; set; } = "https://auth.example.org";
        public string ValidAccessToken { get; set; } = "oauth-access-1";
        public int DevicePendingPolls { get; set; }
        public int DeviceSlowDownPolls { get; set; }
        public int DeviceNetworkErrorPolls { get; set; }
        public string? DeviceTerminalError { get; set; }
        public (HttpStatusCode Status, string Body)? FailOAuthRefresh { get; set; }
        public bool SigningUploadRequiresUia { get; set; } = true;
        public string SigningUploadUiaStage { get; set; } = "m.oauth";
        public int SigningUploadPendingPolls { get; set; }

        public string? LastRegistrationBody { get; private set; }
        public string? LastTokenFormBody { get; private set; }
        public string? LastRevocationFormBody { get; private set; }
        public string? LastDeviceDisplayName { get; private set; }
        public string? LastSigningUploadAuthSession { get; private set; }
        public int SigningUploadAttempts { get; private set; }
        public int DefaultKeyWrites { get; private set; }
        public int RevocationCount { get; private set; }
        public int LegacyLogoutCount { get; private set; }
        public int OAuthRefreshCount { get; private set; }

        private int _devicePolls;
        private int _signingPollsForSession;
        private string? _uploadedDeviceKeys;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;

            if (path == "/_matrix/client/v1/auth_metadata")
            {
                if (AuthMetadataRawBody != null)
                    return new HttpResponseMessage(AuthMetadataStatus) { Content = new StringContent(AuthMetadataRawBody, Encoding.UTF8, "text/html") };
                if (!SupportsOAuth)
                    return Json("""{"errcode":"M_UNRECOGNIZED","error":"not supported"}""", AuthMetadataStatus);
                var revocationLine = IncludeRevocationEndpoint
                    ? $"\"revocation_endpoint\": \"{AuthBaseUrl}/oauth2/revoke\","
                    : "";
                return Json($$"""
                    {
                      "issuer": "{{AuthBaseUrl}}/",
                      "authorization_endpoint": "{{AuthBaseUrl}}/authorize",
                      "token_endpoint": "{{AuthBaseUrl}}/oauth2/token",
                      {{revocationLine}}
                      "registration_endpoint": "{{AuthBaseUrl}}/oauth2/registration",
                      "device_authorization_endpoint": "{{AuthBaseUrl}}/oauth2/device",
                      "account_management_uri": "{{AuthBaseUrl}}/account/",
                      "account_management_actions_supported": ["org.matrix.profile", "org.matrix.device_delete"],
                      "response_types_supported": ["code"],
                      "grant_types_supported": ["authorization_code", "refresh_token", "urn:ietf:params:oauth:grant-type:device_code"],
                      "response_modes_supported": ["query", "fragment"],
                      "code_challenge_methods_supported": ["S256"],
                      "prompt_values_supported": ["login", "create"]
                    }
                    """);
            }

            if (path == "/_matrix/client/v3/login" && request.Method == HttpMethod.Get)
            {
                if (!SupportsPassword)
                {
                    var errcode = DisabledLoginStatus == HttpStatusCode.Forbidden ? "M_FORBIDDEN" : "M_UNRECOGNIZED";
                    return Json($$"""{"errcode":"{{errcode}}","error":"legacy disabled"}""", DisabledLoginStatus);
                }
                return Json("""{"flows":[{"type":"m.login.password"}]}""");
            }

            if (path == "/_matrix/client/v3/login" && request.Method == HttpMethod.Post)
            {
                ValidAccessToken = "legacy-access-1";
                return Json("""{"user_id":"@alice:example.org","device_id":"LEGACYDEV01","access_token":"legacy-access-1"}""");
            }

            if (path == "/oauth2/registration")
            {
                LastRegistrationBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return Json("""{"client_id":"client-1"}""", HttpStatusCode.Created);
            }

            if (path == "/oauth2/device")
            {
                return Json($$"""
                    {
                      "device_code": "dev-code-1",
                      "user_code": "WDJB-MJHT",
                      "verification_uri": "{{AuthBaseUrl}}/link",
                      "expires_in": 600,
                      "interval": 5
                    }
                    """);
            }

            if (path == "/oauth2/token")
            {
                LastTokenFormBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                var form = ParseQuery(LastTokenFormBody);
                var grant = form["grant_type"];
                if (grant == "authorization_code")
                    return Json($$"""{"access_token":"{{ValidAccessToken}}","token_type":"Bearer","expires_in":300,"refresh_token":"oauth-refresh-1"}""");
                if (grant == "urn:ietf:params:oauth:grant-type:device_code")
                {
                    var poll = _devicePolls++;
                    if (poll < DeviceNetworkErrorPolls)
                        throw new HttpRequestException("Temporary disconnect");
                    if (DeviceTerminalError != null)
                        return Json($$"""{"error":"{{DeviceTerminalError}}"}""", HttpStatusCode.BadRequest);
                    if (poll < DeviceNetworkErrorPolls + DevicePendingPolls)
                        return Json("""{"error":"authorization_pending"}""", HttpStatusCode.BadRequest);
                    if (poll < DeviceNetworkErrorPolls + DevicePendingPolls + DeviceSlowDownPolls)
                        return Json("""{"error":"slow_down"}""", HttpStatusCode.BadRequest);
                    return Json($$"""{"access_token":"{{ValidAccessToken}}","token_type":"Bearer","expires_in":300,"refresh_token":"oauth-refresh-1"}""");
                }
                if (grant == "refresh_token")
                {
                    OAuthRefreshCount++;
                    if (FailOAuthRefresh is { } fail)
                        return Json(fail.Body, fail.Status);
                    return Json($$"""{"access_token":"{{ValidAccessToken}}","token_type":"Bearer","expires_in":300,"refresh_token":"oauth-refresh-2"}""");
                }
            }

            if (path == "/oauth2/revoke")
            {
                LastRevocationFormBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                RevocationCount++;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (path == "/_matrix/client/versions")
                return Json("""{"versions":["v1.19"]}""");

            if (path == "/_matrix/client/v3/logout")
            {
                LegacyLogoutCount++;
                return Json("""{}""");
            }

            if (request.Headers.Authorization?.Parameter != ValidAccessToken)
                return Json("""{"errcode":"M_UNKNOWN_TOKEN","error":"expired"}""", HttpStatusCode.Unauthorized);

            if (path == "/_matrix/client/v3/account/whoami")
                return Json("""{"user_id":"@alice:example.org","device_id":"OAUTHDEV01"}""");
            if (path.StartsWith("/_matrix/client/v3/devices/", StringComparison.Ordinal) && request.Method == HttpMethod.Put)
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                LastDeviceDisplayName = doc.RootElement.GetProperty("display_name").GetString();
                return Json("""{}""");
            }
            if (path == "/_matrix/client/v3/capabilities")
                return Json("""{"capabilities":{"m.change_password":{"enabled":false},"m.3pid_changes":{"enabled":false}}}""");
            if (path == "/_matrix/client/v1/media/config")
                return Json("""{"m.upload.size":1000}""");
            if (path.EndsWith("/filter", StringComparison.Ordinal))
                return Json("""{"filter_id":"f1"}""");
            if (path.Contains("/profile/", StringComparison.Ordinal))
                return Json("""{}""");
            if (path.Contains("/presence/", StringComparison.Ordinal))
                return Json("""{"presence":"online"}""");
            if (path == "/_matrix/client/v3/keys/upload")
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (doc.RootElement.TryGetProperty("device_keys", out var dk))
                    _uploadedDeviceKeys = dk.GetRawText();
                return Json("""{"one_time_key_counts":{"signed_curve25519":50}}""");
            }
            if (path == "/_matrix/client/v3/keys/query")
            {
                var deviceKeys = _uploadedDeviceKeys != null
                    ? $$$"""{"@alice:example.org":{"OAUTHDEV01":{{{_uploadedDeviceKeys}}}}}"""
                    : "{}";
                return Json($$"""{"device_keys":{{deviceKeys}}}""");
            }
            if (path == "/_matrix/client/v3/keys/device_signing/upload")
            {
                SigningUploadAttempts++;
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (!SigningUploadRequiresUia)
                    return Json("""{}""");

                var hasSession = doc.RootElement.TryGetProperty("auth", out var authObj) &&
                    authObj.TryGetProperty("session", out var sess) && sess.GetString() is { Length: > 0 };
                if (hasSession)
                {
                    LastSigningUploadAuthSession = authObj.GetProperty("session").GetString();
                    if (_signingPollsForSession >= SigningUploadPendingPolls)
                    {
                        _signingPollsForSession = 0;
                        return Json("""{}""");
                    }
                    _signingPollsForSession++;
                }
                else
                {
                    _signingPollsForSession = 0;
                }

                if (SigningUploadUiaStage == "m.login.password")
                {
                    return Json("""{"flows":[{"stages":["m.login.password"]}],"session":"uia-session-1"}""", HttpStatusCode.Unauthorized);
                }

                return Json($$"""
                    {
                      "flows": [{"stages": ["{{SigningUploadUiaStage}}"]}],
                      "params": {
                        "{{SigningUploadUiaStage}}": {
                          "url": "{{AuthBaseUrl}}/account/?action=org.matrix.cross_signing_reset"
                        }
                      },
                      "session": "uia-session-1"
                    }
                    """, HttpStatusCode.Unauthorized);
            }
            if (path == "/_matrix/client/v3/room_keys/version" && request.Method == HttpMethod.Post)
                return Json("""{"version":"1"}""");
            if (path == "/_matrix/client/v3/keys/signatures/upload")
                return Json("""{"failures":{}}""");
            if (path.Contains("/account_data/", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Get)
                    return Json("""{"errcode":"M_NOT_FOUND","error":"not found"}""", HttpStatusCode.NotFound);
                if (path.EndsWith("/m.secret_storage.default_key", StringComparison.Ordinal))
                    DefaultKeyWrites++;
                return Json("""{}""");
            }
            if (path == "/_matrix/client/v3/sync")
            {
                if (uri.Query.Contains("timeout=60000", StringComparison.Ordinal))
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                return Json("""{"next_batch":"batch-2"}""");
            }

            return Json("""{}""");
        }
    }
}
