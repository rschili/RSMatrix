using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Desktop.Chat;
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
    [Arguments("ID=fedora\nNAME=\"Fedora Linux\"\nVERSION_ID=45", "Fedora Linux")]
    [Arguments("NAME=Ubuntu\n", "Ubuntu")]
    [Arguments("NAME=\"\"\n", null)]
    [Arguments("ID=arch\n", null)]
    public async Task The_Login_Name_Uses_The_Distribution_Name(string osRelease, string? expected)
    {
        await Assert.That(DefaultDeviceName.ReadDistributionName(osRelease)).IsEqualTo(expected);
    }

    [Test]
    public async Task LoopbackCallback_IgnoresOtherPaths_AndReturnsCallbackUri()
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
    public async Task LoopbackCallback_AccountCreation_ShowsAccountReadyHeading()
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
    public async Task LoopbackCallback_CancelsCleanly()
    {
        using var callback = new LoopbackCallback();
        using var cts = new CancellationTokenSource();
        var waitTask = callback.WaitForCallbackAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => waitTask);
    }

    [Test]
    public async Task LoopbackCallback_IgnoresIdlePreconnectAndDroppedSockets_AndShowsErrorPageOnOAuthError()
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
    public async Task ServerDiscovery_PrefersOAuth_AndConnectsViaBrowser()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            IChatSession? connected = null;
            List<Uri> opened = [];
            (string Server, bool Register, string? LoginHint)? oauthCall = null;

            var vm = new LoginViewModel(localData, NullLoggerFactory.Instance, s => connected = s, () => { }, () => { },
                openBrowser: uri => opened.Add(uri),
                getAuthOptions: (server, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://matrix.example.org"),
                    SupportsBrowserLogin: true,
                    SupportsBrowserAccountCreation: true,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: true,
                    LegacyRegistration: null)),
                connectOAuth: (server, register, loginHint, _, _, open, _) =>
                {
                    oauthCall = (server, register, loginHint);
                    open(new Uri("https://auth.example.org/authorize?state=1"));
                    return Task.FromResult<IChatSession>(new TestChatSession());
                });

            await Assert.That(vm.IsServerStep).IsTrue();
            vm.Server = "@alice:matrix.example.org";
            await vm.ContinueCommand.ExecuteAsync(null);

            await Assert.That(vm.IsOAuthStep).IsTrue();
            await Assert.That(vm.SupportsAccountCreation).IsTrue();

            await vm.SignInWithBrowserCommand.ExecuteAsync(null);

            await Assert.That(connected).IsNotNull();
            await Assert.That(opened).IsEquivalentTo([new Uri("https://auth.example.org/authorize?state=1")]);
            await Assert.That(oauthCall).IsEqualTo(("https://matrix.example.org", false, "mxid:@alice:matrix.example.org"));
            await Assert.That(localData.LoadSettings().LastUserId).IsEqualTo("@me:example.org");

            // Create account sends register: true without loginHint, and ChangeServer clears stale UserId.
            vm.ChangeServerCommand.Execute(null);
            await Assert.That(vm.IsServerStep).IsTrue();
            await Assert.That(vm.UserId).IsEqualTo("");
            vm.Server = "matrix.example.org";
            await vm.ContinueCommand.ExecuteAsync(null);
            await vm.CreateAccountCommand.ExecuteAsync(null);
            await Assert.That(oauthCall).IsEqualTo(("https://matrix.example.org", true, null));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task ServerDiscovery_RoutesLegacyServersToPassword_AndRejectsUnsupportedServers()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            var legacyVm = new LoginViewModel(localData, NullLoggerFactory.Instance, _ => { }, () => { }, () => { },
                getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://legacy.example.org"),
                    SupportsBrowserLogin: false,
                    SupportsBrowserAccountCreation: false,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: true,
                    LegacyRegistration: null)));

            legacyVm.Server = "legacy.example.org";
            await legacyVm.ContinueCommand.ExecuteAsync(null);
            await Assert.That(legacyVm.IsPasswordStep).IsTrue();
            await Assert.That(legacyVm.Homeserver).IsEqualTo("https://legacy.example.org");

            var unsupportedVm = new LoginViewModel(localData, NullLoggerFactory.Instance, _ => { }, () => { }, () => { },
                getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://closed.example.org"), false, false, false, false, null)));

            unsupportedVm.Server = "closed.example.org";
            await unsupportedVm.ContinueCommand.ExecuteAsync(null);
            await Assert.That(unsupportedVm.IsServerStep).IsTrue();
            await Assert.That(unsupportedVm.ErrorText).Contains("doesn't support");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task OAuthWaitingCopy_AndTitles_DistinguishSignInFromAccountCreation()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            var browserGate = new TaskCompletionSource<IChatSession>();
            var vm = new LoginViewModel(localData, NullLoggerFactory.Instance, _ => { }, () => { }, () => { },
                openBrowser: _ => { },
                getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://matrix.example.org"),
                    SupportsBrowserLogin: true,
                    SupportsBrowserAccountCreation: true,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: false,
                    LegacyRegistration: null)),
                connectOAuth: (_, _, _, _, _, open, _) =>
                {
                    open(new Uri("https://auth.example.org/authorize"));
                    return browserGate.Task;
                });

            await Assert.That(vm.ScreenTitle).IsEqualTo("Connect to Matrix");
            vm.Server = "matrix.example.org";
            await vm.ContinueCommand.ExecuteAsync(null);
            await Assert.That(vm.ScreenTitle).IsEqualTo("Sign in or create an account");

            var createTask = vm.CreateAccountCommand.ExecuteAsync(null);
            await Assert.That(vm.IsWaitingForBrowser).IsTrue();
            await Assert.That(vm.ScreenTitle).IsEqualTo("Create account");
            await Assert.That(vm.OAuthWaitingTitle).Contains("creating your account");

            browserGate.SetResult(new TestChatSession());
            await createTask;
            await Assert.That(vm.IsWaitingForBrowser).IsFalse();
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task LegacyRegistration_ValidatesInputs_OpensPolicies_AndRegisters()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rsmatrix-desktop-login-{Guid.NewGuid():N}");
        try
        {
            var localData = new LocalData(dir);
            IChatSession? connected = null;
            List<Uri> opened = [];
            MatrixRegistration? submitted = null;

            var policyUrl = new Uri("https://legacy.example.org/terms");
            var vm = new LoginViewModel(localData, NullLoggerFactory.Instance, s => connected = s, () => { }, () => { },
                openBrowser: uri => opened.Add(uri),
                getAuthOptions: (_, _) => Task.FromResult(new ServerAuthOptions(
                    new Uri("https://legacy.example.org"),
                    SupportsBrowserLogin: false,
                    SupportsBrowserAccountCreation: false,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: true,
                    LegacyRegistration: new LegacyRegistrationOptions(
                        RequiresToken: true,
                        Policies: [new RegistrationPolicy("Terms of Service", policyUrl, "1.0")]))),
                registerLegacy: (reg, _) =>
                {
                    submitted = reg;
                    return Task.FromResult<IChatSession>(new TestChatSession());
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
            await Assert.That(localData.LoadSettings().LastUserId).IsEqualTo("@me:example.org");
            await Assert.That(localData.LoadSettings().LastHomeserver).IsEqualTo("https://legacy.example.org");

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
}
