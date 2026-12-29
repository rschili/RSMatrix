using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public sealed class WindowAccountTests : IDisposable
{
    private const string Alice = "@alice:example.org";
    private const string Bob = "@bob:example.org";
    private const string Server = "http://localhost:8008";
    private const string LastRoom = "!last:example.org";
    private readonly LocalData _data = new(Directory.CreateTempSubdirectory("rsmatrix-accounts").FullName);
    private readonly StartupOptions _startup = StartupOptions.Parse([]);

    public void Dispose() => Directory.Delete(_data.Directory, recursive: true);

    private void SaveLegacySettings() => File.WriteAllText(Path.Combine(_data.Directory, "settings.json"), """
        {
          "LastUserId": "@alice:example.org",
          "LastHomeserver": "http://localhost:8008",
          "LastRoomId": "!last:example.org",
          "Presence": { "Mode": "Invisible", "IdleMinutes": 15 }
        }
        """);

    private string StoreSession(string userId)
    {
        using var store = SessionStore.Open(_data.StoreDirectory, userId);
        store.Save(new SessionData { UserId = userId, DeviceId = "Existing", Homeserver = Server, AccessToken = "test" });
        return Path.Combine(store.Directory, "session.json");
    }

    [Test]
    public async Task LegacySettingsResumeOnlyTheLastDeviceAndRestoreItsRoomAndPresence()
    {
        SaveLegacySettings();
        var path = StoreSession(Alice);
        var original = File.ReadAllText(path);
        StoreSession(Bob);
        using var session = new DesktopTestContext { UserId = Alice };
        session.Context.Room("!first:example.org").IsJoined = true;
        session.Context.Room(LastRoom).IsJoined = true;
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => login.UserId == Alice && login.Password == null
                ? Task.FromResult(session.Client) : throw new InvalidOperationException(),
        };
        window.Start(_startup);
        var chat = window.Chat!;
        await Wait.UntilAsync(() => chat.SelectedConversation != null);
        await Assert.That(chat.SelectedConversation!.Room.RoomId).IsEqualTo(LastRoom);
        await Assert.That(chat.Presence.Mode).IsEqualTo(PresenceMode.Invisible);
        await Assert.That(chat.Presence.IdleMinutes).IsEqualTo(15);
        await window.CloseAsync();

        var saved = _data.LoadSettings();
        await Assert.That(saved.Accounts!.Single()).IsEqualTo(new AccountSettings(Alice)
        {
            LastRoomId = LastRoom, Homeserver = Server, PresenceMode = PresenceMode.Invisible,
        });
        await Assert.That(File.ReadAllText(path)).IsEqualTo(original);
    }

    [Test]
    public async Task MissingSessionKeepsHintsAndAnEmptyListPreventsLaterAutomaticResume()
    {
        SaveLegacySettings();
        StoreSession(Bob);
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance);
        window.Start(_startup);
        await Assert.That(window.Login!.Server).IsEqualTo(Server);
        await Assert.That(window.Login.UserId).IsEqualTo(Alice);
        await Assert.That(_data.LoadSettings().Accounts).IsEmpty();

        StoreSession(Alice);
        var restarted = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (_, _) => throw new InvalidOperationException("Unexpected resume"),
        };
        restarted.Start(_startup);
        await Assert.That(restarted.Accounts).IsEmpty();
        await Assert.That(restarted.Login!.ErrorText).IsNull();
        await Assert.That(restarted.Login.Server).IsEqualTo(Server);
    }

    [Test]
    public async Task UnreadableSessionLeavesMigrationForTheNextStart()
    {
        SaveLegacySettings();
        var path = StoreSession(Alice);
        File.WriteAllText(path, "broken");
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance);
        window.Start(_startup);
        await Assert.That(window.Login!.ErrorText).IsNotNull();
        await Assert.That(_data.LoadSettings().Accounts).IsNull();
        await Assert.That(_data.LoadSettings().LastRoomId).IsEqualTo(LastRoom);
        await Assert.That(File.ReadAllText(path)).IsEqualTo("broken");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AutomaticSignInShowsThePasswordFormOnlyAfterFailureOrCancellation(bool cancel)
    {
        var connecting = new TaskCompletionSource<MatrixClient>();
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (_, token) => connecting.Task.WaitAsync(token),
        };
        window.Start(_startup with { Accounts = [new(Alice, "test", Server)] });
        await Assert.That(window.Login).IsNull();
        var attempt = window.ConnectingLogin!;
        await Assert.That(attempt.UserId).IsEqualTo(Alice);

        if (cancel)
            attempt.CancelCommand.Execute(null);
        else
            connecting.SetException(new IOException("Offline"));
        await Wait.UntilAsync(() => window.Login != null);
        await Assert.That(window.ConnectingLogin).IsNull();
        await Assert.That(window.Login!.IsPasswordStep).IsTrue();
        await Assert.That(window.Login.ErrorText).IsEqualTo(cancel ? null : "Offline");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CommandLineLoginUsesTheConfirmedIdAndSignOutKeepsOnlyHints(bool alsoRequestConfirmedId)
    {
        using var session = new DesktopTestContext { UserId = Alice };
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (_, _) => Task.FromResult(session.Client),
        };
        var alias = new StartupAccount("@Alice:example.org", "test", Server);
        window.Start(_startup with { Accounts = alsoRequestConfirmedId ? [new(Alice, "test", Server), alias] : [alias] });
        await Assert.That(window.Login).IsNull();
        await Assert.That(window.Accounts.Single().ConnectionAction).IsNull();
        var saved = _data.LoadSettings();
        await Assert.That(saved.Accounts!.Single().UserId).IsEqualTo(Alice);
        await Assert.That(saved.LastUserId).IsEqualTo(Alice);
        var chat = window.Chat!;
        await Wait.UntilAsync(() => chat.IsOnline);
        await chat.SignOutAsync();
        await Assert.That(window.Accounts).IsEmpty();
        await Assert.That(window.Chat).IsNull();
        await Assert.That(window.Login!.UserId).IsEqualTo(Alice);
        await Assert.That(window.Login.Server).IsEqualTo(Server);
        await Assert.That(_data.LoadSettings().Accounts).IsEmpty();
    }

    [Test]
    public async Task ChangesAndRemovalLeaveTheOtherAccountIntactWhenItsServerIsOffline()
    {
        var alice = new AccountSettings(Alice) { LastRoomId = LastRoom, PresenceMode = PresenceMode.Away, Homeserver = Server };
        _data.SaveSettings(new AppSettings { Accounts = [alice, new(Bob)], LastUserId = Bob });
        using var bob = new DesktopTestContext { UserId = Bob };
        var connecting = new TaskCompletionSource<MatrixClient>();
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => login.UserId == Bob ? connecting.Task : throw new IOException("Offline"),
        };
        window.Start(_startup);
        await Assert.That(window.Accounts.Select(a => a.UserId)).IsEquivalentTo([Alice, Bob]);
        await Assert.That(window.Accounts[0].ConnectionText).IsEqualTo("Offline");
        await Assert.That(window.ConnectingLogin!.UserId).IsEqualTo(Bob);
        connecting.SetResult(bob.Client);
        await Wait.UntilAsync(() => window.Chat?.IsOnline == true);
        var chat = window.Chat!;
        chat.Join(new TestRoom("!bob:example.org", "Bob's room"));
        chat.SelectedConversation = chat.Rooms.Single();
        chat.Presence.IsInvisibleMode = true;
        window.RoomListWidth = 300;
        var saved = _data.LoadSettings();
        await Assert.That(saved.RoomListWidth).IsEqualTo(300);
        await Assert.That(saved.Accounts![0]).IsEqualTo(alice);
        await Assert.That(saved.Accounts[1]).IsEqualTo(new AccountSettings(Bob)
        {
            LastRoomId = "!bob:example.org", PresenceMode = PresenceMode.Invisible,
        });

        await chat.SignOutAsync();
        await Assert.That(window.SelectedAccount!.UserId).IsEqualTo(Alice);
        await Assert.That(window.Login!.ErrorText).IsEqualTo("Offline");
        await Assert.That(_data.LoadSettings().Accounts!.Single()).IsEqualTo(alice);
        await Assert.That(_data.LoadSettings().LastUserId).IsEqualTo(Alice);
    }

    [Test]
    public async Task LockedSessionKeepsItsEntryAndALateEndCannotCloseItsReplacement()
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice), new(Bob)], LastUserId = Alice });
        using var first = new DesktopTestContext { UserId = Alice };
        using var next = new DesktopTestContext { UserId = Alice };
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => login.UserId == Alice ? Task.FromResult(login.Password == null ? first.Client : next.Client)
                : throw new IOException("Offline"),
        };
        window.Start(_startup);
        var original = window.Chat!;
        await Wait.UntilAsync(() => original.IsOnline);
        original.SetConnection(ConnectionState.Locked, "Locked by administrator");
        await Wait.UntilAsync(() => window.Login != null);
        await Assert.That(window.SelectedAccount!.ConnectionAction).IsEqualTo("Sign in…");
        await Assert.That(window.Login!.ErrorText).IsEqualTo("Locked by administrator");
        await Assert.That(window.Accounts.Count).IsEqualTo(2);
        window.Login.Password = "test";
        await window.Login.SignInCommand.ExecuteAsync(null);
        await original.ReturnToLoginCommand.ExecuteAsync(null);
        await Assert.That(window.Chat!.Client).IsSameReferenceAs(next.Client);
        await Assert.That(window.Login).IsNull();
        await Assert.That(_data.LoadSettings().Accounts!.Count).IsEqualTo(2);
        await window.CloseAsync();
    }

    [Test]
    public async Task ClientArrivingAfterCloseIsDisposedWithoutOpeningChat()
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice)], LastUserId = Alice });
        using var session = new DesktopTestContext { UserId = Alice };
        var connecting = new TaskCompletionSource<MatrixClient>();
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance) { ConnectLegacy = (_, _) => connecting.Task };
        window.Start(_startup);
        var attempt = window.ConnectingLogin!.ResumeCommand.ExecutionTask!;
        var closing = window.CloseAsync();
        connecting.SetResult(session.Client);
        await closing;
        await attempt;
        await Assert.That(window.Chat).IsNull();
        await Assert.That(session.Client.HttpClientParameters.IsDisposed).IsTrue();
        await Assert.That(_data.LoadSettings().Accounts!.Single().UserId).IsEqualTo(Alice);
    }

    [Test]
    public async Task SwitchingWhileThePreferredAccountConnectsSurvivesItsLateSuccessAndLock()
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice), new(Bob)], LastUserId = Alice });
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var connecting = new TaskCompletionSource<MatrixClient>();
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => login.UserId == Alice ? connecting.Task : Task.FromResult(bob.Client),
        };
        window.Start(_startup);
        await Assert.That(window.ConnectingLogin!.UserId).IsEqualTo(Alice);
        window.OpenManageAccountsCommand.Execute(null);
        var dialog = window.ManageAccounts!;
        await Assert.That(dialog.Accounts[0].ConnectionText).IsEqualTo("Connecting…");
        await Assert.That(window.IsWorkspaceVisible).IsFalse();
        dialog.SwitchCommand.Execute(dialog.Accounts[1]);
        await Assert.That(window.IsWorkspaceVisible).IsTrue();
        var visible = window.Chat!;
        await Assert.That(visible.Client).IsSameReferenceAs(bob.Client);
        await Assert.That(window.ConnectingLogin).IsNull();
        connecting.SetResult(alice.Client);
        await Wait.UntilAsync(() => window.Accounts[0].Chat?.IsOnline == true);
        var hidden = window.Accounts[0].Chat!;
        await Assert.That(hidden.CanSeeChat).IsFalse();
        await Assert.That(window.Chat).IsSameReferenceAs(visible);
        await Assert.That(_data.LoadSettings().LastUserId).IsEqualTo(Bob);
        hidden.Presence.IsInvisibleMode = true;
        await Assert.That(_data.LoadSettings().Accounts![0].PresenceMode).IsEqualTo(PresenceMode.Invisible);
        await Assert.That(visible.Presence.Mode).IsEqualTo(PresenceMode.Online);
        hidden.SetConnection(ConnectionState.Locked, "Locked");
        await Wait.UntilAsync(() => window.Accounts[0].ConnectionText == "Locked");
        await Assert.That(window.Chat).IsSameReferenceAs(visible);
        await Assert.That(window.Login).IsNull();
        await window.CloseAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailureOfPreferredAccountOpensTheOtherRegardlessOfCompletionOrder(bool preferredFailsFirst)
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice), new(Bob)], LastUserId = Bob });
        using var alice = new DesktopTestContext { UserId = Alice };
        var connecting = new TaskCompletionSource<MatrixClient>();
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => login.UserId == Bob ? throw new IOException("No connection")
                : preferredFailsFirst ? connecting.Task : Task.FromResult(alice.Client),
        };
        window.Start(_startup);
        connecting.SetResult(alice.Client);
        await Wait.UntilAsync(() => window.Chat?.IsOnline == true);
        await Assert.That(window.SelectedAccount!.UserId).IsEqualTo(Alice);
        await Assert.That(window.Login).IsNull();
        window.OpenManageAccountsCommand.Execute(null);
        await Assert.That(window.ManageAccounts!.Accounts[1].ConnectionText).IsEqualTo("No connection");
        await window.CloseAsync();
    }

    [Test]
    public async Task TwoCommandLineAccountsKeepSeparateRecoveryFilesAndCloseDuringReconnect()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => Task.FromResult(login.UserId == Alice ? alice.Client : bob.Client),
        };
        var first = Path.Combine(_data.Directory, "alice.key");
        var second = Path.Combine(_data.Directory, "bob.key");
        window.Start(StartupOptions.Parse(["--user", Alice, "--password", "one", "--recovery-key-file", first,
            "--user", Bob, "--password", "two", "--recovery-key-file", second]));
        await Wait.UntilAsync(() => window.Accounts.All(a => a.Chat?.IsOnline == true));
        await Assert.That(window.SelectedAccount!.UserId).IsEqualTo(Alice);
        await Assert.That(_data.LoadSettings().Accounts!.Select(a => a.UserId)).IsEquivalentTo([Alice, Bob], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await window.Accounts[0].Chat!.KeepRecoveryKeyAsync("first");
        await window.Accounts[1].Chat!.KeepRecoveryKeyAsync("second");
        await Assert.That(File.ReadAllText(first)).IsEqualTo("first");
        await Assert.That(File.ReadAllText(second)).IsEqualTo("second");
        window.Accounts[1].Chat!.SetConnection(ConnectionState.Reconnecting);
        await window.CloseAsync();
        await Assert.That(bob.Client.HttpClientParameters.IsDisposed).IsTrue();
        await Assert.That(alice.Client.HttpClientParameters.IsDisposed).IsTrue();
    }

    [Test]
    public async Task AddingAnAccountKeepsTheChatUntilTheServerConfirmsADifferentIdentity()
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice)], LastUserId = Alice });
        using var alice = new DesktopTestContext { UserId = Alice };
        using var duplicate = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => Task.FromResult(login.Password == null ? alice.Client :
                login.UserId == "@Alice:example.org" ? duplicate.Client : bob.Client),
        };
        window.Start(_startup);
        await Wait.UntilAsync(() => window.Chat?.IsOnline == true);
        var original = window.Chat!;
        original.Join(new TestRoom(LastRoom, "Shared"));
        original.SelectedConversation = original.Rooms.Single();
        original.SelectedConversation.Draft = "Still writing";
        window.AddAccountCommand.Execute(null);
        await Assert.That(original.CanSeeChat).IsFalse();
        window.AccountLogin!.CancelCommand.Execute(null);
        await Assert.That(original.CanSeeChat).IsTrue();
        window.OpenManageAccountsCommand.Execute(null);
        window.ManageAccounts!.AddAccountCommand.Execute(null);
        var login = window.AccountLogin!;
        await Assert.That(login.Server).IsEmpty();
        await Assert.That(login.IsDialog).IsTrue();
        window.IsWindowActive = false;
        window.IsWindowActive = true;
        await Assert.That(original.CanSeeChat).IsFalse();

        login.Prefill("@Alice:example.org", Server);
        login.ShowPasswordStep();
        login.Password = "test";
        await login.SignInCommand.ExecuteAsync(null);
        await Assert.That(login.ErrorText).Contains("already connected");
        await Assert.That(duplicate.Client.HttpClientParameters.IsDisposed).IsTrue();
        await Assert.That(window.Chat).IsSameReferenceAs(original);
        await Assert.That(window.Accounts.Count).IsEqualTo(1);
        await Assert.That(alice.Client.HttpClientParameters.IsDisposed).IsFalse();

        login.UserId = "@Bob:example.org";
        login.Password = "test";
        await login.SignInCommand.ExecuteAsync(null);
        await Assert.That(window.AccountLogin).IsNull();
        await Assert.That(window.Chat!.Client).IsSameReferenceAs(bob.Client);
        await Assert.That(original.SelectedConversation.Draft).IsEqualTo("Still writing");
        var settings = _data.LoadSettings();
        await Assert.That(settings.LastUserId).IsEqualTo(Bob);
        await Assert.That(settings.Accounts!.Select(a => a.UserId)).IsEquivalentTo([Alice, Bob], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(settings.Accounts![1].Homeserver).IsEqualTo(Server);
        await window.CloseAsync();
    }

    [Test]
    public async Task CancellingAddAccountLeavesResumeAloneAndShutdownWaitsForTheLateClient()
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice)] });
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var resume = new TaskCompletionSource<MatrixClient>();
        var signIn = new TaskCompletionSource<MatrixClient>();
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => login.UserId == Alice ? resume.Task : signIn.Task,
        };
        window.Start(_startup);
        var original = window.ConnectingLogin!;
        window.OpenManageAccountsCommand.Execute(null);
        window.ManageAccounts!.AddAccountCommand.Execute(null);
        var login = window.AccountLogin!;
        login.Prefill(Bob, Server);
        login.ShowPasswordStep();
        login.Password = "test";
        var signingIn = login.SignInCommand.ExecuteAsync(null);
        login.CancelCommand.Execute(null);
        await Assert.That(window.AccountLogin).IsNull();
        await Assert.That(window.ConnectingLogin).IsSameReferenceAs(original);
        resume.SetResult(alice.Client);
        await original.ResumeCommand.ExecutionTask!;
        await Assert.That(window.Chat?.Client).IsSameReferenceAs(alice.Client);

        var closing = window.CloseAsync();
        await Assert.That(closing.IsCompleted).IsFalse();
        signIn.SetResult(bob.Client);
        await closing;
        await Assert.That(signingIn.IsCompletedSuccessfully).IsTrue();
        await Assert.That(bob.Client.HttpClientParameters.IsDisposed).IsTrue();
        await Assert.That(window.Accounts.Single().UserId).IsEqualTo(Alice);
    }

    [Test]
    public async Task ConfirmedSignInSupersedesTheSameAccountsPendingResume()
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice)] });
        using var original = new DesktopTestContext { UserId = Alice };
        using var replacement = new DesktopTestContext { UserId = Alice };
        var resume = new TaskCompletionSource<MatrixClient>();
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => login.Password == null ? resume.Task : Task.FromResult(replacement.Client),
        };
        window.Start(_startup);
        var attempt = window.ConnectingLogin!.ResumeCommand;
        window.AddAccountCommand.Execute(null);
        var login = window.AccountLogin!;
        login.Prefill("@Alice:example.org", Server);
        login.ShowPasswordStep();
        login.Password = "test";
        await login.SignInCommand.ExecuteAsync(null);
        await Assert.That(attempt.IsCancellationRequested).IsTrue();
        resume.SetResult(original.Client);
        await attempt.ExecutionTask!;
        await Assert.That(original.Client.HttpClientParameters.IsDisposed).IsTrue();
        await Assert.That(window.Chat?.Client).IsSameReferenceAs(replacement.Client);
        await Assert.That(window.Accounts.Single().CanSwitch).IsFalse();
        await Assert.That(window.ConnectingLogin).IsNull();
        await Assert.That(window.Login).IsNull();
        await window.CloseAsync();
    }

    [Test]
    public async Task DisconnectKeepsTheDeviceAndOnlyResumesTheOtherAccountOnRestart()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var entry = window.Accounts[0];
        await window.DisconnectAccountCommand.ExecuteAsync(entry);
        await Assert.That(entry.ConnectionAction).IsEqualTo("Connect");
        await Assert.That(window.Chat!.Client).IsSameReferenceAs(bob.Client);
        await Assert.That(alice.Context.Requests.Any(r => r.Path.EndsWith("/logout"))).IsFalse();
        await window.CloseAsync();

        using var resumedBob = new DesktopTestContext { UserId = Bob };
        using var resumedAlice = new DesktopTestContext { UserId = Alice };
        var attempts = new List<string>();
        var restarted = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) =>
            {
                attempts.Add(login.UserId);
                return Task.FromResult(login.UserId == Bob ? resumedBob.Client : resumedAlice.Client);
            },
        };
        restarted.Start(_startup);
        await Assert.That(attempts.Single()).IsEqualTo(Bob);
        restarted.OpenManageAccountsCommand.Execute(null);
        restarted.ManageAccounts!.RecoverCommand.Execute(restarted.Accounts[0]);
        await Assert.That(restarted.Accounts[0].Chat!.Client).IsSameReferenceAs(resumedAlice.Client);
        await Assert.That(restarted.Chat!.Client).IsSameReferenceAs(resumedBob.Client);
        await Assert.That(_data.LoadSettings().Accounts![0].StayDisconnected).IsFalse();
        await restarted.CloseAsync();
    }

    [Test]
    public async Task LastDisconnectLeavesAccountPickerAvailableAcrossRestarts()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        await window.DisconnectAccountCommand.ExecuteAsync(window.Accounts[1]);
        await Assert.That(window.Chat!.Client).IsSameReferenceAs(alice.Client);
        await window.DisconnectAccountCommand.ExecuteAsync(window.Accounts[0]);
        await Assert.That(window.AllAccountsDisconnected).IsTrue();
        await Assert.That(window.Login).IsNull();
        await window.CloseAsync();

        using var resumed = new DesktopTestContext { UserId = Bob };
        var restarted = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (_, _) => Task.FromResult(resumed.Client),
        };
        restarted.Start(_startup);
        await Assert.That(restarted.AllAccountsDisconnected).IsTrue();
        await Assert.That(restarted.ManageAccounts!.Accounts.All(a => a.ConnectionAction == "Connect")).IsTrue();
        restarted.ManageAccounts.RecoverCommand.Execute(restarted.Accounts[1]);
        await Assert.That(restarted.Chat!.Client).IsSameReferenceAs(resumed.Client);
        await Assert.That(restarted.AllAccountsDisconnected).IsFalse();
        await Assert.That(restarted.ManageAccounts).IsNull();
        await restarted.CloseAsync();
    }

    [Test]
    public async Task DisconnectingTheLastFailedAccountStopsAutomaticResumeUntilConnect()
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice) { Homeserver = Server, LastRoomId = LastRoom }] });
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (_, _) => throw new HttpRequestException("Offline"),
        };
        window.Start(_startup);
        var entry = window.Accounts.Single();
        await Assert.That(window.Login?.ErrorText).IsEqualTo("Offline");
        await Assert.That(entry.HasAccountMenu).IsTrue();
        window.OpenManageAccountsCommand.Execute(null);
        await window.DisconnectAccountCommand.ExecuteAsync(entry);
        await Assert.That(window.Login).IsNull();
        await Assert.That(window.AllAccountsDisconnected).IsTrue();
        await Assert.That(entry.ConnectionAction).IsEqualTo("Connect");
        await Assert.That(entry.ConnectionText).IsEqualTo("Disconnected");
        await window.CloseAsync();

        using var alice = new DesktopTestContext { UserId = Alice };
        var restarted = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (_, _) => Task.FromResult(alice.Client),
        };
        restarted.Start(_startup);
        var saved = restarted.Accounts.Single();
        await Assert.That(saved.ConnectionAction).IsEqualTo("Connect");
        await Assert.That(saved.Settings.LastRoomId).IsEqualTo(LastRoom);
        await Assert.That(saved.Settings.Homeserver).IsEqualTo(Server);
        restarted.ManageAccounts!.RecoverCommand.Execute(saved);
        await Assert.That(restarted.Chat?.Client).IsSameReferenceAs(alice.Client);
        await restarted.CloseAsync();
    }

    [Test]
    public async Task RetryResumesOnlyTheFailedAccountWithoutChangingTheActiveChat()
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice), new(Bob)], LastUserId = Alice });
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var retry = new TaskCompletionSource<MatrixClient>();
        var attempts = 0;
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => login.UserId == Alice ? Task.FromResult(alice.Client)
                : ++attempts == 1 ? throw new HttpRequestException("Offline") : retry.Task,
        };
        window.Start(_startup);
        window.OpenManageAccountsCommand.Execute(null);
        var entry = window.Accounts[1];
        await Assert.That(entry.ConnectionAction).IsEqualTo("Retry");
        window.ManageAccounts!.RecoverCommand.Execute(entry);
        await Assert.That(entry.ConnectionText).IsEqualTo("Connecting…");
        await Assert.That(entry.ConnectionAction).IsEqualTo("Cancel");
        await Assert.That(entry.HasAccountMenu).IsFalse();
        retry.SetResult(bob.Client);
        await Wait.UntilAsync(() => entry.CanSwitch);
        await Assert.That(entry.ConnectionAction).IsNull();
        await Assert.That(window.Chat!.Client).IsSameReferenceAs(alice.Client);
        await Assert.That(_data.LoadSettings().LastUserId).IsEqualTo(Alice);
        await window.CloseAsync();
    }

    [Test]
    public async Task ExpiredAccountCanSignInAgainFromManageAccountsWithoutLosingItsSettings()
    {
        _data.SaveSettings(new AppSettings { Accounts = [new(Alice), new(Bob) { Homeserver = Server, PresenceMode = PresenceMode.Invisible }], LastUserId = Alice });
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        using var replacement = new DesktopTestContext { UserId = Bob };
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => Task.FromResult(login.UserId == Alice ? alice.Client : login.Password == null ? bob.Client : replacement.Client),
        };
        window.Start(_startup);
        var entry = window.Accounts[1];
        await Wait.UntilAsync(() => entry.Chat?.IsOnline == true);
        bob.Client.UpdateWriter.Complete(new SessionEndedException("Device removed"));
        await Wait.UntilAsync(() => entry.Chat == null && entry.ConnectionText == "Device removed");
        window.OpenManageAccountsCommand.Execute(null);
        await Assert.That(entry.ConnectionAction).IsEqualTo("Sign in…");
        window.ManageAccounts!.RecoverCommand.Execute(entry);
        var login = window.AccountLogin!;
        await Assert.That(login.Server).IsEqualTo(Server);
        await Assert.That(login.UserId).IsEqualTo(Bob);
        login.CancelCommand.Execute(null);
        await Assert.That(window.AccountLogin).IsNull();
        await Assert.That(window.Chat!.CanSeeChat).IsTrue();
        await Assert.That(entry.ConnectionText).IsEqualTo("Device removed");
        window.OpenManageAccountsCommand.Execute(null);
        window.ManageAccounts!.RecoverCommand.Execute(entry);
        login = window.AccountLogin!;
        login.ShowPasswordStep();
        login.Password = "test";
        await login.SignInCommand.ExecuteAsync(null);
        await Assert.That(window.SelectedAccount).IsSameReferenceAs(entry);
        await Assert.That(window.Chat!.Presence.Mode).IsEqualTo(PresenceMode.Invisible);
        await Assert.That(window.Accounts.Count).IsEqualTo(2);
        await window.CloseAsync();
    }

    private async Task<MainWindowViewModel> StartPairAsync(DesktopTestContext alice, DesktopTestContext bob, Func<DateTimeOffset>? getNow = null,
        bool showIssueWarnings = false, MemberSort memberSort = MemberSort.Name)
    {
        _data.SaveSettings(new AppSettings
        {
            Accounts = [new(Alice), new(Bob)],
            LastUserId = Alice,
            PlaySound = false,
            ShowIssueWarnings = showIssueWarnings,
            MemberSort = memberSort,
        });
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            GetNow = getNow,
            ConnectLegacy = (login, _) => Task.FromResult(login.UserId == Alice ? alice.Client : bob.Client),
        };
        window.Start(_startup);
        await Wait.UntilAsync(() => window.Accounts.All(a => a.Chat?.IsOnline == true));
        return window;
    }

    [Test]
    public async Task MalformedEventsWaitForOtherDialogsAndUpdatesContinueUntilAndAfterDismissal()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob, showIssueWarnings: true);
        var chat = window.Chat!;
        chat.OpenJoinRoomsCommand.Execute(null);
        window.OpenAboutCommand.Execute(null);
        alice.Client.ReportIssue(Models.ClientIssueKind.MalformedEvent, "Skipped event", details: "{\"origin_server_ts\":1.5}");
        alice.Client.UpdateWriter.TryWrite(new Models.ConnectionChanged(false, null));
        await Wait.UntilAsync(() => !chat.IsOnline);
        await Assert.That(chat.Question).IsNull();
        chat.JoinRooms!.CloseCommand.Execute(null);
        await Assert.That(chat.Question).IsNull();
        window.About!.CloseCommand.Execute(null);
        var warning = chat.Question!;
        await Assert.That(warning.AccountId).IsEqualTo(Alice);
        await Assert.That(warning.Title).Contains("unreadable event");
        await Assert.That(warning.EnterChoice).IsNull();
        await Assert.That(chat.CanSeeChat).IsFalse();

        for (var i = 0; i < 10; i++)
            alice.Client.ReportIssue(Models.ClientIssueKind.MalformedEvent, "Another skipped event");
        alice.Client.UpdateWriter.TryWrite(new Models.ConnectionChanged(true, null));
        await Wait.UntilAsync(() => chat.IsOnline);
        await Assert.That(chat.Question).IsSameReferenceAs(warning);
        await Assert.That(warning.Report!.Summary).IsEqualTo("Skipped event");
        await Assert.That(warning.Report.Details).Contains("origin_server_ts");
        await Assert.That(window.Troubleshooting.Reports.Contains(warning.Report)).IsFalse();
        await warning.AnswerCommand.ExecuteAsync(warning.Choices[0]);
        await Assert.That(chat.Question).IsNull();
        await Assert.That(chat.CanSeeChat).IsTrue();
        alice.Client.ReportIssue(Models.ClientIssueKind.MalformedResponse, "Invalid response");
        await Wait.UntilAsync(() => chat.Question != null);
        await Assert.That(chat.Question!.Title).Contains("sync response");
        await Assert.That(chat.Question.Report!.Summary).IsEqualTo("Invalid response");
        await window.CloseAsync();
    }

    [Test]
    public async Task TurningOffWarningsAlsoClearsPendingWarningsForOtherAccounts()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob, showIssueWarnings: true);
        var selected = window.Chat!;
        var hidden = window.Accounts[1].Chat!;
        var issue = new Models.ClientIssue(Models.ClientIssueKind.MalformedEvent, "Skipped event", null, null, null, null, null);
        hidden.Apply(issue);
        await Assert.That(hidden.Question).IsNull();
        await Assert.That(window.Chat).IsSameReferenceAs(selected);
        await Assert.That(selected.CanSeeChat).IsTrue();
        selected.Apply(issue);
        var first = selected.Question!;
        await first.AnswerCommand.ExecuteAsync(first.Choices.Single(c => c.Text == "Turn off warnings"));
        await Assert.That(selected.Question).IsNull();
        await Assert.That(_data.LoadSettings().ShowIssueWarnings).IsFalse();
        window.ActivateChat(hidden);
        await Assert.That(hidden.Question).IsNull();
        hidden.Apply(issue);
        await Assert.That(hidden.Question).IsNull();
        await Assert.That(window.Troubleshooting.UnreadableEvents).IsEqualTo(3);
        await window.CloseAsync();
    }

    [Test]
    public async Task TroubleshootingCountsAcrossAccountsButOnlyKeepsTenRecentReportsWithoutInterruptingChatByDefault()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var selected = window.Chat!;
        for (var i = 1; i <= 11; i++)
            selected.Apply(new Models.ClientIssue(Models.ClientIssueKind.MalformedEvent, $"Event {i}", null, null, null, null, null));
        await Assert.That(selected.Question).IsNull();
        var problems = window.Troubleshooting;
        var hidden = window.Accounts[1].Chat!;
        hidden.Apply(new Models.ClientIssue(Models.ClientIssueKind.DecryptionFailed, "No key", null, null, null, null, null));
        hidden.Apply(new Models.ClientIssue(Models.ClientIssueKind.MalformedResponse, "Invalid response", null, null, null, null, null, "<html>"));
        await Assert.That(problems.UnreadableEvents).IsEqualTo(11);
        await Assert.That(problems.InvalidResponses).IsEqualTo(1);
        await Assert.That(problems.Reports.Count).IsEqualTo(10);
        await Assert.That(problems.Reports[0].AccountId).IsEqualTo(Bob);
        await Assert.That(problems.Reports[0].Details).Contains("<html>");
        await Assert.That(problems.Reports[1].Summary).IsEqualTo("Event 11");
        await Assert.That(problems.Reports[^1].Summary).IsEqualTo("Event 3");
        await window.CloseAsync();
    }

    [Test]
    public async Task ActivityKeepsBothAccountsOnlineAndRespectsManualPresence()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var now = DateTimeOffset.UtcNow;
        var window = await StartPairAsync(alice, bob, () => now);
        var selected = window.Chat!.Presence;
        var hidden = window.Accounts[1].Chat!.Presence;
        now = now.AddMinutes(4);
        window.ReportActivity();
        now = now.AddMinutes(2);
        hidden.CheckIdle();
        await Assert.That(hidden.IsOnline).IsTrue();

        window.IsWindowActive = false;
        now = now.AddMinutes(5);
        selected.CheckIdle();
        hidden.CheckIdle();
        await Assert.That(selected.IsIdle && hidden.IsIdle).IsTrue();
        window.IsWindowActive = true;
        await Assert.That(selected.IsOnline && hidden.IsOnline).IsTrue();

        selected.IsAwayMode = true;
        hidden.IsInvisibleMode = true;
        window.ReportActivity();
        await Assert.That(selected.IsAway).IsTrue();
        await Assert.That(hidden.IsOffline).IsTrue();
        await window.CloseAsync();
    }

    [Test]
    public async Task MemberListSettingsAreSharedAcrossAccountsAndSaved()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob, memberSort: MemberSort.Presence);
        var selected = window.Chat!;
        var hidden = window.Accounts[1].Chat!;
        await Assert.That(selected.MemberSort).IsEqualTo(MemberSort.Presence);
        await Assert.That(hidden.MemberSort).IsEqualTo(MemberSort.Presence);

        selected.MemberSort = MemberSort.LastActive;
        await Assert.That(hidden.MemberSort).IsEqualTo(MemberSort.LastActive);
        selected.MemberListWidth = 300;
        await Assert.That(hidden.MemberListWidth).IsEqualTo(300);
        var saved = _data.LoadSettings();
        await Assert.That(saved.MemberSort).IsEqualTo(MemberSort.LastActive);
        await Assert.That(saved.MemberListWidth).IsEqualTo(300);
        await window.CloseAsync();
    }

    [Test]
    public async Task ChangingAColorRefreshesMemberAndDirectChatMenusOnTheOtherAccount()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var hidden = window.Accounts[1].Chat!;
        var carol = new ChatUser("@carol:example.org", "Carol");
        hidden.Join(new TestRoom(LastRoom, "Carol", IsDirect: true) { Members = [carol] });
        var direct = hidden.Rooms.Single();
        hidden.SelectedConversation = direct;
        window.Chat!.IsMemberListOpen = true;
        await Wait.UntilAsync(() => hidden.Members.Any(m => m.User.UserId == carol.UserId));
        var member = hidden.Members.Single(m => m.User.UserId == carol.UserId);
        var memberColors = new List<bool>();
        var directColors = new List<bool>();
        member.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(member.HasCustomColor))
                memberColors.Add(member.HasCustomColor);
        };
        direct.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(direct.HasCustomDirectPartnerColor))
                directColors.Add(direct.HasCustomDirectPartnerColor);
        };
        window.Chat.SetUserColor(carol.UserId, "#036861");
        window.Chat.SetUserColor(carol.UserId, null);
        await Assert.That(memberColors.SequenceEqual([true, false])).IsTrue();
        await Assert.That(directColors.SequenceEqual([true, false])).IsTrue();
        await window.CloseAsync();
    }

    [Test]
    public async Task ClosingTheLastVisitedRoomClearsOnlyThatAccountsStartupSelection()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        foreach (var account in window.Accounts)
        {
            var chat = account.Chat!;
            chat.Join(new TestRoom(LastRoom, "Shared"));
            chat.SelectedConversation = chat.Rooms.Single();
        }
        window.Accounts[1].Chat!.SidebarEntries.Single(row => row.IsOpenRoom).CloseRoomCommand.Execute(null);
        var saved = _data.LoadSettings().Accounts!;
        await Assert.That(saved[0].LastRoomId).IsEqualTo(LastRoom);
        await Assert.That(saved[1].LastRoomId).IsNull();
        await Assert.That(window.Chat!.SelectedConversation!.Room.RoomId).IsEqualTo(LastRoom);
        await window.CloseAsync();
    }

    [Test]
    public async Task EachAccountRestoresItsOwnCollapsedBranches()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        static RoomGroupViewModel AddSpace(ChatViewModel chat)
        {
            chat.Join(new TestRoom(LastRoom, "Shared") { IsFavourite = true });
            chat.ApplySpaces([chat.Space("!space:example.org", "Work", [LastRoom])]);
            return chat.SidebarEntries.Select(row => row.Item).OfType<RoomGroupViewModel>().Single(group => group.IsSpace);
        }

        var space = AddSpace(window.Chat!);
        space.ToggleCollapseCommand.Execute(null);
        window.Chat!.JoinedRoomsGroup.ToggleCollapseCommand.Execute(null);
        window.Accounts[1].Chat!.OpenRoomsGroup.ToggleCollapseCommand.Execute(null);
        window.ToggleAccountCommand.Execute(window.Accounts[1]);
        await window.CloseAsync();

        using var nextAlice = new DesktopTestContext { UserId = Alice };
        using var nextBob = new DesktopTestContext { UserId = Bob };
        var resumed = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (login, _) => Task.FromResult(login.UserId == Alice ? nextAlice.Client : nextBob.Client),
        };
        resumed.Start(_startup);
        await Wait.UntilAsync(() => resumed.Accounts.All(a => a.Chat?.IsOnline == true));
        await Assert.That(resumed.Accounts[1].IsExpanded).IsFalse();
        await Assert.That(resumed.Accounts[1].Chat!.OpenRoomsGroup.IsCollapsed).IsTrue();
        await Assert.That(AddSpace(resumed.Accounts[1].Chat!).IsCollapsed).IsFalse();
        await Assert.That(resumed.Chat!.JoinedRoomsGroup.IsCollapsed).IsTrue();
        await Assert.That(resumed.Chat.OpenRoomsGroup.IsCollapsed).IsFalse();
        resumed.Chat.JoinedRoomsGroup.ToggleCollapseCommand.Execute(null);
        await Assert.That(AddSpace(resumed.Chat).IsCollapsed).IsTrue();
        await resumed.CloseAsync();
    }

    [Test]
    public async Task TwoSetupsKeepTheirKeysAndApplyAnIdentityChangeAfterAcknowledgement()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var first = window.Accounts[0];
        var second = window.Accounts[1];
        first.Chat!.Apply(new Models.EncryptionChanged(Models.EncryptionState.AccountNotSetUp));
        second.Chat!.Apply(new Models.EncryptionChanged(Models.EncryptionState.AccountNotSetUp));
        var aliceScreen = first.Chat.SecurityScreen!;
        var bobScreen = second.Chat.SecurityScreen!;
        await Assert.That(bobScreen.SetUpCommand.ExecutionTask == null).IsTrue();
        await aliceScreen.SetUpCommand.ExecutionTask!;
        await aliceScreen.ShowRecoveryKeyAsync("Alice's key");
        window.OpenManageAccountsCommand.Execute(null);
        window.ManageAccounts!.SignOutCommand.Execute(first);
        await Assert.That(first.Chat.AccountQuestion).IsNull();
        window.ManageAccounts.SwitchCommand.Execute(second);
        await bobScreen.SetUpCommand.ExecutionTask!;
        await bobScreen.ShowRecoveryKeyAsync("Bob's key");
        first.Chat.Apply(new Models.EncryptionChanged(Models.EncryptionState.Operational));
        first.Chat.Apply(new Models.EncryptionChanged(Models.EncryptionState.IdentityChanged));
        await Assert.That(window.Chat!.SecurityScreen!.UserId).IsEqualTo(Bob);
        await Assert.That(window.Chat.SecurityScreen.RecoveryKey).IsEqualTo("Bob's key");
        bobScreen.ContinueCommand.Execute(null);
        await Assert.That(window.Chat.SecurityScreen).IsNull();
        await Assert.That(first.Chat.SecurityReminder).IsNotNull();
        window.ToggleAccountCommand.Execute(first);
        await Assert.That(window.Chat!.SecurityScreen!.UserId).IsEqualTo(Alice);
        await Assert.That(window.Chat.SecurityScreen.RecoveryKey).IsEqualTo("Alice's key");
        aliceScreen.ContinueCommand.Execute(null);
        await Assert.That(window.Chat.SecurityScreen!.IsWarningNotice).IsTrue();
        await Assert.That(window.Chat.SecurityScreen.IsVerifying).IsTrue();
        await window.CloseAsync();
    }

    [Test]
    public async Task InactiveSettingsAndQuestionsLeaveTheConversationAndRoomQuestionsAlone()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var visible = window.Chat!;
        visible.Join(new TestRoom(LastRoom, "Project"));
        visible.SelectedConversation = visible.Rooms.Single();
        visible.SelectedConversation.Draft = "From Alice";
        var second = window.Accounts[1];
        var hidden = second.Chat!;
        hidden.Join(new TestRoom(LastRoom, "Project"));
        hidden.AskToLeave(hidden.Rooms.Single());
        var roomQuestion = hidden.Question;
        window.OpenManageAccountsCommand.Execute(null);
        window.ManageAccounts!.OpenAccountSettingsCommand.Execute(second);
        await Assert.That(window.AccountDialogOwner?.AccountSettings?.Chat).IsSameReferenceAs(hidden);
        await Assert.That(window.Chat).IsSameReferenceAs(visible);
        await Assert.That(visible.CanSeeChat).IsFalse();
        hidden.AccountSettings!.Devices.AskToResetEncryptionCommand.Execute(null);
        var question = window.AccountDialogOwner!.AccountQuestion!;
        await Assert.That(question.AccountId).IsEqualTo(Bob);
        await Assert.That(question.IsPassword).IsTrue();
        await question.AnswerCommand.ExecuteAsync(question.Choices[0]);
        await Assert.That(window.AccountDialogOwner).IsSameReferenceAs(hidden);
        hidden.AccountSettings.CloseCommand.Execute(null);
        await Assert.That(window.AccountDialogOwner).IsNull();
        await Assert.That(hidden.Question).IsSameReferenceAs(roomQuestion);
        await Assert.That(visible.CanSeeChat).IsTrue();
        await Assert.That(window.Chat!.SelectedConversation?.Draft).IsEqualTo("From Alice");
        await Assert.That(_data.LoadSettings().LastUserId).IsEqualTo(Alice);
        await window.CloseAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SigningOutOneAccountLeavesTheOtherUntilItAlsoSignsOut(bool activeFirst)
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var target = window.Accounts[activeFirst ? 0 : 1];
        var remaining = window.Accounts[activeFirst ? 1 : 0];
        if (!activeFirst)
            target.Chat!.Apply(new Models.EncryptionChanged(Models.EncryptionState.DeviceNotVerified));

        async Task SignOutAsync(AccountEntry account)
        {
            var selected = window.Chat;
            window.OpenManageAccountsCommand.Execute(null);
            window.ManageAccounts!.SignOutCommand.Execute(account);
            await Assert.That(window.Chat).IsSameReferenceAs(selected);
            var question = window.AccountDialogOwner!.AccountQuestion!;
            await Assert.That(question.Title).IsEqualTo($"Sign out {account.UserId}?");
            await question.AnswerCommand.ExecuteAsync(question.Choices.Single(c => c.IsAccent));
            await Assert.That(window.AccountDialogOwner).IsNull();
        }

        var otherChat = remaining.Chat!;
        await SignOutAsync(target);
        await Assert.That(window.Chat).IsSameReferenceAs(otherChat);
        await Assert.That(otherChat.Lifetime.IsCancellationRequested).IsFalse();
        await Assert.That(_data.LoadSettings().Accounts!.Single().UserId).IsEqualTo(remaining.UserId);
        await SignOutAsync(remaining);
        await Assert.That(window.Chat).IsNull();
        await Assert.That(window.Login!.UserId).IsEqualTo(remaining.UserId);
        await Assert.That(_data.LoadSettings().Accounts).IsEmpty();
        await window.CloseAsync();
    }

    [Test]
    public async Task GoingStraightToAnotherAccountsSpaceSkipsItsUnreadChatAndKeepsBothDrafts()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var first = window.Chat!;
        var second = window.Accounts[1].Chat!;
        var shared = new TestRoom(LastRoom, "Shared");
        first.Join(shared);
        first.SelectedConversation = first.Rooms.Single();
        first.SelectedConversation.Draft = "From Alice";
        second.Join(shared with { HasUnread = true, NotificationCount = 1 });
        var skipped = second.Rooms.Single();
        second.SelectedConversation = skipped;
        var project = new TestRoom("!project:example.org", "Project");
        second.Join(project);
        second.ApplySpaces([second.Space("!space:example.org", "Work", [project.RoomId])]);
        var account = window.Accounts[1];
        window.ToggleAccountCommand.Execute(account);
        await Assert.That(window.Navigation.OfType<SidebarEntry>().Any(row => row.Chat == second)).IsFalse();
        window.ToggleAccountCommand.Execute(account);
        await Assert.That(window.Chat).IsSameReferenceAs(first);
        SidebarEntry Entry(ChatViewModel chat, string name) => window.Navigation.OfType<SidebarEntry>()
            .Single(row => row.Chat == chat && !row.IsOpenRoom && row.Item is RoomViewModel room && room.Name == name);
        var space = second.SidebarEntries.Select(e => e.Item).OfType<RoomGroupViewModel>().Single(g => g.IsSpace);
        if (space.IsCollapsed)
            space.ToggleCollapseCommand.Execute(null);
        window.OpenEntry(Entry(second, "Project"));

        await Assert.That(window.Chat).IsSameReferenceAs(second);
        await Assert.That(second.SelectedConversation?.Title).IsEqualTo("Project");
        await Assert.That(skipped.HasUnread).IsTrue();
        await Assert.That(skipped.Model.ReadState.ReceiptEventId).IsNull();
        var selected = window.Navigation.OfType<SidebarEntry>().Single(row => row.IsSelected);
        await Assert.That(selected.IsOpenRoom).IsTrue();
        await Assert.That(selected.Item).IsSameReferenceAs(Entry(second, "Project").Item);
        await Assert.That(alice.Context.Requests.Last(r => r.Path.Contains("/typing/")).Body).Contains("false");
        await Assert.That(_data.LoadSettings().LastUserId).IsEqualTo(Bob);

        window.OpenEntry(Entry(second, "Shared"));
        await Assert.That(second.SelectedConversation).IsSameReferenceAs(skipped);
        skipped.Draft = "From Bob";
        window.OpenEntry(Entry(first, "Shared"));
        await Assert.That(window.Chat!.SelectedConversation?.Draft).IsEqualTo("From Alice");
        second.Receive(shared, second.Message(shared, "$alert", first.CurrentUser, "Hello", mentionsMe: true));
        await Assert.That(window.WindowTitle).IsEqualTo("* Shared");
        window.IsWindowActive = false;
        window.IsWindowActive = true;
        await Assert.That(window.WindowTitle).IsEqualTo("* Shared");
        window.OpenEntry(Entry(second, "Shared"));
        await Assert.That(window.WindowTitle).IsEqualTo("Shared");
        await Assert.That(window.Chat!.SelectedConversation?.Draft).IsEqualTo("From Bob");
        await window.CloseAsync();
    }

    [Test]
    public async Task SwitchingWithRoomDialogsWaitsForTheLastDialogBeforeReadingTheThread()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var chat = window.Accounts[1].Chat!;
        chat.Join(new TestRoom(LastRoom, "Project") { ThreadUnreadCounts = new Dictionary<string, Models.UnreadCount> { ["$root"] = new(1, 0) } });
        var room = chat.Rooms.Single();
        var thread = room.GetOrCreateThread("$root");
        chat.SelectedConversation = thread;
        chat.OpenJoinRoomsCommand.Execute(null);
        window.ActivateChat(chat);
        chat.AskToLeave(room);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        window.IsWindowActive = false;
        window.IsWindowActive = true;
        await Assert.That(thread.HasUnread).IsTrue();
        await Assert.That(bob.Context.Requests.Any(r => r.Path.Contains("/receipt/"))).IsFalse();

        bob.RespondOnce("/m.thread", new { chunk = new[] { DesktopTestContext.TextEvent("$reply", "Hi", "$root") } });
        chat.JoinRooms!.CloseCommand.Execute(null);
        await Wait.UntilAsync(() => room.Model.ReadState.GetThreadReceipt("$root") == "$reply");
        await Assert.That(thread.HasUnread).IsFalse();
        await window.CloseAsync();
    }

    [Test]
    public async Task ClosingAWindowDialogKeepsTheConversationHiddenBehindAnIncomingQuestion()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var chat = window.Chat!;
        var project = new TestRoom(LastRoom, "Project");
        chat.Join(project);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        window.OpenAboutCommand.Execute(null);
        await Assert.That(room.IsSeen).IsFalse();
        chat.AskToLeave(room);
        window.About!.CloseCommand.Execute(null);
        chat.Client.CacheMessage(project, "$alert", "Hello");
        room.Model.ReadState.Add("$alert", isOwn: false, isMessage: true, isThreadReply: false);
        chat.Receive(project, chat.Message(project, "$alert", window.Accounts[1].Chat!.CurrentUser, "Hello", mentionsMe: true));
        await Assert.That(chat.HasMessagesWhileAway).IsTrue();
        await Assert.That(room.Model.ReadState.ReceiptEventId).IsNull();
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        await Wait.UntilAsync(() => room.Model.ReadState.ReceiptEventId == "$alert");
        await Assert.That(chat.HasMessagesWhileAway).IsFalse();
        await window.CloseAsync();
    }

    [Test]
    public async Task HiddenRoomAndThreadKeepTheirUnreadStateUntilSelectedInTheActiveWindow()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        var visible = window.Chat!;
        var hidden = window.Accounts[1].Chat!;
        var shared = new TestRoom(LastRoom, "Shared", HasUnread: true, NotificationCount: 1);
        visible.Join(shared);
        hidden.Join(shared with { ThreadUnreadCounts = new Dictionary<string, Models.UnreadCount> { ["$root"] = new(1, 0) } });
        visible.SelectedConversation = visible.Rooms.Single();
        var room = hidden.Rooms.Single();
        hidden.SelectedConversation = room;
        await Assert.That(room.HasUnread).IsTrue();
        var thread = room.GetOrCreateThread("$root");
        hidden.SelectedConversation = thread;
        window.IsWindowActive = false;
        window.IsWindowActive = true;
        await Assert.That(thread.HasUnread).IsTrue();
        await Assert.That(room.Model.ReadState.ReceiptEventId).IsNull();
        await Assert.That(bob.Context.Requests.Any(r => r.Path.Contains("/receipt/"))).IsFalse();
        window.IsWindowActive = false;
        window.OpenEntry(hidden.SidebarEntries.Single(entry => entry.Item == thread));
        await Assert.That(thread.HasUnread).IsTrue();
        thread.IsAtNewest = false;
        window.IsWindowActive = true;
        await Assert.That(thread.HasUnread).IsTrue();
        bob.RespondOnce("/m.thread", new { chunk = new[] { DesktopTestContext.TextEvent("$reply", "Hi", "$root") } });
        thread.IsAtNewest = true;
        await Wait.UntilAsync(() => room.Model.ReadState.GetThreadReceipt("$root") == "$reply");
        await Assert.That(thread.HasUnread).IsFalse();
        await Assert.That(visible.CanSeeChat).IsFalse();
        await window.CloseAsync();
    }

    [Test]
    public async Task AccountDividersAndDisplayNamesFollowAccountState()
    {
        using var alice = new DesktopTestContext { UserId = Alice };
        using var bob = new DesktopTestContext { UserId = Bob };
        var window = await StartPairAsync(alice, bob);
        await Assert.That(window.Accounts[0].ShowDivider).IsFalse();
        await Assert.That(window.Accounts[1].ShowDivider).IsTrue();
        await Assert.That(window.Accounts[0].DisplayName).IsEqualTo(alice.Client.CurrentUser.DisplayName);

        await window.DisconnectAccountCommand.ExecuteAsync(window.Accounts[0]);
        await Assert.That(window.Accounts[0].DisplayName).IsEqualTo(Alice);

        await window.CloseAsync();
    }

    [Test]
    public async Task StartupOptionsSplitRepeatedPerAccountFlags()
    {
        var options = StartupOptions.Parse([
            "--homeserver", "http://127.0.0.1:8008", "--user", Alice, "--password", "a",
            "--homeserver", "http://127.0.0.1:8009", "--user", Bob, "--password", "b",
        ]);
        await Assert.That(options.Accounts.Count).IsEqualTo(2);
        await Assert.That(options.Accounts[0]).IsEqualTo(new StartupAccount(Alice, "a", "http://127.0.0.1:8008"));
        await Assert.That(options.Accounts[1]).IsEqualTo(new StartupAccount(Bob, "b", "http://127.0.0.1:8009"));
    }
}
