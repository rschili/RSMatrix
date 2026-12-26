using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class ProfileTests
{
    [Test]
    public async Task Saving_A_New_Name_Updates_The_Badge_And_Starts_The_Page_Over()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        var profile = chat.AccountSettings!.Profile;
        await Assert.That(profile.SaveCommand.CanExecute(null)).IsFalse();

        profile.DisplayName = "Robert ";
        await profile.SaveCommand.ExecuteAsync(null);

        await Assert.That(chat.CurrentUser.DisplayName).IsEqualTo("Robert");
        await Assert.That(chat.AccountSettings!.Profile).IsNotEqualTo(profile);
        await Assert.That(chat.AccountSettings.Profile.DisplayName).IsEqualTo("Robert");
        await Assert.That(chat.AccountSettings.Profile.SaveCommand.CanExecute(null)).IsFalse();
    }

    [Test]
    public async Task A_File_That_Isnt_A_Picture_Shows_An_Error()
    {
        using var session = new DesktopTestContext();
        var profile = new ProfileViewModel(session.Client, default, () => { });

        await profile.ChoosePictureAsync("not a picture"u8.ToArray());

        await Assert.That(profile.ErrorText).IsEqualTo("That file isn't a picture.");
        await Assert.That(profile.NewPicture).IsNull();
        await Assert.That(profile.SaveCommand.CanExecute(null)).IsFalse();
    }

    [Test]
    public async Task Mismatched_Passwords_Are_Rejected_Locally()
    {
        using var session = new DesktopTestContext();
        var dialog = new ChangePasswordViewModel(session.Client, default, _ => { }, () => { })
        {
            CurrentPassword = "old", NewPassword = "new-1", ConfirmPassword = "new-2",
        };

        await dialog.SaveCommand.ExecuteAsync(null);

        await Assert.That(dialog.ErrorText).IsEqualTo("The new passwords don't match.");
        await Assert.That(session.Context.Requests).IsEmpty();
    }

    [Test]
    public async Task Resending_Email_Updates_Instructions_And_Required_Fields()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/requestToken", new { sid = "link" });
        session.RespondOnce("/requestToken", new { sid = "code", submit_url = "https://example.org/submit" });
        var dialog = new AddEmailViewModel(session.Client, default, () => { }, () => { }) { Email = "alice@example.org" };

        await dialog.SendCommand.ExecuteAsync(null);
        dialog.CurrentPassword = "password";
        await Assert.That(dialog.InstructionText).Contains("confirmation link");
        await Assert.That(dialog.CompleteCommand.CanExecute(null)).IsTrue();

        await dialog.ResendCommand.ExecuteAsync(null);
        await Assert.That(dialog.InstructionText).Contains("verification code");
        await Assert.That(dialog.CompleteCommand.CanExecute(null)).IsFalse();
        dialog.VerificationCode = "123456";
        await Assert.That(dialog.CompleteCommand.CanExecute(null)).IsTrue();
    }

    [Test]
    public async Task ChangePassword_IsHiddenWhenServerDisablesIt()
    {
        using var session = new DesktopTestContext { Capabilities = new() { ChangePassword = new() { Enabled = false } } };
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);

        await Assert.That(chat.AccountSettings!.Profile.CanChangePassword).IsFalse();
    }

    [Test]
    public async Task InvitesBlocked_Saves_RevertsOnError_AndFollowsRemoteChanges()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        var settings = chat.AccountSettings!;

        settings.InvitesBlocked = true;
        await Wait.UntilAsync(() => !settings.IsSavingInvitesBlocked);
        await Assert.That(session.Client.InvitesBlocked).IsTrue();
        await Assert.That(settings.InvitesBlockedError).IsNull();

        session.Context.Send = (_, _) => throw new InvalidOperationException("boom");
        settings.InvitesBlocked = false;
        await Wait.UntilAsync(() => !settings.IsSavingInvitesBlocked);
        await Assert.That(settings.InvitesBlocked).IsTrue();
        await Assert.That(settings.InvitesBlockedError).Contains("boom");

        session.Client.InvitesBlocked = false;
        chat.Apply(new Models.InvitesBlockedChanged());
        await Assert.That(settings.InvitesBlocked).IsFalse();
    }

    [Test]
    public async Task Accounts_Managed_In_The_Browser_Open_The_Server_Page_Instead_Of_Dialogs()
    {
        using var session = new DesktopTestContext { IsOAuth = true };
        List<Uri> opened = [];
        await using var chat = new ChatViewModel(session.Client, _ => { }, openBrowser: opened.Add);
        chat.OpenAccountSettingsCommand.Execute(null);
        var profile = chat.AccountSettings!.Profile;

        await Assert.That(profile.CanChangePassword).IsFalse();
        await Assert.That(profile.CanChangeContactAddresses).IsFalse();
        await Assert.That(profile.CanDeactivateAccount).IsFalse();
        await Assert.That(profile.CanManageAccountInBrowser).IsTrue();

        profile.ManageAccountInBrowserCommand.Execute(null);
        profile.DeactivateInBrowserCommand.Execute(null);

        await Assert.That(opened).IsEquivalentTo([
            new Uri("https://auth.example.org/account/?action=org.matrix.profile"),
            new Uri("https://auth.example.org/account/?action=org.matrix.account_deactivate"),
        ]);
    }
}
