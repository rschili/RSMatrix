using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

public class DevicesTests
{
    [Test]
    public async Task Only_Other_Devices_Can_Be_Inactive_And_Signed_Out()
    {
        using var session = new DesktopTestContext();
        var lastSeen = DateTimeOffset.Now.AddDays(-120).ToUnixTimeMilliseconds();
        session.RespondOnce("/devices", new
        {
            devices = new object[]
            {
                new { device_id = "BOT", display_name = "Desktop", last_seen_ts = lastSeen },
                new { device_id = "OLDLAPTOP", last_seen_ts = lastSeen },
            },
        });
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var devices = new DevicesViewModel(chat);
        await devices.LoadAsync();

        await Assert.That(devices.CurrentDevice!.Name).IsEqualTo("Desktop");
        await Assert.That(devices.CurrentDevice.Details).Contains("Active now");
        await Assert.That(devices.CurrentDevice.IsInactive).IsFalse();
        await Assert.That(devices.CurrentDevice.CanSignOut).IsFalse();
        var laptop = devices.OtherDevices.Single();
        await Assert.That(laptop.Name).IsEqualTo("OLDLAPTOP");
        await Assert.That(laptop.Details).IsEqualTo("Not verified · Active 4 months ago");
        await Assert.That(laptop.IsInactive).IsTrue();

        laptop.RenameCommand.Execute(null);
        await Assert.That(chat.AccountQuestion!.InputPlaceholder).IsEqualTo("OLDLAPTOP");
        await Assert.That(chat.AccountQuestion.InputText).IsEmpty();
        await chat.AccountQuestion!.AnswerCommand.ExecuteAsync(chat.AccountQuestion.Choices[0]);

        laptop.SignOutCommand.Execute(null);
        await Assert.That(chat.AccountQuestion!.Title).IsEqualTo("Sign out OLDLAPTOP?");
        await Assert.That(chat.AccountQuestion.IsPassword).IsTrue();
    }

    [Test]
    public async Task Browser_Managed_Sign_Out_Opens_The_Selected_Device_Without_A_Password_Prompt()
    {
        using var session = new DesktopTestContext { IsOAuth = true };
        session.RespondOnce("/devices", new { devices = new[] { new { device_id = "BOT" }, new { device_id = "PHONE" } } });
        Uri? opened = null;
        await using var chat = new ChatViewModel(session.Client, _ => { }, openBrowser: uri => opened = uri);
        var devices = new DevicesViewModel(chat);
        await devices.LoadAsync();

        devices.OtherDevices.Single().SignOutCommand.Execute(null);
        await Assert.That(chat.AccountQuestion).IsNull();
        await Assert.That(opened?.AbsoluteUri).IsEqualTo("https://auth.example.org/account/?action=org.matrix.device_delete&device_id=PHONE");
    }

    [Test]
    [Arguments(3, "Active now")]
    [Arguments(42, "Active 42 minutes ago")]
    [Arguments(90, "Active an hour ago")]
    [Arguments(60 * 5, "Active 5 hours ago")]
    [Arguments(60 * 30, "Active yesterday")]
    [Arguments(60 * 24 * 12, "Active 12 days ago")]
    [Arguments(60 * 24 * 100, "Active 3 months ago")]
    [Arguments(60 * 24 * 400, "Active a year ago")]
    [Arguments(60 * 24 * 1000, "Active 2 years ago")]
    public async Task Activity_Reads_As_A_Rough_Time(int minutesAgo, string expected)
    {
        var now = DateTimeOffset.Now;
        var device = new Device("ID", null, now.AddMinutes(-minutesAgo), null, IsCurrent: false, IsVerified: true);

        await Assert.That(DeviceRowViewModel.DescribeActivity(device, now)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("::ffff:192.168.1.109", "192.168.1.109")]
    [Arguments("192.168.1.109", "192.168.1.109")]
    [Arguments("2001:db8::1", "2001:db8::1")]
    [Arguments(null, null)]
    public async Task Addresses_Show_IPv4_Plainly(string? address, string? expected)
    {
        await Assert.That(DeviceRowViewModel.DescribeAddress(address)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Reset_Encryption_Warns_And_Requires_A_Click(bool browser)
    {
        using var context = new DesktopTestContext { IsOAuth = browser };
        await using var chat = new ChatViewModel(context.Client, _ => { });
        var devices = new DevicesViewModel(chat);
        devices.AskToResetEncryptionCommand.Execute(null);
        await Assert.That(chat.AccountQuestion!.HasInput).IsEqualTo(!browser);
        await Assert.That(chat.AccountQuestion.IsPassword).IsEqualTo(!browser);
        await Assert.That(chat.AccountQuestion.HasWarning).IsTrue();
        if (!browser)
            chat.AccountQuestion.InputText = "secret";
        await Assert.That(chat.AccountQuestion.EnterChoice).IsNull();
    }
}
