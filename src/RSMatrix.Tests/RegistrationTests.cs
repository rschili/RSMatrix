using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class RegistrationTests
{
    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), $"rsmatrix-reg-{Guid.NewGuid():N}");

    [Test]
    public async Task GetAuthOptions_ProbesLegacyRegistration_AndSkipsProbeOnOAuthServers()
    {
        // Closed registration (403)
        using (var closed = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.Disabled })
        {
            var opts = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
                "https://matrix.example.org", NullLogger.Instance, new HttpClient(closed, disposeHandler: false), CancellationToken.None);
            await Assert.That(opts.SupportsPasswordLogin).IsTrue();
            await Assert.That(opts.PasswordAccountCreation).IsNull();
        }

        // Unsupported stage only (recaptcha)
        using (var captcha = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.CaptchaOnly })
        {
            var opts = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
                "https://matrix.example.org", NullLogger.Instance, new HttpClient(captcha, disposeHandler: false), CancellationToken.None);
            await Assert.That(opts.PasswordAccountCreation).IsNull();
        }

        // Open registration (dummy)
        using (var open = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.Dummy })
        {
            var opts = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
                "https://matrix.example.org", NullLogger.Instance, new HttpClient(open, disposeHandler: false), CancellationToken.None);
            await Assert.That(opts.PasswordAccountCreation).IsNotNull();
            await Assert.That(opts.PasswordAccountCreation!.RequiresToken).IsFalse();
            await Assert.That(opts.PasswordAccountCreation.Policies).IsEmpty();
        }

        // Token + terms
        using (var tokenTerms = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.TokenAndTerms })
        {
            var opts = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
                "https://matrix.example.org", NullLogger.Instance, new HttpClient(tokenTerms, disposeHandler: false), CancellationToken.None);
            await Assert.That(opts.PasswordAccountCreation).IsNotNull();
            await Assert.That(opts.PasswordAccountCreation!.RequiresToken).IsTrue();
            await Assert.That(opts.PasswordAccountCreation.Policies.Count).IsEqualTo(1);
            await Assert.That(opts.PasswordAccountCreation.Policies[0].Name).IsEqualTo("Terms of Service");
            await Assert.That(opts.PasswordAccountCreation.Policies[0].Url).IsEqualTo(new Uri("https://example.org/terms-en.html"));
            await Assert.That(opts.PasswordAccountCreation.Policies[0].Version).IsEqualTo("1.0");
        }

        // Both open and token offered: prefers token-free flow
        using (var openOrToken = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.OpenOrToken })
        {
            var opts = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
                "https://matrix.example.org", NullLogger.Instance, new HttpClient(openOrToken, disposeHandler: false), CancellationToken.None);
            await Assert.That(opts.PasswordAccountCreation).IsNotNull();
            await Assert.That(opts.PasswordAccountCreation!.RequiresToken).IsFalse();
        }

        // HTTPS -> HTTP policy URL downgrade is rejected
        using (var downgrade = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.TermsDowngrade })
        {
            var opts = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
                "https://matrix.example.org", NullLogger.Instance, new HttpClient(downgrade, disposeHandler: false), CancellationToken.None);
            await Assert.That(opts.PasswordAccountCreation).IsNull();
        }

        // OAuth server does not probe /register
        using (var oauth = new RegistrationFakeServer { SupportsOAuth = true, RegisterMode = FakeRegisterMode.Dummy })
        {
            var opts = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
                "https://matrix.example.org", NullLogger.Instance, new HttpClient(oauth, disposeHandler: false), CancellationToken.None);
            await Assert.That(opts.SupportsBrowserLogin).IsTrue();
            await Assert.That(opts.PasswordAccountCreation).IsNull();
            await Assert.That(oauth.RegisterAttempts).IsEqualTo(0);
        }

        // Reverse-proxy errors on /register (405, 501, HTML error page) must never break password sign-in discovery.
        foreach (var mode in new[] { FakeRegisterMode.ProxyMethodNotAllowed, FakeRegisterMode.ProxyHtmlError })
        {
            using var blocked = new RegistrationFakeServer { RegisterMode = mode };
            var opts = await MatrixClient.GetAuthOptionsWithHttpClientAsync(
                "https://matrix.example.org", NullLogger.Instance, new HttpClient(blocked, disposeHandler: false), CancellationToken.None);
            await Assert.That(opts.SupportsPasswordLogin).IsTrue();
            await Assert.That(opts.PasswordAccountCreation).IsNull();
        }
    }

    [Test]
    public async Task Register_OpenDummyFlow_CompletesAndPersistsSession()
    {
        var dir = NewDirectory();
        try
        {
            using var server = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.Dummy };
            await using var client = await MatrixClient.CreateAccountWithHttpClientAsync(
                "https://matrix.example.org", "alice", "secret-pass", registrationToken: null, acceptTerms: false,
                deviceId: null, deviceDisplayName: "RSMatrix Laptop", storeDirectory: dir,
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask);

            await Assert.That(client.CurrentUser.UserId.Full).IsEqualTo("@alice:example.org");
            await Assert.That(client.UsesOAuth).IsFalse();
            await Assert.That(server.RegisterAttempts).IsEqualTo(2);
            await Assert.That(server.LastDeviceDisplayName).IsEqualTo("RSMatrix Laptop");
            await Assert.That(server.LastRefreshTokenFlag).IsNull();

            var stored = SessionStore.Read(dir, "@alice:example.org")!;
            await Assert.That(stored.DeviceId).IsEqualTo("REGDEV1");
            await Assert.That(stored.AccessToken).IsEqualTo("reg-access-1");
            await Assert.That(stored.OAuth).IsNull();
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Register_TokenAndTermsFlow_DrivesStagesInOrder()
    {
        using var server = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.TokenAndTerms };
        await using var client = await MatrixClient.CreateAccountWithHttpClientAsync(
            "https://matrix.example.org", "bob", "secret-pass", registrationToken: "INVITE-42", acceptTerms: true,
            deviceId: "MYDEV", deviceDisplayName: "Test", storeDirectory: null,
            NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask);

        await Assert.That(client.CurrentUser.UserId.Full).IsEqualTo("@bob:example.org");
        await Assert.That(server.SubmittedStages).IsEquivalentTo(["m.login.registration_token", "m.login.terms"]);
        await Assert.That(server.LastRegistrationToken).IsEqualTo("INVITE-42");
    }

    [Test]
    public async Task Register_RejectsMissingOrBadToken_UnacceptedTerms_AndServerErrors()
    {
        // Full MXID rejected before network
        using (var server = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.Dummy })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => MatrixClient.CreateAccountWithHttpClientAsync(
                "https://matrix.example.org", "@alice:example.org", "secret", null, false, null, null, null,
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask));
            await Assert.That(server.RegisterAttempts).IsEqualTo(0);
        }

        // Missing required token
        using (var server = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.TokenAndTerms })
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => MatrixClient.CreateAccountWithHttpClientAsync(
                "https://matrix.example.org", "alice", "secret", registrationToken: null, acceptTerms: true, null, null, null,
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask));
            await Assert.That(ex!.Message).Contains("registration token");
        }

        // Invalid token rejected by server
        using (var server = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.TokenAndTerms })
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => MatrixClient.CreateAccountWithHttpClientAsync(
                "https://matrix.example.org", "alice", "secret", registrationToken: "WRONG", acceptTerms: true, null, null, null,
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask));
            await Assert.That(ex!.Message).Contains("invalid or expired");
        }

        // Terms not accepted
        using (var server = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.TokenAndTerms })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => MatrixClient.CreateAccountWithHttpClientAsync(
                "https://matrix.example.org", "alice", "secret", registrationToken: "INVITE-42", acceptTerms: false, null, null, null,
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask));
            await Assert.That(ex!.Message).Contains("terms");
        }

        // Username already taken
        using (var server = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.Dummy, TakenUsername = "taken" })
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => MatrixClient.CreateAccountWithHttpClientAsync(
                "https://matrix.example.org", "taken", "secret", null, false, null, null, null,
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask));
            await Assert.That(ex!.Message).Contains("already taken");
        }

        // Weak password
        using (var server = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.Dummy, RejectWeakPassword = true })
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => MatrixClient.CreateAccountWithHttpClientAsync(
                "https://matrix.example.org", "alice", "123", null, false, null, null, null,
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask));
            await Assert.That(ex!.Message).Contains("Password is too weak.");
            await Assert.That(ex.Message).DoesNotContain("M_WEAK_PASSWORD");
        }

        // Captcha-only server
        using (var server = new RegistrationFakeServer { RegisterMode = FakeRegisterMode.CaptchaOnly })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => MatrixClient.CreateAccountWithHttpClientAsync(
                "https://matrix.example.org", "alice", "secret", null, false, null, null, null,
                NullLogger.Instance, new HttpClient(server, disposeHandler: false), (_, _) => Task.CompletedTask));
            await Assert.That(ex!.Message).Contains("captcha");
        }
    }

    private enum FakeRegisterMode
    {
        Disabled,
        Dummy,
        TokenAndTerms,
        OpenOrToken,
        CaptchaOnly,
        TermsDowngrade,
        ProxyMethodNotAllowed,
        ProxyHtmlError,
    }

    private sealed class RegistrationFakeServer : HttpMessageHandler
    {
        public bool SupportsOAuth { get; init; }
        public FakeRegisterMode RegisterMode { get; init; } = FakeRegisterMode.Dummy;
        public string? TakenUsername { get; init; }
        public bool RejectWeakPassword { get; init; }
        public int RegisterAttempts { get; private set; }
        public string? LastDeviceDisplayName { get; private set; }
        public bool? LastRefreshTokenFlag { get; private set; }
        public string? LastRegistrationToken { get; private set; }
        public List<string> SubmittedStages { get; } = [];
        private readonly HashSet<string> _completed = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";

            if (path == "/_matrix/client/v1/auth_metadata")
            {
                if (!SupportsOAuth)
                    return Json(HttpStatusCode.NotFound, new { errcode = "M_UNRECOGNIZED", error = "Not found" });
                return Json(HttpStatusCode.OK, new
                {
                    issuer = "https://auth.example.org/",
                    authorization_endpoint = "https://auth.example.org/authorize",
                    token_endpoint = "https://auth.example.org/token",
                    registration_endpoint = "https://auth.example.org/register",
                    response_types_supported = new[] { "code" },
                    grant_types_supported = new[] { "authorization_code", "refresh_token" },
                    code_challenge_methods_supported = new[] { "S256" },
                    prompt_values_supported = new[] { "create" },
                });
            }

            if (path == "/_matrix/client/v3/login" && request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, new { flows = new[] { new { type = "m.login.password" } } });

            if (path == "/_matrix/client/v3/register" && request.Method == HttpMethod.Post)
                return HandleRegister(body);

            if (path == "/_matrix/client/versions")
                return Json(HttpStatusCode.OK, new { versions = new[] { "v1.19" } });

            if (path == "/_matrix/client/v3/capabilities")
                return Json(HttpStatusCode.OK, new { capabilities = new { } });

            if (path == "/_matrix/client/v1/media/config")
                return Json(HttpStatusCode.OK, new { });

            if (path.StartsWith("/_matrix/client/v3/user/") && path.EndsWith("/filter"))
                return Json(HttpStatusCode.OK, new { filter_id = "f1" });

            if (path == "/_matrix/client/v3/sync")
            {
                if (request.RequestUri!.Query.Contains("timeout=60000", StringComparison.Ordinal))
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                return Json(HttpStatusCode.OK, new { next_batch = "b1" });
            }

            if (path == "/_matrix/client/v3/keys/query")
                return Json(HttpStatusCode.OK, new { device_keys = new { }, master_keys = new { }, self_signing_keys = new { }, user_signing_keys = new { } });

            if (path.Contains("/account_data/", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Get)
                    return Json(HttpStatusCode.NotFound, new { errcode = "M_NOT_FOUND", error = "Not found" });
                return Json(HttpStatusCode.OK, new { });
            }

            if (path.StartsWith("/_matrix/client/v3/profile/"))
                return Json(HttpStatusCode.OK, new { displayname = "New User" });

            return Json(HttpStatusCode.OK, new { });
        }

        private HttpResponseMessage HandleRegister(string body)
        {
            RegisterAttempts++;
            if (RegisterMode == FakeRegisterMode.Disabled)
                return Json(HttpStatusCode.Forbidden, new { errcode = "M_FORBIDDEN", error = "Registration is disabled" });
            if (RegisterMode == FakeRegisterMode.ProxyMethodNotAllowed)
                return Json(HttpStatusCode.MethodNotAllowed, new { errcode = "M_UNRECOGNIZED", error = "Blocked" });
            if (RegisterMode == FakeRegisterMode.ProxyHtmlError)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>Registration disabled by admin</body></html>", Encoding.UTF8, "text/html"),
                };

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var root = doc.RootElement;

            var username = root.TryGetProperty("username", out var u) ? u.GetString() : null;
            if (root.TryGetProperty("initial_device_display_name", out var d))
                LastDeviceDisplayName = d.GetString();
            if (root.TryGetProperty("refresh_token", out var rt) && rt.ValueKind is JsonValueKind.True or JsonValueKind.False)
                LastRefreshTokenFlag = rt.GetBoolean();

            if (!string.IsNullOrEmpty(TakenUsername) && username == TakenUsername)
                return Json(HttpStatusCode.BadRequest, new { errcode = "M_USER_IN_USE", error = "User ID already taken." });
            if (RejectWeakPassword && root.TryGetProperty("password", out var pw) && (pw.GetString()?.Length ?? 0) < 6)
                return Json(HttpStatusCode.BadRequest, new { errcode = "M_WEAK_PASSWORD", error = "Password is too weak." });

            string? authType = null;
            if (root.TryGetProperty("auth", out var auth) && auth.ValueKind == JsonValueKind.Object)
            {
                authType = auth.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (authType != null)
                    SubmittedStages.Add(authType);
                if (authType == "m.login.registration_token")
                {
                    var token = auth.TryGetProperty("token", out var tok) ? tok.GetString() : null;
                    LastRegistrationToken = token;
                    if (token != "INVITE-42")
                    {
                        return Json(HttpStatusCode.Unauthorized, BuildChallenge(
                            errcode: "M_UNAUTHORIZED",
                            error: "Invalid registration token"));
                    }
                    _completed.Add("m.login.registration_token");
                }
                else if (authType is "m.login.dummy" or "m.login.terms")
                {
                    _completed.Add(authType);
                }
            }

            if (IsComplete())
            {
                var effectiveUser = string.IsNullOrEmpty(username) ? "user" : username;
                var deviceId = root.TryGetProperty("device_id", out var dev) && dev.ValueKind == JsonValueKind.String
                    ? dev.GetString()!
                    : "REGDEV1";
                return Json(HttpStatusCode.OK, new
                {
                    user_id = $"@{effectiveUser}:example.org",
                    access_token = "reg-access-1",
                    device_id = deviceId,
                });
            }

            return Json(HttpStatusCode.Unauthorized, BuildChallenge());
        }

        private bool IsComplete() => RegisterMode switch
        {
            FakeRegisterMode.Dummy => _completed.Contains("m.login.dummy"),
            FakeRegisterMode.OpenOrToken => _completed.Contains("m.login.dummy") || _completed.Contains("m.login.registration_token"),
            FakeRegisterMode.TokenAndTerms => _completed.Contains("m.login.registration_token") && _completed.Contains("m.login.terms"),
            _ => false,
        };

        private object BuildChallenge(string? errcode = null, string? error = null)
        {
            object flows = RegisterMode switch
            {
                FakeRegisterMode.Dummy => new[] { new { stages = new[] { "m.login.dummy" } } },
                FakeRegisterMode.OpenOrToken => new[]
                {
                    new { stages = new[] { "m.login.registration_token" } },
                    new { stages = new[] { "m.login.dummy" } },
                },
                FakeRegisterMode.TokenAndTerms => new[]
                {
                    new { stages = new[] { "m.login.registration_token", "m.login.terms" } },
                },
                FakeRegisterMode.TermsDowngrade => new[]
                {
                    new { stages = new[] { "m.login.terms" } },
                },
                FakeRegisterMode.CaptchaOnly => new[]
                {
                    new { stages = new[] { "m.login.recaptcha", "m.login.terms" } },
                },
                _ => Array.Empty<object>(),
            };

            object? termsParams = RegisterMode switch
            {
                FakeRegisterMode.TokenAndTerms => new
                {
                    policies = new
                    {
                        terms_of_service = new
                        {
                            version = "1.0",
                            en = new { name = "Terms of Service", url = "https://example.org/terms-en.html" },
                        },
                    },
                },
                FakeRegisterMode.TermsDowngrade => new
                {
                    policies = new
                    {
                        terms_of_service = new
                        {
                            version = "1.0",
                            en = new { name = "Terms", url = "http://example.org/terms.html" },
                        },
                    },
                },
                _ => null,
            };

            var response = new Dictionary<string, object?>
            {
                ["session"] = "reg-session-1",
                ["flows"] = flows,
                ["completed"] = _completed.ToArray(),
            };
            if (termsParams != null)
                response["params"] = new Dictionary<string, object?> { ["m.login.terms"] = termsParams };
            if (errcode != null)
                response["errcode"] = errcode;
            if (error != null)
                response["error"] = error;
            return response;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
    }
}
