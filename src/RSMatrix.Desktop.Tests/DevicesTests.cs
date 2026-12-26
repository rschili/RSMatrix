using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

public class DevicesTests
{
    [Test]
    public async Task Only_Other_Devices_Can_Be_Inactive_And_Signed_Out()
    {
        var session = new TestChatSession();
        var lastSeen = DateTimeOffset.Now.AddDays(-120).ToUnixTimeMilliseconds();
        session.RespondOnce("/devices", new
        {
            devices = new object[]
            {
                new { device_id = "BOT", display_name = "Desktop", last_seen_ts = lastSeen },
                new { device_id = "OLDLAPTOP", last_seen_ts = lastSeen },
            },
        });
        await using var chat = new ChatViewModel(session, _ => { });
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
        await Assert.That(chat.Question!.InputPlaceholder).IsEqualTo("OLDLAPTOP");
        await Assert.That(chat.Question.InputText).IsEmpty();
        await chat.AnswerCommand.ExecuteAsync(chat.Question.Choices[0]);

        laptop.SignOutCommand.Execute(null);
        await Assert.That(chat.Question!.Title).IsEqualTo("Sign out OLDLAPTOP?");
        await Assert.That(chat.Question.IsPassword).IsTrue();
    }

    [Test]
    public async Task Browser_Managed_Sign_Out_Opens_The_Selected_Device_Without_A_Password_Prompt()
    {
        var session = new TestChatSession { IsOAuth = true };
        session.RespondOnce("/devices", new { devices = new[] { new { device_id = "BOT" }, new { device_id = "PHONE" } } });
        Uri? opened = null;
        await using var chat = new ChatViewModel(session, _ => { }, openBrowser: uri => opened = uri);
        var devices = new DevicesViewModel(chat);
        await devices.LoadAsync();

        devices.OtherDevices.Single().SignOutCommand.Execute(null);
        await Assert.That(chat.Question).IsNull();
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
    public async Task Creating_A_Recovery_Key_Shows_It_And_Clears_The_Backup_Warning()
    {
        await using var chat = new ChatViewModel(new DevicesSession(), _ => { });
        var devices = new DevicesViewModel(chat);
        await Assert.That(devices.IsKeyBackupMismatched).IsTrue();

        devices.AskForNewRecoveryKeyCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));

        await Assert.That(chat.RecoveryKey?.RecoveryKey).IsEqualTo("FRESH KEY");
        await Assert.That(chat.HasKeyBackupWarning).IsFalse();
        await Assert.That(devices.IsKeyBackupMismatched).IsFalse();
    }

    [Test]
    public async Task Reset_Encryption_Warns_And_Requires_A_Click_Even_With_A_Password()
    {
        await using var chat = new ChatViewModel(new DevicesSession(), _ => { });
        var devices = new DevicesViewModel(chat);
        devices.AskToResetEncryptionCommand.Execute(null);
        await Assert.That(chat.Question!.IsPassword).IsTrue();
        await Assert.That(chat.Question.HasWarning).IsTrue();
        chat.Question.InputText = "secret";
        await Assert.That(chat.Question.EnterChoice).IsNull();
        await chat.AnswerCommand.ExecuteAsync(chat.Question.Choices.Single(c => c.IsAccent));

        await Assert.That(chat.RecoveryKey?.RecoveryKey).IsEqualTo("RESET KEY");
    }

    [Test]
    public async Task Browser_Reset_Shows_The_Approval_Address_Until_Confirmation()
    {
        var session = new DevicesSession { IsOAuth = true };
        Uri? opened = null;
        await using var chat = new ChatViewModel(session, _ => { }, openBrowser: uri => opened = uri);
        var devices = new DevicesViewModel(chat);
        devices.AskToResetEncryptionCommand.Execute(null);
        await Assert.That(chat.Question!.HasInput).IsFalse();
        await Assert.That(chat.Question.EnterChoice).IsNull();
        var reset = chat.AnswerCommand.ExecuteAsync(chat.Question.Choices.Single(c => c.IsAccent));
        await Assert.That(opened).IsEqualTo(session.ApprovalUrl);
        await Assert.That(devices.ApprovalUrl).IsEqualTo(session.ApprovalUrl.AbsoluteUri);
        await Assert.That(chat.RecoveryKey).IsNull();

        session.Approval.SetResult("NEW KEY");
        await reset;
        await Assert.That(devices.IsWaitingForBrowserApproval).IsFalse();
        await Assert.That(chat.RecoveryKey?.RecoveryKey).IsEqualTo("NEW KEY");
    }

    [Test]
    public async Task Reset_Without_A_Browser_Reports_An_Error_Instead_Of_Waiting()
    {
        await using var chat = new ChatViewModel(new DevicesSession { IsOAuth = true }, _ => { });
        var devices = new DevicesViewModel(chat);
        devices.AskToResetEncryptionCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));
        await Assert.That(devices.IsWaitingForBrowserApproval).IsFalse();
        await Assert.That(devices.ErrorText).Contains("Browser approval");
    }

    private sealed class DevicesSession : TestChatSession, IEncryptionReset
    {
        private KeyBackupState _backup = KeyBackupState.Mismatched;
        public override KeyBackupState KeyBackupState => _backup;

        public override Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken)
        {
            _backup = KeyBackupState.Active;
            return Task.FromResult("FRESH KEY");
        }

        public override Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken)
            => Task.FromResult("RESET KEY");

        public override Task<IEncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken)
            => Task.FromResult<IEncryptionReset>(this);

        public Uri ApprovalUrl { get; } = new("https://auth.example.org/approve");
        public TaskCompletionSource<string> Approval { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> CompleteAsync(CancellationToken cancellationToken) => Approval.Task.WaitAsync(cancellationToken);
    }
}
