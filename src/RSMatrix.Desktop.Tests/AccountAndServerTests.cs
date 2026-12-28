using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

public class AccountAndServerTests
{
    [Test]
    public async Task DeactivatingEndsChatAfterConfirmation()
    {
        using var session = new DesktopTestContext();
        var ended = false;
        await using var chat = new ChatViewModel(session.Client, _ => ended = true);
        chat.OpenAccountSettingsCommand.Execute(null);
        chat.AccountSettings!.Profile.DeactivateAccountCommand.Execute(null);
        var dialog = chat.DeactivateAccount!;
        dialog.CurrentPassword = "secret";
        await dialog.DeactivateCommand.ExecuteAsync(null);
        await Assert.That(chat.DeactivateAccount).IsNull();
        await Assert.That(ended).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ForgotPassword_ValidatesPasswordsAndDisposesReset(bool cancel)
    {
        using var context = new RSMatrix.Tests.MatrixTestContext();
        var reset = new PasswordReset(context.Client.HttpClientParameters, "alice@example.org", "secret", "sid", null, 1);
        var closed = false;
        var finished = false;
        var dialog = new ForgotPasswordViewModel("example.org", (_, _, _) => Task.FromResult(reset),
            () => finished = true, () => closed = true) { Email = reset.Email };
        await dialog.SendCommand.ExecuteAsync(null);
        dialog.NewPassword = "new-1";
        dialog.ConfirmPassword = "new-2";
        await dialog.CompleteCommand.ExecuteAsync(null);
        await Assert.That(dialog.ErrorText).IsEqualTo("The new passwords don't match.");
        await Assert.That(closed).IsFalse();
        await Assert.That(context.Requests).IsEmpty();

        if (cancel)
            dialog.CancelCommand.Execute(null);
        else
        {
            dialog.ConfirmPassword = dialog.NewPassword;
            await dialog.CompleteCommand.ExecuteAsync(null);
        }
        await Assert.That(closed).IsTrue();
        await Assert.That(finished).IsEqualTo(!cancel);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reset.ResendAsync());
    }

    [Test]
    public async Task ForgotPassword_CancellingWhileSendingDisposesLateReset()
    {
        using var context = new RSMatrix.Tests.MatrixTestContext();
        var sending = new TaskCompletionSource<PasswordReset>();
        var dialog = new ForgotPasswordViewModel("example.org", (_, _, _) => sending.Task, () => { }, () => { }) { Email = "alice@example.org" };
        var send = dialog.SendCommand.ExecuteAsync(null);
        dialog.CancelCommand.Execute(null);
        var reset = new PasswordReset(context.Client.HttpClientParameters, dialog.Email, "secret", "sid", null, 1);
        sending.SetResult(reset);
        await send;
        await Assert.That(dialog.IsWaitingForConfirmation).IsFalse();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reset.ResendAsync());
    }

    [Test]
    public async Task AccountsOnTheSameServer_KeepTheirConnectionStatusAndSignOutTarget()
    {
        using var aliceSession = new DesktopTestContext { UserId = "@alice:example.org" };
        using var bobSession = new DesktopTestContext { UserId = "@bob:example.org" };
        await using var alice = new ChatViewModel(aliceSession.Client, _ => { });
        await using var bob = new ChatViewModel(bobSession.Client, _ => { });
        alice.SetConnection(ConnectionState.Online);
        bob.SetConnection(ConnectionState.Online);
        bob.Presence.IsInvisibleMode = true;
        var dialog = new ManageAccountsViewModel([
            new(new(aliceSession.UserId)) { Chat = alice },
            new(new(bobSession.UserId)) { Chat = bob, IsSelected = true },
        ], _ => { }, () => { }, _ => { }, _ => Task.CompletedTask, () => { });

        alice.Apply(new ConnectionChanged(false, new HttpRequestException("Offline")));
        await Assert.That(dialog.Accounts[0].ConnectionText).IsEqualTo("Reconnecting…");
        await Assert.That(dialog.Accounts[1].ConnectionText).IsEqualTo("Connected");

        dialog.SignOutCommand.Execute(dialog.Accounts[1]);
        await Assert.That(alice.AccountQuestion).IsNull();
        var question = bob.AccountQuestion!;
        await Assert.That(question.Title).IsEqualTo("Sign out @bob:example.org?");
        await question.AnswerCommand.ExecuteAsync(question.Choices.Single(c => c.IsAccent));
        await Assert.That(bobSession.Context.Requests.Any(r => r.Path.EndsWith("/logout"))).IsTrue();
        await Assert.That(alice.Lifetime.IsCancellationRequested).IsFalse();
        alice.Apply(new ConnectionChanged(true, null));
        await Assert.That(alice.IsOnline).IsTrue();
    }

    [Test]
    public async Task ServerInfo_LoadsSupportContactsAndPage()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/matrix/support", new
        {
            support_page = "https://example.org/help",
            contacts = new object[]
            {
                new { role = ServerContact.AdminRole, matrix_id = "@admin:example.org" },
                new { role = ServerContact.SecurityRole, email_address = "security@example.org" },
                new { role = "org.example.ops", matrix_id = "@ops:example.org" },
            },
        });
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        var settings = chat.AccountSettings!;
        await Assert.That(settings.ServerInfo).IsNull();
        settings.SelectedPageIndex = (int)AccountSettingsPage.ServerInfo;
        var info = settings.ServerInfo!;
        await Wait.UntilAsync(() => info.HasSupportContacts);
        await Assert.That(info.HasSupport).IsTrue();
        await Assert.That(info.SupportPageText).IsEqualTo("https://example.org/help");
        await Assert.That(info.SupportContacts.Count).IsEqualTo(3);
        await Assert.That(info.SupportContacts[0].RoleLabel).IsEqualTo("Administrator");
        await Assert.That(info.SupportContacts[1].RoleLabel).IsEqualTo("Security");
        await Assert.That(info.SupportContacts[2].RoleLabel).IsEqualTo("org.example.ops");
    }

    [Test]
    public async Task EmailAndAccountErrors_TranslateToPlainMessages()
    {
        var unconfirmed = new MatrixResponseException("M_THREEPID_AUTH_FAILED", "No validated 3pid session found");
        await Assert.That(AccountErrors.ForEmail(unconfirmed, requiresCode: false))
            .IsEqualTo("Email isn't confirmed yet. Click the link in the confirmation email, then try again.");
        await Assert.That(AccountErrors.ForEmail(unconfirmed, requiresCode: true))
            .IsEqualTo("Email isn't confirmed yet. Check the verification code and try again.");

        var inUse = new MatrixResponseException("M_THREEPID_IN_USE", "Email already in use");
        await Assert.That(AccountErrors.ForEmail(inUse, requiresCode: false))
            .IsEqualTo("That email address is already attached to an account on this server.");

        var other = new MatrixResponseException("M_UNKNOWN", "Something else");
        await Assert.That(AccountErrors.ForEmail(other, requiresCode: false)).IsEqualTo(other.Message);

        var weakPassword = new MatrixResponseException("M_WEAK_PASSWORD", "Too short");
        await Assert.That(AccountErrors.ForPassword(weakPassword)).Contains("too weak");
        await Assert.That(AccountErrors.ForPassword(unconfirmed)).IsEqualTo(unconfirmed.Message);
    }

    [Test]
    public async Task AccountSettings_IgnoresOverlappingNotificationAndInviteBlockingSaves()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        var account = chat.AccountSettings!;

        var notifications = session.DelayResponse("/enabled");
        account.NotificationsEnabled = false;
        await Assert.That(account.IsSavingNotifications).IsTrue();
        account.BotMessagesNotify = true;
        await Assert.That(account.BotMessagesNotify).IsFalse();
        session.SetPushRules(new { @override = new[] { new { rule_id = ".m.rule.master", enabled = true } } });
        notifications.SetResult(DesktopTestContext.Json(new { }));
        await Wait.UntilAsync(() => !account.IsSavingNotifications);
        await Assert.That(account.NotificationsEnabled).IsFalse();

        var invites = session.DelayResponse("/m.invite_permission_config");
        account.InvitesBlocked = true;
        await Assert.That(account.IsSavingInvitesBlocked).IsTrue();
        account.InvitesBlocked = false;
        invites.SetResult(DesktopTestContext.Json(new { }));
        await Wait.UntilAsync(() => !account.IsSavingInvitesBlocked);
        await Assert.That(account.InvitesBlocked).IsTrue();
    }
}
