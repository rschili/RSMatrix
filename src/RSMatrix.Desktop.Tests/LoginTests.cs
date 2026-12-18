using System.Net;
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
        await Assert.That(html).Contains("close this tab");

        var received = await waitTask;
        await Assert.That(received.Query).IsEqualTo("?state=abc&code=xyz");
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
                    SupportsAccountCreation: true,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: true,
                    AccountManagementUri: new Uri("https://auth.example.org/account/"))),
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

            // Create account sends register: true without loginHint.
            vm.ChangeServerCommand.Execute(null);
            await Assert.That(vm.IsServerStep).IsTrue();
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
                    SupportsAccountCreation: false,
                    SupportsDeviceLogin: false,
                    SupportsPasswordLogin: true,
                    AccountManagementUri: null)));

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
}
