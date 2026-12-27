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
        window.Start(_startup with { UserId = Alice, Homeserver = Server, Password = "test" });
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
    public async Task CommandLineLoginUsesTheConfirmedIdAndSignOutKeepsOnlyHints()
    {
        using var session = new DesktopTestContext { UserId = Alice };
        var window = new MainWindowViewModel(_data, NullLoggerFactory.Instance)
        {
            ConnectLegacy = (_, _) => Task.FromResult(session.Client),
        };
        window.Start(_startup with { UserId = "@Alice:example.org", Homeserver = Server, Password = "test" });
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
    public async Task OnlySelectedAccountStartsAndItsChangesAndRemovalLeaveTheOtherAccountIntact()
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
        await Assert.That(window.Accounts[0].Attempt).IsNull();
        await Assert.That(window.SelectedAccount!.State).IsEqualTo(ConnectionState.Connecting);
        connecting.SetResult(bob.Client);
        await Wait.UntilAsync(() => window.Chat?.IsOnline == true);
        var chat = window.Chat!;
        chat.Join(new TestRoom("!bob:example.org", "Bob's room"));
        chat.SelectedConversation = chat.Rooms.Single();
        chat.Presence.IsInvisibleMode = true;
        chat.RoomListWidth = 300;
        var saved = _data.LoadSettings();
        await Assert.That(saved.RoomListWidth).IsEqualTo(300);
        await Assert.That(saved.Accounts![0]).IsEqualTo(alice);
        await Assert.That(saved.Accounts[1]).IsEqualTo(new AccountSettings(Bob)
        {
            LastRoomId = "!bob:example.org", PresenceMode = PresenceMode.Invisible,
        });

        await chat.SignOutAsync();
        await Assert.That(window.SelectedAccount!.UserId).IsEqualTo(Alice);
        await Assert.That(window.SelectedAccount.Error).IsEqualTo("Offline");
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
            ConnectLegacy = (login, _) => Task.FromResult(login.Password == null ? first.Client : next.Client),
        };
        window.Start(_startup);
        var original = window.Chat!;
        await Wait.UntilAsync(() => original.IsOnline);
        original.SetConnection(ConnectionState.Locked, "Locked by administrator");
        await Wait.UntilAsync(() => window.Login != null);
        await Assert.That(window.SelectedAccount!.State).IsEqualTo(ConnectionState.Locked);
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
        await window.CloseAsync();
        connecting.SetResult(session.Client);
        await attempt;
        await Assert.That(window.Chat).IsNull();
        await Assert.That(session.Client.HttpClientParameters.IsDisposed).IsTrue();
        await Assert.That(_data.LoadSettings().Accounts!.Single().UserId).IsEqualTo(Alice);
    }
}
