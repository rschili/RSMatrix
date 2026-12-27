using RSMatrix.Models;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class DeviceSecurityTests
{
    [Test]
    public async Task Setup_Shows_The_Recovery_Key_Until_Continue_And_Saves_The_Development_Copy()
    {
        var file = Path.GetTempFileName();
        try
        {
            using var context = new DesktopTestContext();
            await using var chat = new ChatViewModel(context.Client, _ => { }, recoveryKeyFile: file);
            chat.Apply(new EncryptionChanged(EncryptionState.AccountNotSetUp));
            var screen = chat.SecurityScreen!;
            await screen.ShowRecoveryKeyAsync("NEW KEY");
            chat.Apply(new EncryptionChanged(EncryptionState.Operational));
            await Assert.That(chat.SecurityScreen).IsSameReferenceAs(screen);
            await Assert.That(screen.IsShowingRecoveryKey).IsTrue();
            await Assert.That(screen.RecoveryKey).IsEqualTo("NEW KEY");
            await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(screen.RecoveryKey);
            screen.ContinueCommand.Execute(null);
            await Assert.That(chat.SecurityScreen).IsNull();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    [Arguments(EncryptionState.Operational, "Your encryption was reset in another app.")]
    [Arguments(EncryptionState.AccountNotSetUp, "Encryption was set up for your account in another app.")]
    public async Task Change_From_Another_App_Covers_The_Chats_And_Says_What_Happened(EncryptionState before, string notice)
    {
        using var context = new DesktopTestContext();
        await using var chat = new ChatViewModel(context.Client, _ => { });
        chat.Apply(new EncryptionChanged(before));
        chat.Apply(new EncryptionChanged(EncryptionState.DeviceNotVerified));
        await Assert.That(chat.SecurityScreen!.Page).IsEqualTo(DeviceSecurityPage.Verify);
        await Assert.That(chat.SecurityScreen.Notice).IsEqualTo(notice);
    }

    [Test]
    public async Task Leaving_Reset_Clears_The_Password_And_Returns_To_Verification()
    {
        using var context = new DesktopTestContext();
        await using var chat = new ChatViewModel(context.Client, _ => { });
        chat.Apply(new EncryptionChanged(EncryptionState.DeviceNotVerified));
        var screen = chat.SecurityScreen!;
        screen.ShowResetCommand.Execute(null);
        await Assert.That(screen.ResetCommand.CanExecute(null)).IsFalse();
        screen.Password = "secret";
        await Assert.That(screen.ResetCommand.CanExecute(null)).IsTrue();
        screen.BackCommand.Execute(null);
        await Assert.That(screen.Password).IsEmpty();
        await Assert.That(screen.IsVerifying).IsTrue();
    }

    [Test]
    public async Task Sign_Out_Removes_The_Login_And_Ends_The_Session()
    {
        using var session = new DesktopTestContext();
        var ended = false;
        string? error = "not called";
        await using var chat = new ChatViewModel(session.Client, e => { ended = true; error = e; });

        chat.Apply(new EncryptionChanged(EncryptionState.DeviceNotVerified));
        chat.SecurityScreen!.SignOutCommand.Execute(null);
        var question = chat.AccountQuestion!;
        await question.AnswerCommand.ExecuteAsync(question.Choices.Single(c => c.IsAccent));

        await Assert.That(session.Context.Requests.Any(r => r.Path.EndsWith("/logout"))).IsTrue();
        await Assert.That(chat.Lifetime.IsCancellationRequested).IsTrue();
        await Assert.That(ended).IsTrue();
        await Assert.That(error).IsNull();
    }

    [Test]
    public async Task Sign_Out_From_The_Menu_Asks_First()
    {
        using var session = new DesktopTestContext();
        var ended = false;
        await using var chat = new ChatViewModel(session.Client, _ => ended = true);

        chat.AskToSignOutCommand.Execute(null);
        var question = chat.AccountQuestion!;
        await question.AnswerCommand.ExecuteAsync(question.Choices[0]);
        await Assert.That(session.Context.Requests.Any(r => r.Path.EndsWith("/logout"))).IsFalse();

        chat.AskToSignOutCommand.Execute(null);
        question = chat.AccountQuestion!;
        await question.AnswerCommand.ExecuteAsync(question.Choices.Single(c => c.IsAccent));
        await Assert.That(session.Context.Requests.Any(r => r.Path.EndsWith("/logout"))).IsTrue();
        await Assert.That(ended).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Sign_Out_Mentions_The_Password_Only_When_The_Account_Signs_In_With_One(bool signsInWithBrowser)
    {
        using var session = new DesktopTestContext { IsOAuth = signsInWithBrowser };
        await using var chat = new ChatViewModel(session.Client, _ => { });

        chat.AskToSignOutCommand.Execute(null);

        await Assert.That(chat.AccountQuestion!.Text.Contains("password")).IsEqualTo(!signsInWithBrowser);
    }

    [Test]
    public async Task Sign_Out_Warns_Only_When_This_Is_The_Last_Verified_Device()
    {
        var current = new Models.Device("THIS", "Desktop", null, null, IsCurrent: true, IsVerified: true);
        var phone = current with { DeviceId = "PHONE", IsCurrent = false };
        await Assert.That(ChatViewModel.IsLastVerifiedDevice([current])).IsTrue();
        await Assert.That(ChatViewModel.IsLastVerifiedDevice([current, phone])).IsFalse();
        await Assert.That(ChatViewModel.IsLastVerifiedDevice([current, phone with { IsVerified = false }])).IsTrue();
        await Assert.That(ChatViewModel.IsLastVerifiedDevice([current with { IsVerified = false }])).IsFalse();
    }

    [Test]
    public async Task Browser_Reset_Waits_For_Approval_And_Can_Be_Cancelled()
    {
        using var context = new DesktopTestContext { IsOAuth = true };
        Uri? opened = null;
        await using var chat = new ChatViewModel(context.Client, _ => { }, openBrowser: uri => opened = uri);
        chat.Apply(new EncryptionChanged(EncryptionState.DeviceNotVerified));
        var screen = chat.SecurityScreen!;
        screen.ShowResetCommand.Execute(null);
        var url = new Uri("https://auth.example.org/approve");
        var approval = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<EncryptionReset> Start(CancellationToken _) => Task.FromResult(new EncryptionReset(url, approval.Task.WaitAsync));

        var cancelled = screen.ResetInBrowserAsync(Start);
        await Assert.That(screen.ApprovalUrl).IsEqualTo(url.AbsoluteUri);
        await Assert.That(opened).IsEqualTo(url);
        screen.CancelOAuthResetCommand.Execute(null);
        await cancelled;
        await Assert.That(screen.IsWaitingForBrowserApproval).IsFalse();
        await Assert.That(screen.ErrorText).IsNull();

        var retry = screen.ResetInBrowserAsync(Start);
        approval.SetResult("NEW KEY");
        await retry;
        await Assert.That(screen.IsShowingRecoveryKey).IsTrue();
        await Assert.That(screen.RecoveryKey).IsEqualTo("NEW KEY");
    }

    [Test]
    public async Task Emoji_Verification_Shows_The_New_Recovery_Key_Until_Continue()
    {
        using var context = new DesktopTestContext();
        await using var chat = new ChatViewModel(context.Client, _ => { });
        chat.Apply(new EncryptionChanged(EncryptionState.DeviceNotVerified));
        var screen = chat.SecurityScreen!;
        var confirmation = new TaskCompletionSource();
        var running = screen.ConfirmEmojisAsync(_ => confirmation.Task, _ => Task.FromResult("NEW KEY"));

        chat.Apply(new EncryptionChanged(EncryptionState.Operational));
        await Assert.That(screen.RecoveryKey).IsNull();
        confirmation.SetResult();
        await running;

        await Assert.That(chat.SecurityScreen).IsSameReferenceAs(screen);
        await Assert.That(screen.IsShowingRecoveryKey).IsTrue();
        await Assert.That(screen.RecoveryKey).IsEqualTo("NEW KEY");
        screen.ContinueCommand.Execute(null);
        await Assert.That(chat.SecurityScreen).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Verified_Device_Keeps_The_Screen_Until_The_Recovery_Key_Is_Ready(bool succeeds)
    {
        using var context = new DesktopTestContext();
        await using var chat = new ChatViewModel(context.Client, _ => { });
        chat.Apply(new EncryptionChanged(EncryptionState.DeviceNotVerified));
        var screen = chat.SecurityScreen!;
        var recoveryKey = new TaskCompletionSource<string>();
        var running = screen.ResetInBrowserAsync(_ => Task.FromResult(new EncryptionReset(null, _ => recoveryKey.Task)));

        chat.Apply(new EncryptionChanged(EncryptionState.Operational));
        await Assert.That(chat.SecurityScreen).IsSameReferenceAs(screen);

        if (succeeds)
            recoveryKey.SetResult("NEW KEY");
        else
            recoveryKey.SetException(new HttpRequestException("Offline"));
        await running;
        await Assert.That(chat.SecurityScreen?.RecoveryKey).IsEqualTo(succeeds ? "NEW KEY" : null);
        await Assert.That(chat.SecurityScreen == null).IsEqualTo(!succeeds);
    }
}
