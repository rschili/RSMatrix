using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class ProfileTests
{
    [Test]
    public async Task Saving_A_New_Name_Updates_The_Badge_And_Starts_The_Page_Over()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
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
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        var profile = chat.AccountSettings!.Profile;

        await profile.ChoosePictureAsync("not a picture"u8.ToArray());

        await Assert.That(profile.ErrorText).IsEqualTo("That file isn't a picture.");
        await Assert.That(profile.NewPicture).IsNull();
        await Assert.That(profile.SaveCommand.CanExecute(null)).IsFalse();
    }

    [Test]
    public async Task ChangePassword_ValidatesMatch_CallsSession_AndClosesDialog()
    {
        var session = new AccountActionsSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        await Assert.That(chat.AccountSettings!.Profile.CanChangePassword).IsTrue();

        chat.AccountSettings.Profile.ChangePasswordCommand.Execute(null);
        var dialog = chat.ChangePassword!;
        dialog.CurrentPassword = "old";
        dialog.NewPassword = "new-1";
        dialog.ConfirmPassword = "new-2";

        await dialog.SaveCommand.ExecuteAsync(null);
        await Assert.That(dialog.ErrorText).IsEqualTo("The new passwords don't match.");
        await Assert.That(chat.ChangePassword).IsSameReferenceAs(dialog);

        dialog.ConfirmPassword = "new-1";
        dialog.SignOutOtherDevices = false;
        await dialog.SaveCommand.ExecuteAsync(null);

        await Assert.That(chat.ChangePassword).IsNull();
        await Assert.That(session.PasswordChange).IsEqualTo(("old", "new-1", false));
    }

    [Test]
    public async Task ChangePassword_IsHiddenWhenServerDisablesIt()
    {
        var session = new AccountActionsSession { AllowPasswordChange = false };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);

        await Assert.That(chat.AccountSettings!.Profile.CanChangePassword).IsFalse();
    }

    [Test]
    public async Task InvitesBlocked_Saves_RevertsOnError_AndFollowsRemoteChanges()
    {
        var session = new AccountActionsSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        var settings = chat.AccountSettings!;

        await Assert.That(settings.CanBlockInvites).IsTrue();
        await Assert.That(settings.InvitesBlocked).IsFalse();

        settings.InvitesBlocked = true;
        await WaitUntil(() => !settings.IsSavingInvitesBlocked);
        await Assert.That(session.InvitesBlocked).IsTrue();
        await Assert.That(settings.InvitesBlockedError).IsNull();

        session.FailSetInvitesBlocked = true;
        settings.InvitesBlocked = false;
        await WaitUntil(() => !settings.IsSavingInvitesBlocked);
        await Assert.That(settings.InvitesBlocked).IsTrue();
        await Assert.That(settings.InvitesBlockedError).Contains("boom");

        session.InvitesBlocked = false;
        chat.Apply(new InvitesBlockedChanged(false));
        await Assert.That(settings.InvitesBlocked).IsFalse();
    }

    [Test]
    public async Task OAuthProfile_HidesLegacyDialogs_AndOpensAccountManagementInBrowser()
    {
        var session = new OAuthProfileSession();
        List<Uri> opened = [];
        await using var chat = new ChatViewModel(session, _ => { }, openBrowser: uri => opened.Add(uri));
        chat.OpenAccountSettingsCommand.Execute(null);
        var profile = chat.AccountSettings!.Profile;

        await Assert.That(profile.UsesOAuth).IsTrue();
        await Assert.That(profile.CanChangePassword).IsFalse();
        await Assert.That(profile.CanChangeContactAddresses).IsFalse();
        await Assert.That(profile.CanDeactivateAccount).IsFalse();
        await Assert.That(profile.HasOAuthAccountManagement).IsTrue();
        await Assert.That(profile.CanManageAccountInBrowser).IsTrue();
        await Assert.That(profile.CanDeactivateInBrowser).IsTrue();

        profile.ManageAccountInBrowserCommand.Execute(null);
        profile.DeactivateInBrowserCommand.Execute(null);

        await Assert.That(opened).IsEquivalentTo([
            new Uri("https://auth.example.org/account/?action=org.matrix.profile"),
            new Uri("https://auth.example.org/account/?action=org.matrix.account_deactivate"),
        ]);
    }

    private sealed class OAuthProfileSession : TestChatSession
    {
        public override bool UsesOAuth => true;
        public override bool CanChangePassword => false;
        public override bool CanChangeContactAddresses => false;

        public override Uri? GetAccountManagementUrl(ChatAccountManagementAction? action = null, string? deviceId = null) => action switch
        {
            ChatAccountManagementAction.Profile => new Uri("https://auth.example.org/account/?action=org.matrix.profile"),
            ChatAccountManagementAction.AccountDeactivate => new Uri("https://auth.example.org/account/?action=org.matrix.account_deactivate"),
            null => new Uri("https://auth.example.org/account/"),
            _ => null,
        };
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(10);
    }

    private sealed class AccountActionsSession : TestChatSession
    {
        public bool AllowPasswordChange { get; init; } = true;
        public bool FailSetInvitesBlocked { get; set; }
        public (string Current, string New, bool SignOutOthers)? PasswordChange { get; private set; }

        public override bool CanChangePassword => AllowPasswordChange;

        public override Task ChangePasswordAsync(string currentPassword, string newPassword, bool signOutOtherDevices, CancellationToken cancellationToken)
        {
            PasswordChange = (currentPassword, newPassword, signOutOtherDevices);
            return Task.CompletedTask;
        }

        public override Task SetInvitesBlockedAsync(bool blocked, CancellationToken cancellationToken)
        {
            if (FailSetInvitesBlocked)
                throw new InvalidOperationException("boom");
            return base.SetInvitesBlockedAsync(blocked, cancellationToken);
        }
    }
}
