using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class DeviceSecurityTests
{
    [Test]
    public async Task Account_Without_Encryption_Gets_It_And_Sees_The_Recovery_Key_Before_The_Chats()
    {
        var session = new SecuritySession(DeviceSecurity.EncryptionNotSetUp);
        await using var chat = new ChatViewModel(session, _ => { });

        var screen = chat.SecurityScreen!;
        await Assert.That(session.SetUpCount).IsEqualTo(1);
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.RecoveryKey);
        await Assert.That(screen.RecoveryKey).IsEqualTo("NEW KEY");

        screen.ContinueCommand.Execute(null);
        await Assert.That(chat.SecurityScreen).IsNull();
    }

    [Test]
    public async Task Failed_Setup_Shows_The_Error_And_Can_Be_Retried()
    {
        var session = new SecuritySession(DeviceSecurity.EncryptionNotSetUp) { SetUpFailure = new InvalidOperationException("offline") };
        await using var chat = new ChatViewModel(session, _ => { });

        var screen = chat.SecurityScreen!;
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.SettingUp);
        await Assert.That(screen.ErrorText).IsEqualTo("Couldn't set up encryption: offline");

        session.SetUpFailure = null;
        await screen.SetUpCommand.ExecuteAsync(null);
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.RecoveryKey);
        await Assert.That(screen.ErrorText).IsNull();
    }

    [Test]
    public async Task Unverified_Device_Is_Verified_With_The_Recovery_Key()
    {
        var session = new SecuritySession(DeviceSecurity.NotVerified);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.Verify);
        await Assert.That(screen.Notice).IsNull();
        await Assert.That(screen.VerifyCommand.CanExecute(null)).IsFalse();

        screen.EnteredRecoveryKey = "WRONG";
        await screen.VerifyCommand.ExecuteAsync(null);
        await Assert.That(screen.ErrorText).IsEqualTo("That recovery key doesn't match your account.");
        await Assert.That(chat.SecurityScreen).IsSameReferenceAs(screen);

        screen.EnteredRecoveryKey = "  RIGHT KEY \n";
        await screen.VerifyCommand.ExecuteAsync(null);
        await Assert.That(session.VerifiedWith).IsEqualTo("RIGHT KEY");
        await Assert.That(chat.SecurityScreen).IsNull();
    }

    [Test]
    public async Task Matching_Emojis_From_Another_Device_Verify_This_One()
    {
        var session = new SecuritySession(DeviceSecurity.NotVerified);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;

        var asking = screen.VerifyFromOtherDeviceCommand.ExecuteAsync(null);
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.WaitingForOtherDevice);
        session.Verification.Emojis.SetResult([new("🐶", "Dog"), new("🔑", "Key")]);
        await asking;
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.CompareEmojis);
        await Assert.That(screen.Emojis.Select(e => e.Name)).IsEquivalentTo(["Dog", "Key"]);

        await screen.EmojisMatchCommand.ExecuteAsync(null);
        await Assert.That(session.Verification.Confirmed).IsTrue();
        await Assert.That(session.Verification.Disposed).IsTrue();
        await Assert.That(chat.SecurityScreen).IsNull();
    }

    [Test]
    public async Task Emojis_That_Do_Not_Match_Cancel_And_Go_Back()
    {
        var session = new SecuritySession(DeviceSecurity.NotVerified);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;
        var asking = screen.VerifyFromOtherDeviceCommand.ExecuteAsync(null);
        session.Verification.Emojis.SetResult([new("🐶", "Dog")]);
        await asking;

        await screen.EmojisDoNotMatchCommand.ExecuteAsync(null);

        await Assert.That(session.Verification.Disposed).IsTrue();
        await Assert.That(session.Verification.Confirmed).IsFalse();
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.Verify);
        await Assert.That(screen.ErrorText).IsEqualTo("This device wasn't verified, because the emojis didn't match.");
    }

    [Test]
    public async Task Other_App_Cancelling_Goes_Back_And_Says_Why()
    {
        var session = new SecuritySession(DeviceSecurity.NotVerified);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;
        var asking = screen.VerifyFromOtherDeviceCommand.ExecuteAsync(null);

        session.Verification.Emojis.SetException(new InvalidOperationException("The other device cancelled."));
        await asking;

        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.Verify);
        await Assert.That(screen.ErrorText).IsEqualTo("The other device cancelled.");
        await Assert.That(session.Verification.Disposed).IsTrue();
    }

    [Test]
    public async Task Cancel_While_Waiting_Stops_Asking()
    {
        var session = new SecuritySession(DeviceSecurity.NotVerified);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;
        var asking = screen.VerifyFromOtherDeviceCommand.ExecuteAsync(null);

        await screen.StopWaitingCommand.ExecuteAsync(null);
        session.Verification.Emojis.SetException(new InvalidOperationException("cancelled"));
        await asking;

        await Assert.That(session.Verification.Disposed).IsTrue();
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.Verify);
        await Assert.That(screen.ErrorText).IsNull();
    }

    [Test]
    public async Task Lost_Recovery_Key_Resets_Encryption_With_The_Password_And_Shows_The_New_Key()
    {
        var session = new SecuritySession(DeviceSecurity.NotVerified);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;

        screen.ShowResetCommand.Execute(null);
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.Reset);
        await Assert.That(screen.ResetCommand.CanExecute(null)).IsFalse();
        screen.Password = "secret";
        await screen.ResetCommand.ExecuteAsync(null);

        await Assert.That(session.ResetWith).IsEqualTo("secret");
        await Assert.That(screen.Password).IsEqualTo("");
        await Assert.That(screen.Page).IsEqualTo(DeviceSecurityPage.RecoveryKey);
        await Assert.That(screen.RecoveryKey).IsEqualTo("RESET KEY");
    }

    [Test]
    [Arguments(DeviceSecurity.Verified, "Your encryption was reset in another app.")]
    [Arguments(DeviceSecurity.EncryptionNotSetUp, "Encryption was set up for your account in another app.")]
    public async Task Change_From_Another_App_Covers_The_Chats_And_Says_What_Happened(DeviceSecurity before, string notice)
    {
        // Setting up fails here, so the account is still without encryption when the other app sets it up.
        var session = new SecuritySession(before) { SetUpFailure = new InvalidOperationException("offline") };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.Apply(new DeviceSecurityChanged(DeviceSecurity.NotVerified));

        await Assert.That(chat.SecurityScreen!.Page).IsEqualTo(DeviceSecurityPage.Verify);
        await Assert.That(chat.SecurityScreen.Notice).IsEqualTo(notice);
    }

    [Test]
    public async Task Reset_After_Our_Own_Setup_Says_It_Was_Reset()
    {
        var session = new SecuritySession(DeviceSecurity.EncryptionNotSetUp);
        await using var chat = new ChatViewModel(session, _ => { });
        chat.SecurityScreen!.ContinueCommand.Execute(null);

        chat.Apply(new DeviceSecurityChanged(DeviceSecurity.NotVerified));

        await Assert.That(chat.SecurityScreen!.Notice).IsEqualTo("Your encryption was reset in another app.");
    }

    [Test]
    public async Task Sign_Out_Removes_The_Login_And_Ends_The_Session()
    {
        var session = new SecuritySession(DeviceSecurity.NotVerified);
        var ended = false;
        string? error = "not called";
        await using var chat = new ChatViewModel(session, e => { ended = true; error = e; });

        await chat.SecurityScreen!.SignOutCommand.ExecuteAsync(null);

        await Assert.That(session.SignedOut).IsTrue();
        await Assert.That(session.Disposed).IsTrue();
        await Assert.That(ended).IsTrue();
        await Assert.That(error).IsNull();
    }

    [Test]
    public async Task Sign_Out_From_The_Menu_Asks_First()
    {
        var session = new SecuritySession(DeviceSecurity.Verified);
        var ended = false;
        await using var chat = new ChatViewModel(session, _ => ended = true);

        chat.AskToSignOutCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        await Assert.That(session.SignedOut).IsFalse();

        chat.AskToSignOutCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));
        await Assert.That(session.SignedOut).IsTrue();
        await Assert.That(ended).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Sign_Out_Mentions_The_Password_Only_When_The_Account_Signs_In_With_One(bool signsInWithBrowser)
    {
        var session = new SecuritySession(DeviceSecurity.Verified) { IsOAuth = signsInWithBrowser };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.AskToSignOutCommand.Execute(null);

        await Assert.That(chat.Question!.Text.Contains("password")).IsEqualTo(!signsInWithBrowser);
    }

    [Test]
    public async Task Sign_Out_Warns_Only_When_This_Is_The_Last_Verified_Device()
    {
        var session = new SecuritySession(DeviceSecurity.Verified)
        {
            Devices = [new("THIS", "Desktop", DateTimeOffset.UtcNow, null, IsCurrent: true, IsVerified: true)]
        };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.AskToSignOutCommand.Execute(null);
        await Assert.That(chat.Question!.Warning)
            .IsEqualTo("You'll need your recovery key to read encrypted chats after signing in again.");
        await Assert.That(chat.Question.HasWarning).IsTrue();
        await chat.AnswerCommand.ExecuteAsync(chat.Question.Choices[0]);

        session.Devices =
        [
            new("THIS", "Desktop", DateTimeOffset.UtcNow, null, IsCurrent: true, IsVerified: true),
            new("PHONE", "Element X", DateTimeOffset.UtcNow, null, IsCurrent: false, IsVerified: true),
        ];
        chat.AskToSignOutCommand.Execute(null);
        await Assert.That(chat.Question!.Warning).IsNull();
        await Assert.That(chat.Question.HasWarning).IsFalse();
        await chat.AnswerCommand.ExecuteAsync(chat.Question.Choices[0]);

        session.Devices =
        [
            new("THIS", "Desktop", DateTimeOffset.UtcNow, null, IsCurrent: true, IsVerified: true),
            new("OLD", "Old laptop", DateTimeOffset.UtcNow, null, IsCurrent: false, IsVerified: false),
        ];
        chat.AskToSignOutCommand.Execute(null);
        await Assert.That(chat.Question!.HasWarning).IsTrue();
    }

    [Test]
    public async Task Account_Without_Recovery_Key_Creates_One_After_Emoji_Verification()
    {
        var session = new SecuritySession(DeviceSecurity.NotVerified) { AccountHasRecoveryKey = false };
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;
        await Assert.That(screen.HasRecoveryKey).IsFalse();

        session.Verification.Emojis.SetResult([new("🐶", "Dog")]);
        await screen.VerifyFromOtherDeviceCommand.ExecuteAsync(null);
        await screen.EmojisMatchCommand.ExecuteAsync(null);

        await Assert.That(session.CreatedRecoveryKeyCount).IsEqualTo(1);
        await Assert.That(screen.IsShowingRecoveryKey).IsTrue();
        await Assert.That(screen.RecoveryKey).IsEqualTo("FRESH KEY");
        screen.ContinueCommand.Execute(null);
        await Assert.That(chat.SecurityScreen).IsNull();
    }

    [Test]
    public async Task Reset_In_The_Browser_Waits_For_Confirmation_And_Can_Be_Cancelled()
    {
        var session = new SecuritySession(DeviceSecurity.NotVerified) { IsOAuth = true };
        List<Uri> opened = [];
        await using var chat = new ChatViewModel(session, _ => { }, openBrowser: uri => opened.Add(uri));
        var screen = chat.SecurityScreen!;
        screen.ShowResetCommand.Execute(null);

        await Assert.That(screen.ManagesAccountInBrowser).IsTrue();
        await Assert.That(screen.ResetCommand.CanExecute(null)).IsTrue();

        // First try: cancel while waiting for browser approval.
        var firstReset = new FakeEncryptionReset(new Uri("https://auth.example.org/account/?action=org.matrix.cross_signing_reset"));
        session.NextOAuthReset = firstReset;
        var cancelRun = screen.ResetCommand.ExecuteAsync(null);
        await Assert.That(screen.IsWaitingForBrowserApproval).IsTrue();
        await Assert.That(screen.ApprovalUrl).IsEqualTo("https://auth.example.org/account/?action=org.matrix.cross_signing_reset");
        await Assert.That(opened).IsEquivalentTo([new Uri("https://auth.example.org/account/?action=org.matrix.cross_signing_reset")]);

        screen.CancelOAuthResetCommand.Execute(null);
        await cancelRun;
        await Assert.That(screen.IsWaitingForBrowserApproval).IsFalse();
        await Assert.That(screen.ErrorText).IsNull();

        // Second try: approve and receive the new recovery key.
        var secondReset = new FakeEncryptionReset(new Uri("https://auth.example.org/account/?action=org.matrix.cross_signing_reset"));
        session.NextOAuthReset = secondReset;
        var approveRun = screen.ResetCommand.ExecuteAsync(null);
        secondReset.Complete("OAUTH RESET KEY");
        await approveRun;

        await Assert.That(screen.IsShowingRecoveryKey).IsTrue();
        await Assert.That(screen.RecoveryKey).IsEqualTo("OAUTH RESET KEY");
    }

    private sealed class SecuritySession(DeviceSecurity security) : TestChatSession
    {
        public override DeviceSecurity Security { get; } = security;
        public bool IsOAuth { get; set; }
        public override bool ManagesAccountInBrowser => IsOAuth;
        public FakeEncryptionReset? NextOAuthReset { get; set; }
        public bool AccountHasRecoveryKey { get; set; } = true;
        public override bool HasRecoveryKey => AccountHasRecoveryKey;
        public IReadOnlyList<ChatDevice> Devices { get; set; } = [];
        public int SetUpCount { get; private set; }
        public int CreatedRecoveryKeyCount { get; private set; }
        public Exception? SetUpFailure { get; set; }
        public string? VerifiedWith { get; private set; }
        public string? ResetWith { get; private set; }
        public bool SignedOut { get; private set; }
        public bool Disposed { get; private set; }
        public FakeEmojiVerification Verification { get; } = new();

        public override Task<IReadOnlyList<ChatDevice>> GetDevicesAsync(CancellationToken cancellationToken)
            => Task.FromResult(Devices);

        public override Task<string> SetUpEncryptionAsync(CancellationToken cancellationToken)
        {
            SetUpCount++;
            return SetUpFailure != null ? Task.FromException<string>(SetUpFailure) : Task.FromResult("NEW KEY");
        }

        public override Task VerifyWithRecoveryKeyAsync(string recoveryKey, CancellationToken cancellationToken)
        {
            if (recoveryKey != "RIGHT KEY")
                return Task.FromException(new ArgumentException("The recovery key does not belong to the account."));
            VerifiedWith = recoveryKey;
            return Task.CompletedTask;
        }

        public override Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken)
        {
            ResetWith = password;
            return Task.FromResult("RESET KEY");
        }

        public override Task<IEncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken)
            => Task.FromResult<IEncryptionReset>(NextOAuthReset ?? throw new InvalidOperationException("No reset configured."));

        public override Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken)
        {
            CreatedRecoveryKeyCount++;
            AccountHasRecoveryKey = true;
            return Task.FromResult("FRESH KEY");
        }

        public override Task<IEmojiVerification> VerifyFromOtherDeviceAsync(CancellationToken cancellationToken)
            => Task.FromResult<IEmojiVerification>(Verification);

        public override Task SignOutAsync(CancellationToken cancellationToken)
        {
            SignedOut = true;
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeEmojiVerification : IEmojiVerification
    {
        public TaskCompletionSource<IReadOnlyList<VerificationEmoji>> Emojis { get; } = new();
        public bool Confirmed { get; private set; }
        public bool Disposed { get; private set; }

        public Task<IReadOnlyList<VerificationEmoji>> GetEmojisAsync(CancellationToken cancellationToken) => Emojis.Task;

        public Task ConfirmAsync(CancellationToken cancellationToken)
        {
            Confirmed = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeEncryptionReset(Uri? approvalUrl) : IEncryptionReset
    {
        private readonly TaskCompletionSource<string> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Uri? ApprovalUrl { get; } = approvalUrl;

        public Task<string> CompleteAsync(CancellationToken cancellationToken)
            => _tcs.Task.WaitAsync(cancellationToken);

        public void Complete(string recoveryKey) => _tcs.TrySetResult(recoveryKey);
    }
}
