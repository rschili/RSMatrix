using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Desktop.Matrix;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

public class LoginTests
{
    [Test]
    [Arguments(" @alice:example.org ", "@alice:example.org")]
    [Arguments("alice:example.org", "@alice:example.org")]
    [Arguments("alice", "alice")]
    public async Task A_Missing_At_Sign_Is_Added(string input, string expected)
    {
        await Assert.That(LoginViewModel.NormalizeUserId(input)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("alice", "example.org", "@alice:example.org")]
    [Arguments("@alice:example.org", "example.org", "@alice:example.org")]
    [Arguments("alice:other.org", "example.org", "@alice:other.org")]
    [Arguments("alice", null, "alice")]
    public async Task ResolveLoginUserId_CombinesPlainUsernameWithKnownServerDomain(string input, string? domain, string expected)
    {
        await Assert.That(LoginViewModel.ResolveLoginUserId(input, domain)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("@alice:matrix.org", "matrix.org", "matrix.org", null, "matrix.org", "@alice:matrix.org", "mxid:@alice:matrix.org")]
    [Arguments("alice:matrix.org", "matrix.org", "matrix.org", null, "matrix.org", "@alice:matrix.org", "mxid:@alice:matrix.org")]
    [Arguments("matrix.org", "matrix.org", "matrix.org", null, "matrix.org", null, null)]
    [Arguments("matrix.example.org:8448", "https://matrix.example.org:8448", "https://matrix.example.org:8448", "https://matrix.example.org:8448", null, null, null)]
    [Arguments("http://127.0.0.1:8009/", "http://127.0.0.1:8009", "http://127.0.0.1:8009", "http://127.0.0.1:8009", null, null, null)]
    [Arguments("https://matrix.example.org:8448/", "https://matrix.example.org:8448", "https://matrix.example.org:8448", "https://matrix.example.org:8448", null, null, null)]
    public async Task TryParseSignInInput_HandlesMatrixIdsDomainsAndPorts(string input, string serverToCheck,
        string displayServer, string? explicitUrl, string? domain, string? userId, string? loginHint)
    {
        var ok = LoginViewModel.TryParseSignInInput(input, out var parsed, out var error);
        await Assert.That(ok).IsTrue();
        await Assert.That(error).IsNull();
        await Assert.That(parsed.ServerToCheck).IsEqualTo(serverToCheck);
        await Assert.That(parsed.DisplayServer).IsEqualTo(displayServer);
        await Assert.That(parsed.ExplicitServerUrl).IsEqualTo(explicitUrl);
        await Assert.That(parsed.ServerDomain).IsEqualTo(domain);
        await Assert.That(parsed.UserId).IsEqualTo(userId);
        await Assert.That(parsed.LoginHint).IsEqualTo(loginHint);
    }

    [Test]
    [Arguments("@alice:matrix.org", null, "@alice:matrix.org")]
    [Arguments("@alice:matrix.org", "https://matrix-client.matrix.org", "@alice:matrix.org")]
    [Arguments("@alice:localhost", "http://127.0.0.1:8009", "http://127.0.0.1:8009")]
    [Arguments("@alice:example.org", "https://matrix.example.org:8448", "https://matrix.example.org:8448")]
    [Arguments(null, "https://matrix.example.org", "https://matrix.example.org")]
    [Arguments(null, null, "")]
    public async Task PickInitialSignInInput_PrefersUserIdUnlessCustomUrlNeeded(string? userId, string? homeserver, string expected)
    {
        await Assert.That(LoginViewModel.PickInitialSignInInput(userId, homeserver)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("", "matrix.org")]
    [Arguments("@alice:community.org", "community.org")]
    [Arguments("community.org", "community.org")]
    [Arguments("http://127.0.0.1:8009", "http://127.0.0.1:8009")]
    [Arguments("matrix.example.org:8448", "matrix.example.org:8448")]
    public async Task SuggestCreateAccountServer_DefaultsToMatrixOrgOrCarriesServerOver(string signInInput, string expected)
    {
        await Assert.That(LoginViewModel.SuggestCreateAccountServer(signInInput)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("ID=fedora\nNAME=\"Fedora Linux\"\nVERSION_ID=45", "Fedora Linux")]
    [Arguments("NAME=Ubuntu\n", "Ubuntu")]
    [Arguments("NAME=\"\"\n", null)]
    [Arguments("ID=arch\n", null)]
    public async Task The_Login_Name_Uses_The_Distribution_Name(string osRelease, string? expected)
    {
        await Assert.That(DefaultDeviceName.ReadDistributionName(osRelease)).IsEqualTo(expected);
    }

    [Test]
    public async Task Loopback_Callback_Ignores_Other_Paths_And_Returns_The_Callback_Address()
    {
        using var callback = new LoopbackCallback();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waitTask = callback.WaitForCallbackAsync(cts.Token);

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var favicon = await http.GetAsync(new Uri(callback.RedirectUri, "/favicon.ico"), cts.Token);
        await Assert.That(favicon.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        var ok = await http.GetAsync($"{callback.RedirectUri}?state=abc&code=xyz", cts.Token);
        await Assert.That(ok.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var html = await ok.Content.ReadAsStringAsync(cts.Token);
        await Assert.That(html).Contains("Sign-in complete");
        await Assert.That(html).Contains("close this tab");

        var received = await waitTask;
        await Assert.That(received.Query).IsEqualTo("?state=abc&code=xyz");
    }

    [Test]
    public async Task Loopback_Callback_Says_The_Account_Is_Ready_After_Creating_One()
    {
        using var callback = new LoopbackCallback(isAccountCreation: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waitTask = callback.WaitForCallbackAsync(cts.Token);

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var ok = await http.GetAsync($"{callback.RedirectUri}?state=s&code=c", cts.Token);
        await Assert.That(ok.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var html = await ok.Content.ReadAsStringAsync(cts.Token);
        await Assert.That(html).Contains("Account ready");
        await waitTask;
    }

    [Test]
    public async Task Loopback_Callback_Stops_When_Cancelled()
    {
        using var callback = new LoopbackCallback();
        using var cts = new CancellationTokenSource();
        var waitTask = callback.WaitForCallbackAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => waitTask);
    }

    [Test]
    public async Task Loopback_Callback_Survives_Idle_And_Dropped_Connections_And_Shows_Server_Errors()
    {
        using var callback = new LoopbackCallback();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waitTask = callback.WaitForCallbackAsync(cts.Token);

        // Open an idle preconnect socket (never sends bytes) and a socket that closes immediately.
        using var idleSocket = new TcpClient();
        await idleSocket.ConnectAsync(IPAddress.Loopback, callback.RedirectUri.Port, cts.Token);
        using (var droppedSocket = new TcpClient())
            await droppedSocket.ConnectAsync(IPAddress.Loopback, callback.RedirectUri.Port, cts.Token);

        // Real callback arrives concurrently and must NOT be blocked by the idle socket.
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var response = await http.GetAsync($"{callback.RedirectUri}?state=s1&error=access_denied", cts.Token);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync(cts.Token);
        await Assert.That(html).Contains("wasn't completed");
        await Assert.That(html).DoesNotContain("Sign-in complete");

        var received = await waitTask;
        await Assert.That(received.Query).IsEqualTo("?state=s1&error=access_denied");
    }

    [Test]
    public async Task Sign_In_Opens_The_Browser_Right_Away_On_Servers_With_Browser_Sign_In()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            MatrixClient? connected = null;
            List<Uri> opened = [];
            (string Server, bool Register, string? LoginHint)? oauthCall = null;

            var vm = new LoginViewModel(localData, NullLoggerFactory.Instance, (_, client) => connected = client, () => { }, () => { },
                openBrowser: uri => opened.Add(uri),
                getAuthOptions: (server, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://matrix-client.example.org"),
                    SupportsBrowserLogin: true,
                    SupportsBrowserAccountCreation: true,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: true,
                    PasswordAccountCreation: null)),
                connectOAuth: (server, register, loginHint, _, _, open, _) =>
                {
                    oauthCall = (server, register, loginHint);
                    open(new Uri("https://auth.example.org/authorize?state=1"));
                    return Task.FromResult(new DesktopTestContext().Client);
                });

            await Assert.That(vm.IsSignInStep).IsTrue();
            await Assert.That(vm.ScreenTitle).IsEqualTo("Sign in");
            vm.Server = "@alice:example.org";
            await vm.ContinueCommand.ExecuteAsync(null);

            await Assert.That(connected).IsNotNull();
            await Assert.That(vm.ResolvedServerDisplay).IsEqualTo("example.org");
            await Assert.That(opened).IsEquivalentTo([new Uri("https://auth.example.org/authorize?state=1")]);
            await Assert.That(oauthCall).IsEqualTo(("https://matrix-client.example.org", false, "mxid:@alice:example.org"));
            await Assert.That(connected!.CurrentUser.UserId.Full).IsEqualTo("@me:example.org");
            await Assert.That(vm.ExplicitServerUrl).IsNull();

            // Create account defaults to the domain from SignIn and sends createAccount: true without loginHint.
            vm.ShowCreateAccountCommand.Execute(null);
            await Assert.That(vm.IsCreateAccountStep).IsTrue();
            await Assert.That(vm.ScreenTitle).IsEqualTo("Create account");
            await Assert.That(vm.CreateAccountServer).IsEqualTo("example.org");
            await vm.ContinueCreateAccountCommand.ExecuteAsync(null);
            await Assert.That(oauthCall).IsEqualTo(("https://matrix-client.example.org", true, null));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task ClosingAnAccountDialogDisposesALateBrowserResult()
    {
        using var session = new DesktopTestContext();
        var browser = new TaskCompletionSource<MatrixClient>();
        var dismissed = false;
        var connected = false;
        var login = new LoginViewModel(new LocalData("."), NullLoggerFactory.Instance, (_, _) => connected = true,
            () => { }, () => { }, openBrowser: _ => { },
            getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(new Uri("https://example.org"),
                SupportsBrowserLogin: true, SupportsBrowserAccountCreation: false, SupportsDeviceLogin: false,
                SupportsPasswordLogin: false, PasswordAccountCreation: null)),
            connectOAuth: (_, _, _, _, _, open, _) =>
            {
                open(new Uri("https://auth.example.org/authorize"));
                return browser.Task;
            }) { Dismiss = () => dismissed = true, Server = "example.org" };
        var pending = login.ContinueCommand.ExecuteAsync(null);
        await Assert.That(login.IsBrowserAuthStep).IsTrue();
        login.CancelCommand.Execute(null);
        await Assert.That(dismissed).IsTrue();
        browser.SetResult(session.Client);
        await pending;
        await Assert.That(connected).IsFalse();
        await Assert.That(session.Client.HttpClientParameters.IsDisposed).IsTrue();
    }

    [Test]
    public async Task Sign_In_With_A_Server_Url_Remembers_It_And_Cancel_Goes_Back()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            var browserGate = new TaskCompletionSource<MatrixClient>();
            string? checkedServer = null;

            var vm = new LoginViewModel(localData, NullLoggerFactory.Instance, (_, _) => { }, () => { }, () => { },
                openBrowser: _ => { },
                getAuthOptions: (server, _) =>
                {
                    checkedServer = server;
                    return Task.FromResult(new ServerAuthOptions(
                        new Uri(server),
                        SupportsBrowserLogin: true,
                        SupportsBrowserAccountCreation: false,
                        SupportsDeviceLogin: false,
                        SupportsPasswordLogin: false,
                        PasswordAccountCreation: null));
                },
                connectOAuth: (_, _, _, _, _, open, ct) =>
                {
                    open(new Uri("http://127.0.0.1:8089/authorize"));
                    return browserGate.Task.WaitAsync(ct);
                });

            vm.Server = "http://127.0.0.1:8009";
            var runTask = vm.ContinueCommand.ExecuteAsync(null);
            await Assert.That(vm.IsBrowserAuthStep).IsTrue();
            await Assert.That(vm.ResolvedServerDisplay).IsEqualTo("http://127.0.0.1:8009");
            await Assert.That(vm.IsServerChosen).IsTrue();
            await Assert.That(vm.BrowserUrl).IsEqualTo("http://127.0.0.1:8089/authorize");
            await Assert.That(checkedServer).IsEqualTo("http://127.0.0.1:8009");

            // Cancelling while waiting for browser returns cleanly to SignIn without an error.
            vm.CancelCommand.Execute(null);
            await runTask;
            await Assert.That(vm.IsSignInStep).IsTrue();
            await Assert.That(vm.ErrorText).IsNull();

            // Completing OAuth passes the explicit URL to the window.
            browserGate = new TaskCompletionSource<MatrixClient>();
            browserGate.SetResult(new DesktopTestContext().Client);
            await vm.ContinueCommand.ExecuteAsync(null);
            await Assert.That(vm.ExplicitServerUrl).IsEqualTo("http://127.0.0.1:8009");

            // Closed registration on OAuth server stays on CreateAccount with a clear error.
            vm.ShowCreateAccountCommand.Execute(null);
            await Assert.That(vm.CreateAccountServer).IsEqualTo("http://127.0.0.1:8009");
            await vm.ContinueCreateAccountCommand.ExecuteAsync(null);
            await Assert.That(vm.IsCreateAccountStep).IsTrue();
            await Assert.That(vm.ErrorText).Contains("doesn't allow creating new accounts");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Password_Servers_Ask_For_The_Password_And_Unsupported_Servers_Show_An_Error()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            MatrixLogin? submittedLogin = null;
            var legacyVm = new LoginViewModel(localData, NullLoggerFactory.Instance, (_, _) => { }, () => { }, () => { },
                getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://matrix.legacy.example.org"),
                    SupportsBrowserLogin: false,
                    SupportsBrowserAccountCreation: false,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: true,
                    PasswordAccountCreation: null)),
                connectLegacy: (login, _) =>
                {
                    submittedLogin = login;
                    return Task.FromResult(new DesktopTestContext().Client);
                });

            legacyVm.Server = "legacy.example.org";
            await legacyVm.ContinueCommand.ExecuteAsync(null);
            await Assert.That(legacyVm.IsPasswordStep).IsTrue();
            await Assert.That(legacyVm.ResolvedServerDisplay).IsEqualTo("legacy.example.org");
            await Assert.That(legacyVm.Homeserver).IsEqualTo("https://matrix.legacy.example.org");
            await Assert.That(legacyVm.UserIdLabel).IsEqualTo("Username");

            legacyVm.UserId = "alice";
            legacyVm.Password = "secret";
            await legacyVm.SignInCommand.ExecuteAsync(null);
            await Assert.That(submittedLogin).IsNotNull();
            await Assert.That(submittedLogin!.UserId).IsEqualTo("@alice:legacy.example.org");
            await Assert.That(legacyVm.ExplicitServerUrl).IsNull();

            var unsupportedVm = new LoginViewModel(localData, NullLoggerFactory.Instance, (_, _) => { }, () => { }, () => { },
                getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://closed.example.org"), false, false, false, false, null)));

            unsupportedVm.Server = "closed.example.org";
            await unsupportedVm.ContinueCommand.ExecuteAsync(null);
            await Assert.That(unsupportedVm.IsSignInStep).IsTrue();
            await Assert.That(unsupportedVm.ErrorText).Contains("doesn't support");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Waiting_For_The_Browser_Says_Whether_It_Signs_In_Or_Creates_An_Account()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            var browserGate = new TaskCompletionSource<MatrixClient>();
            var vm = new LoginViewModel(localData, NullLoggerFactory.Instance, (_, _) => { }, () => { }, () => { },
                openBrowser: _ => { },
                getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://matrix.example.org"),
                    SupportsBrowserLogin: true,
                    SupportsBrowserAccountCreation: true,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: false,
                    PasswordAccountCreation: null)),
                connectOAuth: (_, _, _, _, _, open, _) =>
                {
                    open(new Uri("https://auth.example.org/authorize"));
                    return browserGate.Task;
                });

            await Assert.That(vm.ScreenTitle).IsEqualTo("Sign in");
            vm.ShowCreateAccountCommand.Execute(null);
            await Assert.That(vm.ScreenTitle).IsEqualTo("Create account");
            await Assert.That(vm.CreateAccountServer).IsEqualTo("matrix.org");

            var createTask = vm.ContinueCreateAccountCommand.ExecuteAsync(null);
            await Assert.That(vm.IsBrowserAuthStep).IsTrue();
            await Assert.That(vm.ScreenTitle).IsEqualTo("Create account");
            await Assert.That(vm.OAuthWaitingTitle).Contains("creating your account");

            browserGate.SetResult(new DesktopTestContext().Client);
            await createTask;
            await Assert.That(vm.IsCreatingAccount).IsFalse();
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Creating_An_Account_With_A_Password_Checks_The_Form_Opens_Policies_And_Signs_In()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            MatrixClient? connected = null;
            List<Uri> opened = [];
            MatrixRegistration? submitted = null;

            var policyUrl = new Uri("https://legacy.example.org/terms");
            var vm = new LoginViewModel(localData, NullLoggerFactory.Instance, (_, client) => connected = client, () => { }, () => { },
                openBrowser: uri => opened.Add(uri),
                getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://legacy.example.org"),
                    SupportsBrowserLogin: false,
                    SupportsBrowserAccountCreation: false,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: true,
                    PasswordAccountCreation: new PasswordAccountCreationOptions(
                        RequiresToken: true,
                        Policies: [new ServerPolicy("Terms of Service", policyUrl, "1.0")]))),
                registerLegacy: (reg, _) =>
                {
                    submitted = reg;
                    return Task.FromResult(new DesktopTestContext().Client);
                });

            vm.Server = "legacy.example.org";
            await vm.ContinueCommand.ExecuteAsync(null);
            await Assert.That(vm.IsPasswordStep).IsTrue();
            await Assert.That(vm.CanRegisterLegacy).IsTrue();
            await Assert.That(vm.ScreenTitle).IsEqualTo("Sign in");

            vm.ShowRegisterCommand.Execute(null);
            await Assert.That(vm.IsRegisterStep).IsTrue();
            await Assert.That(vm.ScreenTitle).IsEqualTo("Create account");
            await Assert.That(vm.RequiresRegistrationToken).IsTrue();
            await Assert.That(vm.HasRegistrationPolicies).IsTrue();
            await Assert.That(vm.RegisterCommand.CanExecute(null)).IsFalse();

            // Policy link opens in browser.
            vm.RegistrationPolicies[0].OpenCommand.Execute(null);
            await Assert.That(opened).IsEquivalentTo([policyUrl]);

            // Still disabled until all fields and policy checkbox are filled.
            vm.RegisterUsername = "@alice:legacy.example.org";
            vm.Password = "pass-one";
            vm.ConfirmPassword = "pass-two";
            vm.RegistrationToken = "INVITE-1";
            await Assert.That(vm.RegisterCommand.CanExecute(null)).IsFalse();

            vm.RegistrationPolicies[0].IsAccepted = true;
            await Assert.That(vm.RegisterCommand.CanExecute(null)).IsTrue();

            // Rejects full MXID username before hitting server.
            await vm.RegisterCommand.ExecuteAsync(null);
            await Assert.That(submitted).IsNull();
            await Assert.That(vm.ErrorText).Contains("without '@'");

            // Rejects mismatched passwords before hitting server.
            vm.RegisterUsername = "alice";
            await vm.RegisterCommand.ExecuteAsync(null);
            await Assert.That(submitted).IsNull();
            await Assert.That(vm.ErrorText).Contains("don't match");

            // Matching inputs submit and connect.
            vm.ConfirmPassword = "pass-one";
            await vm.RegisterCommand.ExecuteAsync(null);
            await Assert.That(connected).IsNotNull();
            await Assert.That(submitted).IsNotNull();
            await Assert.That(submitted!.Server).IsEqualTo("https://legacy.example.org");
            await Assert.That(submitted.Username).IsEqualTo("alice");
            await Assert.That(submitted.RegistrationToken).IsEqualTo("INVITE-1");
            await Assert.That(submitted.AcceptTerms).IsTrue();
            await Assert.That(vm.Password).IsEqualTo("");
            await Assert.That(vm.ConfirmPassword).IsEqualTo("");
            await Assert.That(vm.RegistrationToken).IsEqualTo("");
            await Assert.That(connected!.CurrentUser.UserId.Full).IsEqualTo("@me:example.org");
            await Assert.That(vm.ExplicitServerUrl).IsNull();

            // Switching back to sign-in clears error and returns to Password step.
            vm.ShowSignInCommand.Execute(null);
            await Assert.That(vm.IsPasswordStep).IsTrue();
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Create_Account_Goes_To_The_Password_Form_When_The_Server_Allows_It()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            var vm = new LoginViewModel(localData, NullLoggerFactory.Instance, (_, _) => { }, () => { }, () => { },
                getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://matrix.legacy.example.org"),
                    SupportsBrowserLogin: false,
                    SupportsBrowserAccountCreation: false,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: true,
                    PasswordAccountCreation: new PasswordAccountCreationOptions(RequiresToken: false, Policies: []))));

            vm.ShowCreateAccountCommand.Execute(null);
            vm.CreateAccountServer = "legacy.example.org";
            await vm.ContinueCreateAccountCommand.ExecuteAsync(null);

            await Assert.That(vm.IsRegisterStep).IsTrue();
            await Assert.That(vm.ResolvedServerDisplay).IsEqualTo("legacy.example.org");
            await Assert.That(vm.Homeserver).IsEqualTo("https://matrix.legacy.example.org");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
