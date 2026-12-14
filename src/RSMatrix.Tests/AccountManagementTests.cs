using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class AccountManagementTests
{
    private const string PasswordChallenge = """{"session":"uia-session","flows":[{"stages":["m.login.password"]}],"params":{}}""";
    private const string EmailChallenge = """{"session":"email-uia-session","flows":[{"stages":["m.login.email.identity"]}],"params":{}}""";

    [Test]
    public async Task ChangeContactAddressesCapability_DefaultsToTrue_AndRespectsServerFlag()
    {
        using var defaultContext = new MatrixTestContext();
        await Assert.That(defaultContext.Client.Capabilities.ChangeContactAddresses).IsTrue();

        var disabledCapabilities = new Capabilities { ThreePidChanges = new BooleanCapability { Enabled = false } };
        using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(MatrixTestContext.Json("{}"))));
        var parameters = new HttpClientParameters(http, "https://example.org", "token", NullLogger.Instance, CancellationToken.None);
        UserId.TryParse("@bot:example.org", out var botId);
        await using var client = MatrixClient.CreateForTesting(parameters, botId!, "BOT", capabilities: disabledCapabilities);

        await Assert.That(client.Capabilities.ChangeContactAddresses).IsFalse();
    }

    [Test]
    public async Task GetContactAddresses_ReturnsEmailsPhonesAndUnknownMedia()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""
            {"threepids":[
              {"medium":"email","address":"alice@example.org","validated_at":1000,"added_at":2000},
              {"medium":"msisdn","address":"447700900000","validated_at":3000,"added_at":4000},
              {"medium":"custom","address":"abc","validated_at":5000,"added_at":6000}
            ]}
            """));

        var addresses = await context.Client.GetContactAddressesAsync();

        await Assert.That(addresses.Count).IsEqualTo(3);
        await Assert.That(addresses[0]).IsEqualTo(new ContactAddress(
            ContactKind.Email, "alice@example.org",
            DateTimeOffset.FromUnixTimeMilliseconds(1000), DateTimeOffset.FromUnixTimeMilliseconds(2000)));
        await Assert.That(addresses[1].Kind).IsEqualTo(ContactKind.Phone);
        await Assert.That(addresses[1].Address).IsEqualTo("447700900000");
        await Assert.That(addresses[2].Kind).IsEqualTo(ContactKind.Other);
        await Assert.That(addresses[2].Medium).IsEqualTo("custom");
    }

    [Test]
    public async Task AddEmail_RequestsToken_ResendsWithIncrementedAttempt_AndCompletesWithPasswordUia()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            if (path == "/_matrix/client/v3/account/3pid/email/requestToken")
                return Task.FromResult(MatrixTestContext.Json("""{"sid":"sid-1"}"""));
            if (path == "/_matrix/client/v3/account/3pid/add")
                return Task.FromResult(context.Requests[^1].Body.Contains("\"auth\"")
                    ? MatrixTestContext.Json("{}")
                    : MatrixTestContext.Json(PasswordChallenge, HttpStatusCode.Unauthorized));
            throw new InvalidOperationException($"Unexpected {path}");
        };

        var verification = await context.Client.StartAddEmailAsync(" alice@example.org ");
        await Assert.That(verification.Email).IsEqualTo("alice@example.org");
        await Assert.That(verification.RequiresCode).IsFalse();

        await verification.ResendAsync();
        await verification.CompleteAsync("secret");

        await Assert.That(context.Requests.Count).IsEqualTo(4);

        using var firstReq = JsonDocument.Parse(context.Requests[0].Body);
        using var secondReq = JsonDocument.Parse(context.Requests[1].Body);
        var secret1 = firstReq.RootElement.GetProperty("client_secret").GetString();
        var secret2 = secondReq.RootElement.GetProperty("client_secret").GetString();
        await Assert.That(secret1).IsNotNull().And.IsNotEmpty();
        await Assert.That(secret2).IsEqualTo(secret1);
        await Assert.That(firstReq.RootElement.GetProperty("email").GetString()).IsEqualTo("alice@example.org");
        await Assert.That(firstReq.RootElement.GetProperty("send_attempt").GetInt32()).IsEqualTo(1);
        await Assert.That(secondReq.RootElement.GetProperty("send_attempt").GetInt32()).IsEqualTo(2);

        using var addReq = JsonDocument.Parse(context.Requests[3].Body);
        await Assert.That(addReq.RootElement.GetProperty("sid").GetString()).IsEqualTo("sid-1");
        await Assert.That(addReq.RootElement.GetProperty("client_secret").GetString()).IsEqualTo(secret1);
        await Assert.That(addReq.RootElement.GetProperty("auth").GetProperty("type").GetString()).IsEqualTo("m.login.password");
        await Assert.That(addReq.RootElement.GetProperty("auth").GetProperty("password").GetString()).IsEqualTo("secret");
    }

    [Test]
    public async Task AddEmail_WithSubmitUrl_SubmitsCodeWithoutBearerToken_AndHandlesWrongCode()
    {
        using var context = new MatrixTestContext();
        string? submitAuthHeader = null;
        string? submitUrlSeen = null;
        var submitAttempt = 0;

        context.Send = (request, _) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (request.RequestUri.PathAndQuery == "/_matrix/client/v3/account/3pid/email/requestToken")
                return Task.FromResult(MatrixTestContext.Json("""{"sid":"sid-code","submit_url":"https://validate.example.org/submit"}"""));
            if (url == "https://validate.example.org/submit")
            {
                submitAuthHeader = request.Headers.Authorization?.ToString();
                submitUrlSeen = url;
                submitAttempt++;
                return Task.FromResult(submitAttempt == 1
                    ? MatrixTestContext.Json("""{"errcode":"M_TOKEN_INCORRECT","error":"Bad code"}""", HttpStatusCode.BadRequest)
                    : MatrixTestContext.Json("""{"success":true}"""));
            }
            throw new InvalidOperationException($"Unexpected {url}");
        };

        var verification = await context.Client.StartAddEmailAsync("alice@example.org");
        await Assert.That(verification.RequiresCode).IsTrue();

        await Assert.That(async () => await verification.SubmitCodeAsync("000000"))
            .Throws<ArgumentException>().WithMessageContaining("verification code");

        await verification.SubmitCodeAsync(" 123456 ");

        await Assert.That(submitUrlSeen).IsEqualTo("https://validate.example.org/submit");
        await Assert.That(submitAuthHeader).IsNull();
        using var submitBody = JsonDocument.Parse(context.Requests[^1].Body);
        await Assert.That(submitBody.RootElement.GetProperty("sid").GetString()).IsEqualTo("sid-code");
        await Assert.That(submitBody.RootElement.GetProperty("token").GetString()).IsEqualTo("123456");
    }

    [Test]
    public async Task AddEmail_SubmitCode_WhenNotRequired_Throws()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"sid":"sid-link"}"""));

        var verification = await context.Client.StartAddEmailAsync("alice@example.org");

        await Assert.That(async () => await verification.SubmitCodeAsync("123456"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task AddEmail_WrongPassword_ThrowsArgumentException_AndAllowsRetry()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) =>
        {
            if (request.RequestUri!.PathAndQuery == "/_matrix/client/v3/account/3pid/email/requestToken")
                return Task.FromResult(MatrixTestContext.Json("""{"sid":"sid-1"}"""));
            var body = context.Requests[^1].Body;
            if (!body.Contains("\"auth\""))
                return Task.FromResult(MatrixTestContext.Json(PasswordChallenge, HttpStatusCode.Unauthorized));
            if (body.Contains("\"wrong\""))
                return Task.FromResult(MatrixTestContext.Json(
                    """{"errcode":"M_FORBIDDEN","error":"Bad password","session":"uia-session","flows":[{"stages":["m.login.password"]}]}""",
                    HttpStatusCode.Unauthorized));
            return Task.FromResult(MatrixTestContext.Json("{}"));
        };

        var verification = await context.Client.StartAddEmailAsync("alice@example.org");

        await Assert.That(async () => await verification.CompleteAsync("wrong"))
            .Throws<ArgumentException>().WithMessageContaining("The password is wrong.");

        await verification.CompleteAsync("right");
    }

    [Test]
    public async Task RemoveContactAddress_PostsMediumAndAddress()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"id_server_unbind_result":"no-support"}"""));

        var phone = new ContactAddress(ContactKind.Phone, "447700900000", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        await context.Client.RemoveContactAddressAsync(phone);

        await Assert.That(context.Requests.Single()).IsEqualTo(
            ("/_matrix/client/v3/account/3pid/delete", """{"medium":"msisdn","address":"447700900000"}"""));
    }

    [Test]
    public async Task StartPasswordReset_DiscoversHomeserver_Resends_AndCompletesWithEmailIdentityUia()
    {
        var requests = new List<(string Url, string Body)>();
        var handler = new DelegateHandler(async (request, ct) =>
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(ct) : "";
            var url = request.RequestUri!.AbsoluteUri;
            requests.Add((url, body));

            if (url == "https://example.org/.well-known/matrix/client")
                return MatrixTestContext.Json("""{"m.homeserver":{"base_url":"https://matrix.example.org"}}""");
            if (url == "https://matrix.example.org/_matrix/client/versions")
                return MatrixTestContext.Json("""{"versions":["v1.19"]}""");
            if (url == "https://matrix.example.org/_matrix/client/v3/account/password/email/requestToken")
                return MatrixTestContext.Json("""{"sid":"reset-sid"}""");
            if (url == "https://matrix.example.org/_matrix/client/v3/account/password")
                return body.Contains("\"auth\"")
                    ? MatrixTestContext.Json("{}")
                    : MatrixTestContext.Json(EmailChallenge, HttpStatusCode.Unauthorized);

            throw new InvalidOperationException($"Unexpected {url}");
        });

        using var reset = await MatrixClient.StartPasswordResetWithHttpClientAsync("example.org", "alice@example.org", new HttpClient(handler));
        await Assert.That(reset.Email).IsEqualTo("alice@example.org");
        await Assert.That(reset.RequiresCode).IsFalse();

        await reset.ResendAsync();
        await reset.CompleteAsync("new-password", signOutOtherDevices: true);

        using var firstTokenReq = JsonDocument.Parse(requests[2].Body);
        using var secondTokenReq = JsonDocument.Parse(requests[3].Body);
        var secret = firstTokenReq.RootElement.GetProperty("client_secret").GetString();
        await Assert.That(firstTokenReq.RootElement.GetProperty("send_attempt").GetInt32()).IsEqualTo(1);
        await Assert.That(secondTokenReq.RootElement.GetProperty("send_attempt").GetInt32()).IsEqualTo(2);
        await Assert.That(secondTokenReq.RootElement.GetProperty("client_secret").GetString()).IsEqualTo(secret);

        using var completeBody = JsonDocument.Parse(requests[^1].Body);
        await Assert.That(completeBody.RootElement.GetProperty("new_password").GetString()).IsEqualTo("new-password");
        await Assert.That(completeBody.RootElement.GetProperty("logout_devices").GetBoolean()).IsTrue();
        var auth = completeBody.RootElement.GetProperty("auth");
        await Assert.That(auth.GetProperty("type").GetString()).IsEqualTo("m.login.email.identity");
        await Assert.That(auth.GetProperty("session").GetString()).IsEqualTo("email-uia-session");
        await Assert.That(auth.GetProperty("threepid_creds").GetProperty("sid").GetString()).IsEqualTo("reset-sid");
        await Assert.That(auth.GetProperty("threepid_creds").GetProperty("client_secret").GetString()).IsEqualTo(secret);
    }

    [Test]
    public async Task StartPasswordReset_WithExplicitUrl_SkipsWellKnown_AndDisposesOnUseAfterDispose()
    {
        var urls = new List<string>();
        var handler = new DelegateHandler((request, _) =>
        {
            urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(MatrixTestContext.Json("""{"sid":"reset-sid"}"""));
        });

        var reset = await MatrixClient.StartPasswordResetWithHttpClientAsync("http://127.0.0.1:8008/", "alice@example.org", new HttpClient(handler));
        await Assert.That(urls).IsEquivalentTo(["http://127.0.0.1:8008/_matrix/client/v3/account/password/email/requestToken"]);

        reset.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reset.ResendAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reset.CompleteAsync("new-password"));
    }

    [Test]
    public async Task PasswordReset_WhenServerDoesNotOfferEmailUia_ThrowsInvalidOperation()
    {
        var handler = new DelegateHandler((request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            if (path == "/_matrix/client/v3/account/password/email/requestToken")
                return Task.FromResult(MatrixTestContext.Json("""{"sid":"reset-sid"}"""));
            return Task.FromResult(MatrixTestContext.Json("""{"session":"s","flows":[{"stages":["m.oauth"]}]}""", HttpStatusCode.Unauthorized));
        });

        using var reset = await MatrixClient.StartPasswordResetWithHttpClientAsync("https://matrix.example.org", "alice@example.org", new HttpClient(handler));

        await Assert.That(async () => await reset.CompleteAsync("new-password"))
            .Throws<InvalidOperationException>().WithMessageContaining("m.oauth");
    }

    [Test]
    public async Task DeactivateAccount_SendsEraseFlagAndPasswordUia_AndDisposesClient()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(context.Requests[^1].Body.Contains("\"auth\"")
            ? MatrixTestContext.Json("""{"id_server_unbind_result":"success"}""")
            : MatrixTestContext.Json(PasswordChallenge, HttpStatusCode.Unauthorized));

        await context.Client.DeactivateAccountAsync("secret", erase: true);

        await Assert.That(context.Requests.Count).IsEqualTo(2);
        await Assert.That(context.Requests[1].Path).IsEqualTo("/_matrix/client/v3/account/deactivate");
        await Assert.That(context.Requests[1].Body).IsEqualTo("""
            {"erase":true,"auth":{"type":"m.login.password","identifier":{"type":"m.id.user","user":"@bot:example.org"},"password":"secret","session":"uia-session"}}
            """);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => context.Client.GetDevicesAsync());
    }

    [Test]
    public async Task DeactivateAccount_WithWrongPassword_Throws_AndKeepsClientAlive()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) =>
        {
            if (request.RequestUri!.PathAndQuery == "/_matrix/client/v3/devices")
                return Task.FromResult(MatrixTestContext.Json("""{"devices":[]}"""));
            return Task.FromResult(context.Requests[^1].Body.Contains("\"auth\"")
                ? MatrixTestContext.Json("""{"errcode":"M_FORBIDDEN","error":"Bad password","session":"uia-session","flows":[{"stages":["m.login.password"]}]}""",
                    HttpStatusCode.Unauthorized)
                : MatrixTestContext.Json(PasswordChallenge, HttpStatusCode.Unauthorized));
        };

        await Assert.That(async () => await context.Client.DeactivateAccountAsync("wrong"))
            .Throws<ArgumentException>().WithMessageContaining("The password is wrong.");

        var devices = await context.Client.GetDevicesAsync();
        await Assert.That(devices).IsEmpty();
    }

    [Test]
    public async Task GetServerSupport_ParsesContactsAndSupportPage_WithoutSendingBearerToken()
    {
        using var context = new MatrixTestContext();
        string? seenUrl = null;
        string? seenAuth = null;

        context.Send = (request, _) =>
        {
            seenUrl = request.RequestUri!.AbsoluteUri;
            seenAuth = request.Headers.Authorization?.ToString();
            return Task.FromResult(MatrixTestContext.Json("""
                {
                  "support_page": "https://example.org/support",
                  "contacts": [
                    {"role": "m.role.admin", "matrix_id": "@admin:example.org", "email_address": "admin@example.org"},
                    {"role": "m.role.security", "email_address": "security@example.org"},
                    {"role": "org.example.custom", "matrix_id": "not-a-user-id"},
                    {"role": "", "email_address": "ignored@example.org"}
                  ]
                }
                """));
        };

        var support = await context.Client.GetServerSupportAsync();

        await Assert.That(seenUrl).IsEqualTo("https://example.org/.well-known/matrix/support");
        await Assert.That(seenAuth).IsNull();
        await Assert.That(support).IsNotNull();
        await Assert.That(support!.SupportPage).IsEqualTo(new Uri("https://example.org/support"));
        await Assert.That(support.Contacts.Count).IsEqualTo(2);
        UserId.TryParse("@admin:example.org", out var adminId);
        await Assert.That(support.Contacts[0]).IsEqualTo(new ServerContact(ServerContact.AdminRole, adminId, "admin@example.org"));
        await Assert.That(support.Contacts[1]).IsEqualTo(new ServerContact(ServerContact.SecurityRole, null, "security@example.org"));
        // Verify client's own parameters weren't mutated
        await Assert.That(context.Client.Homeserver).IsEqualTo(new Uri("https://example.org"));
    }

    [Test]
    public async Task GetServerSupport_ReturnsNullOn404OrEmptyBody()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        await Assert.That(await context.Client.GetServerSupportAsync()).IsNull();

        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"contacts":[]}"""));
        await Assert.That(await context.Client.GetServerSupportAsync()).IsNull();
    }

    [Test]
    public async Task UserInteractiveAuth_PropagatesExpiredTokenAndNonJsonUnauthorized()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(
            """{"errcode":"M_UNKNOWN_TOKEN","error":"Access token expired"}""", HttpStatusCode.Unauthorized));

        var tokenError = await Assert.ThrowsAsync<MatrixResponseException>(() => context.Client.ChangePasswordAsync("old", "new"));
        await Assert.That(tokenError!.ErrorCode).IsEqualTo("M_UNKNOWN_TOKEN");

        context.Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("<html>401 Unauthorized</html>", System.Text.Encoding.UTF8, "text/html"),
        });

        var proxyError = await Assert.ThrowsAsync<MatrixResponseException>(() => context.Client.ChangePasswordAsync("old", "new"));
        await Assert.That(proxyError!.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
