using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Matrix;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

public class AccountAndServerTests
{
    [Test]
    public async Task Profile_LoadsContacts_AddsEmailWithCode_AndRemovesAfterConfirmation()
    {
        var session = new AccountManagementSession
        {
            Contacts = [new ContactAddress(ContactKind.Phone, "447700900000", default, default)],
            VerificationRequiresCode = true,
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        var profile = chat.AccountSettings!.Profile;
        await profile.LoadContactAddressesAsync();

        await Assert.That(profile.CanChangeContactAddresses).IsTrue();
        await Assert.That(profile.ContactAddresses.Count).IsEqualTo(1);
        await Assert.That(profile.ContactAddresses[0].KindLabel).IsEqualTo("Phone");

        // Add email via dialog
        profile.AddEmailCommand.Execute(null);
        var dialog = chat.AddEmail!;
        dialog.Email = "alice@example.org";
        await dialog.SendCommand.ExecuteAsync(null);
        await Assert.That(dialog.IsWaitingForConfirmation).IsTrue();
        await Assert.That(dialog.RequiresCode).IsTrue();

        await dialog.ResendCommand.ExecuteAsync(null);
        await Assert.That(session.LastVerification!.ResendCount).IsEqualTo(1);

        dialog.VerificationCode = "123456";
        dialog.CurrentPassword = "secret";
        await dialog.CompleteCommand.ExecuteAsync(null);

        await Assert.That(chat.AddEmail).IsNull();
        await Assert.That(session.LastVerification.SubmittedCode).IsEqualTo("123456");
        await Assert.That(session.LastVerification.CompletedPassword).IsEqualTo("secret");
        await profile.LoadContactAddressesAsync();
        await Assert.That(profile.ContactAddresses.Select(c => c.Address)).Contains("alice@example.org");

        // Remove through confirmation question
        profile.ContactAddresses.First(c => c.Address == "alice@example.org").RemoveCommand.Execute(null);
        var question = chat.Question!;
        await chat.AnswerCommand.ExecuteAsync(question.Choices.Last());

        await Assert.That(session.Contacts.Select(c => c.Address)).DoesNotContain("alice@example.org");
    }

    [Test]
    public async Task Profile_HidesContactAddresses_WhenCapabilityIsOff()
    {
        var session = new AccountManagementSession { AllowContactChanges = false };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);

        await Assert.That(chat.AccountSettings!.Profile.CanChangeContactAddresses).IsFalse();
        await Assert.That(chat.AccountSettings.Profile.CanAddEmail).IsFalse();
    }

    [Test]
    public async Task DeactivateAccount_CallsSession_AndEndsChatSession()
    {
        var session = new AccountManagementSession();
        var ended = false;
        await using var chat = new ChatViewModel(session, _ => ended = true);
        chat.OpenAccountSettingsCommand.Execute(null);

        chat.AccountSettings!.Profile.DeactivateAccountCommand.Execute(null);
        var dialog = chat.DeactivateAccount!;
        dialog.Erase = true;
        dialog.CurrentPassword = "secret";
        await dialog.DeactivateCommand.ExecuteAsync(null);

        await Assert.That(chat.DeactivateAccount).IsNull();
        await Assert.That(session.Deactivation).IsEqualTo(("secret", true));
        await Assert.That(ended).IsTrue();
    }

    [Test]
    public async Task DeactivateAccount_ShowsError_AndStaysOpen_WhenPasswordIsWrong()
    {
        var session = new AccountManagementSession { RejectPassword = true };
        var ended = false;
        await using var chat = new ChatViewModel(session, _ => ended = true);
        chat.OpenAccountSettingsCommand.Execute(null);

        chat.AccountSettings!.Profile.DeactivateAccountCommand.Execute(null);
        var dialog = chat.DeactivateAccount!;
        dialog.CurrentPassword = "wrong";
        await dialog.DeactivateCommand.ExecuteAsync(null);

        await Assert.That(dialog.ErrorText).IsEqualTo("The password is wrong.");
        await Assert.That(chat.DeactivateAccount).IsSameReferenceAs(dialog);
        await Assert.That(ended).IsFalse();
    }

    [Test]
    public async Task ForgotPassword_ValidatesPasswords_CompletesAndDisposesHandle()
    {
        var fakeReset = new FakePasswordReset("alice@example.org", requiresCode: true);
        var closed = false;
        var finished = false;
        string? seenServer = null;
        var dialog = new ForgotPasswordViewModel(
            "example.org",
            (server, _, _) => { seenServer = server; return Task.FromResult<IPasswordReset>(fakeReset); },
            () => finished = true,
            () => closed = true);

        dialog.Email = "alice@example.org";
        await dialog.SendCommand.ExecuteAsync(null);
        await Assert.That(seenServer).IsEqualTo("example.org");
        await Assert.That(dialog.IsWaitingForConfirmation).IsTrue();
        await Assert.That(dialog.RequiresCode).IsTrue();

        await dialog.ResendCommand.ExecuteAsync(null);
        await Assert.That(fakeReset.ResendCount).IsEqualTo(1);

        dialog.VerificationCode = "654321";
        dialog.NewPassword = "new-1";
        dialog.ConfirmPassword = "new-2";
        await dialog.CompleteCommand.ExecuteAsync(null);
        await Assert.That(dialog.ErrorText).IsEqualTo("The new passwords don't match.");
        await Assert.That(closed).IsFalse();

        dialog.ConfirmPassword = "new-1";
        dialog.SignOutOtherDevices = false;
        await dialog.CompleteCommand.ExecuteAsync(null);

        await Assert.That(fakeReset.SubmittedCode).IsEqualTo("654321");
        await Assert.That(fakeReset.Completed).IsEqualTo(("new-1", false));
        await Assert.That(fakeReset.IsDisposed).IsTrue();
        await Assert.That(finished).IsTrue();
        await Assert.That(closed).IsTrue();
    }

    [Test]
    public async Task ForgotPassword_CancelDisposesHandle()
    {
        var fakeReset = new FakePasswordReset("alice@example.org", requiresCode: false);
        var closed = false;
        var dialog = new ForgotPasswordViewModel(
            "example.org",
            (_, _, _) => Task.FromResult<IPasswordReset>(fakeReset),
            () => { },
            () => closed = true);

        dialog.Email = "alice@example.org";
        await dialog.SendCommand.ExecuteAsync(null);
        dialog.CancelCommand.Execute(null);

        await Assert.That(fakeReset.IsDisposed).IsTrue();
        await Assert.That(closed).IsTrue();
    }

    [Test]
    public async Task ServerInfo_LoadsSupportContactsAndPage()
    {
        var session = new AccountManagementSession
        {
            Support = new ChatServerSupport(
                new Uri("https://example.org/help"),
                [
                    new ChatServerContact(ServerContact.AdminRole, "@admin:example.org", "admin@example.org"),
                    new ChatServerContact(ServerContact.SecurityRole, null, "security@example.org"),
                    new ChatServerContact("org.example.ops", "@ops:example.org", null),
                ]),
        };
        await using var chat = new ChatViewModel(session, _ => { });
        var info = new ServerInfoViewModel(chat, () => { });
        await info.LoadSupportAsync();

        await Assert.That(info.HasSupport).IsTrue();
        await Assert.That(info.SupportPageText).IsEqualTo("https://example.org/help");
        await Assert.That(info.SupportContacts.Count).IsEqualTo(3);
        await Assert.That(info.SupportContacts[0].RoleLabel).IsEqualTo("Administrator");
        await Assert.That(info.SupportContacts[1].RoleLabel).IsEqualTo("Security");
        await Assert.That(info.SupportContacts[2].RoleLabel).IsEqualTo("org.example.ops");
    }

    [Test]
    public async Task ServerInfo_HidesSupport_WhenUnavailable()
    {
        var session = new AccountManagementSession { Support = null };
        await using var chat = new ChatViewModel(session, _ => { });
        var info = new ServerInfoViewModel(chat, () => { });
        await info.LoadSupportAsync();

        await Assert.That(info.HasSupport).IsFalse();
    }

    [Test]
    public async Task EmailAndAccountErrors_TranslateToPlainMessages()
    {
        var unconfirmed = new MatrixResponseException("M_THREEPID_AUTH_FAILED", "No validated 3pid session found");
        await Assert.That(MatrixChatSession.TryDescribeAccountError(unconfirmed, requiresCode: false))
            .IsEqualTo("Email isn't confirmed yet. Click the link in the confirmation email, then try again.");
        await Assert.That(MatrixChatSession.TryDescribeAccountError(unconfirmed, requiresCode: true))
            .IsEqualTo("Email isn't confirmed yet. Check the verification code and try again.");

        var inUse = new MatrixResponseException("M_THREEPID_IN_USE", "Email already in use");
        await Assert.That(MatrixChatSession.TryDescribeAccountError(inUse, requiresCode: false))
            .IsEqualTo("That email address is already attached to an account on this server.");

        var other = new MatrixResponseException("M_UNKNOWN", "Something else");
        await Assert.That(MatrixChatSession.TryDescribeAccountError(other, requiresCode: false)).IsNull();

        var weakPassword = new MatrixResponseException("M_WEAK_PASSWORD", "Too short");
        await Assert.That(MatrixChatSession.TryDescribePasswordError(weakPassword)).Contains("too weak");
        await Assert.That(MatrixChatSession.TryDescribePasswordError(new MatrixResponseException("M_INVALID_PARAM", "Bad param"))).IsNull();
        await Assert.That(MatrixChatSession.TryDescribePasswordError(new MatrixResponseException("M_UNAUTHORIZED", "Denied"))).IsNull();
    }

    [Test]
    public async Task AccountSettings_IgnoresOverlappingNotificationAndInviteBlockingSaves()
    {
        var holdNotifications = new TaskCompletionSource();
        var holdInvites = new TaskCompletionSource();
        var session = new BlockingSettingsSession(holdNotifications, holdInvites);
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        var account = chat.AccountSettings!;

        account.NotificationsEnabled = false;
        await Assert.That(account.IsSavingNotifications).IsTrue();
        account.BotMessagesNotify = true;
        await Assert.That(session.NotificationSaveCount).IsEqualTo(1);
        await Assert.That(account.BotMessagesNotify).IsFalse();

        holdNotifications.SetResult();
        await Assert.That(account.IsSavingNotifications).IsFalse();
        await Assert.That(account.NotificationsEnabled).IsFalse();

        account.InvitesBlocked = true;
        await Assert.That(account.IsSavingInvitesBlocked).IsTrue();
        account.InvitesBlocked = false;
        await Assert.That(session.InviteSaveCount).IsEqualTo(1);

        holdInvites.SetResult();
        await Assert.That(account.IsSavingInvitesBlocked).IsFalse();
        await Assert.That(account.InvitesBlocked).IsTrue();
    }

    private sealed class BlockingSettingsSession(TaskCompletionSource holdNotifications, TaskCompletionSource holdInvites) : TestChatSession
    {
        private bool _notificationsEnabled = true;
        private bool _botMessagesNotify;
        private bool _invitesBlocked;
        public int NotificationSaveCount { get; private set; }
        public int InviteSaveCount { get; private set; }

        public override ChatNotificationSettings NotificationSettings => new(_notificationsEnabled, _botMessagesNotify);
        public override bool InvitesBlocked => _invitesBlocked;

        public override async Task SetNotificationsEnabledAsync(bool enabled, CancellationToken cancellationToken)
        {
            NotificationSaveCount++;
            await holdNotifications.Task;
            _notificationsEnabled = enabled;
        }

        public override async Task SetBotMessagesNotifyAsync(bool notify, CancellationToken cancellationToken)
        {
            NotificationSaveCount++;
            await holdNotifications.Task;
            _botMessagesNotify = notify;
        }

        public override async Task SetInvitesBlockedAsync(bool blocked, CancellationToken cancellationToken)
        {
            InviteSaveCount++;
            await holdInvites.Task;
            _invitesBlocked = blocked;
        }
    }

    private sealed class AccountManagementSession : TestChatSession
    {
        public bool AllowContactChanges { get; init; } = true;
        public bool VerificationRequiresCode { get; init; }
        public bool RejectPassword { get; init; }
        public List<ContactAddress> Contacts { get; init; } = [];
        public FakeEmailVerification? LastVerification { get; private set; }
        public (string Password, bool Erase)? Deactivation { get; private set; }
        public ChatServerSupport? Support { get; init; }

        public override bool CanChangeContactAddresses => AllowContactChanges;

        public override Task<IReadOnlyList<ContactAddress>> GetContactAddressesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ContactAddress>>(Contacts.ToList());

        public override Task<IEmailVerification> StartAddEmailAsync(string email, CancellationToken cancellationToken)
        {
            LastVerification = new FakeEmailVerification(email, VerificationRequiresCode, () =>
                Contacts.Add(new ContactAddress(ContactKind.Email, email, default, default)));
            return Task.FromResult<IEmailVerification>(LastVerification);
        }

        public override Task RemoveContactAddressAsync(ContactAddress contact, CancellationToken cancellationToken)
        {
            Contacts.RemoveAll(c => c.Address == contact.Address && c.Kind == contact.Kind);
            return Task.CompletedTask;
        }

        public override Task DeactivateAccountAsync(string currentPassword, bool erase, CancellationToken cancellationToken)
        {
            if (RejectPassword)
                throw new ArgumentException("The password is wrong.");
            Deactivation = (currentPassword, erase);
            return Task.CompletedTask;
        }

        public override Task<ChatServerSupport?> GetServerSupportAsync(CancellationToken cancellationToken)
            => Task.FromResult(Support);
    }

    private sealed class FakeEmailVerification(string email, bool requiresCode, Action onComplete) : IEmailVerification
    {
        public string Email => email;
        public bool RequiresCode => requiresCode;
        public int ResendCount { get; private set; }
        public string? SubmittedCode { get; private set; }
        public string? CompletedPassword { get; private set; }

        public Task ResendAsync(CancellationToken cancellationToken)
        {
            ResendCount++;
            return Task.CompletedTask;
        }

        public Task SubmitCodeAsync(string code, CancellationToken cancellationToken)
        {
            SubmittedCode = code;
            return Task.CompletedTask;
        }

        public Task CompleteAsync(string currentPassword, CancellationToken cancellationToken)
        {
            CompletedPassword = currentPassword;
            onComplete();
            return Task.CompletedTask;
        }
    }

    private sealed class FakePasswordReset(string email, bool requiresCode) : IPasswordReset
    {
        public string Email => email;
        public bool RequiresCode => requiresCode;
        public int ResendCount { get; private set; }
        public string? SubmittedCode { get; private set; }
        public (string NewPassword, bool SignOutOtherDevices)? Completed { get; private set; }
        public bool IsDisposed { get; private set; }

        public Task ResendAsync(CancellationToken cancellationToken)
        {
            ResendCount++;
            return Task.CompletedTask;
        }

        public Task SubmitCodeAsync(string code, CancellationToken cancellationToken)
        {
            SubmittedCode = code;
            return Task.CompletedTask;
        }

        public Task CompleteAsync(string newPassword, bool signOutOtherDevices, CancellationToken cancellationToken)
        {
            Completed = (newPassword, signOutOtherDevices);
            return Task.CompletedTask;
        }

        public void Dispose() => IsDisposed = true;
    }
}
