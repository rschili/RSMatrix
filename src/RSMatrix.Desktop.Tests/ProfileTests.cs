using RSMatrix.Desktop.Sample;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class ProfileTests
{
    [Test]
    public async Task Saving_A_New_Name_Updates_The_Badge_And_Starts_The_Page_Over()
    {
        await using var chat = new ChatViewModel(new SampleChatSession(), _ => { });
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
        await using var chat = new ChatViewModel(new SampleChatSession(), _ => { });
        chat.OpenAccountSettingsCommand.Execute(null);
        var profile = chat.AccountSettings!.Profile;

        await profile.ChoosePictureAsync("not a picture"u8.ToArray());

        await Assert.That(profile.ErrorText).IsEqualTo("That file isn't a picture.");
        await Assert.That(profile.NewPicture).IsNull();
        await Assert.That(profile.SaveCommand.CanExecute(null)).IsFalse();
    }
}
