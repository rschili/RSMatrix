using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class DevicesTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static QuestionChoice Choice(ChatViewModel chat, string text) => chat.Question!.Choices.Single(c => c.Text == text);

    [Test]
    public async Task The_Page_Shows_This_Device_Apart_From_The_Others()
    {
        var session = new DevicesSession();
        await using var chat = new ChatViewModel(session, _ => { });

        var devices = await OpenDevicesAsync(chat);

        await Assert.That(devices.CurrentDevice!.Name).IsEqualTo("RSMatrix on Fedora Linux");
        await Assert.That(devices.CurrentDevice.Details).IsEqualTo("Verified · Active now · 5.6.7.8");
        await Assert.That(devices.CurrentDevice.CanSignOut).IsFalse();
        await Assert.That(devices.OtherDevices.Select(d => d.Name)).IsEquivalentTo(["Element X on Pixel 8", "OLDLAPTOP"]);
        await Assert.That(devices.OtherDevices[0].Details).IsEqualTo("Verified · Active 2 hours ago · 1.2.3.4");
        await Assert.That(devices.OtherDevices[0].IsInactive).IsFalse();
        await Assert.That(devices.OtherDevices[1].Details).IsEqualTo("Not verified · Active 4 months ago");
        await Assert.That(devices.OtherDevices[1].IsInactive).IsTrue();
    }

    [Test]
    public async Task Renaming_Starts_From_The_Current_Name()
    {
        var session = new DevicesSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var devices = await OpenDevicesAsync(chat);

        devices.OtherDevices[0].RenameCommand.Execute(null);
        await Assert.That(chat.Question!.InputText).IsEqualTo("Element X on Pixel 8");
        chat.Question.InputText = " Phone ";
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Rename"));

        await Assert.That(devices.OtherDevices[0].Name).IsEqualTo("Phone");
    }

    [Test]
    public async Task Signing_Out_Asks_For_The_Password_And_Says_When_It_Is_Wrong()
    {
        var session = new DevicesSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var devices = await OpenDevicesAsync(chat);

        devices.OtherDevices[1].SignOutCommand.Execute(null);
        await Assert.That(chat.Question!.Title).IsEqualTo("Sign out OLDLAPTOP?");
        await Assert.That(chat.Question.IsPassword).IsTrue();
        chat.Question.InputText = "wrong";
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Sign out"));
        await Assert.That(devices.ErrorText).IsEqualTo("Signing out failed: The password is wrong.");
        await Assert.That(devices.OtherDevices.Count).IsEqualTo(2);

        devices.OtherDevices[1].SignOutCommand.Execute(null);
        chat.Question!.InputText = DevicesSession.Password;
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Sign out"));

        await Assert.That(devices.ErrorText).IsNull();
        await Assert.That(devices.OtherDevices.Select(d => d.Id)).IsEquivalentTo(["PIXEL"]);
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
        var device = new ChatDevice("ID", null, Now.AddMinutes(-minutesAgo), null, IsCurrent: false, IsVerified: true);

        await Assert.That(DeviceRowViewModel.DescribeActivity(device, Now)).IsEqualTo(expected);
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
    public async Task New_Recovery_Key_Asks_First_And_Shows_The_New_Key()
    {
        var session = new DevicesSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var devices = await OpenDevicesAsync(chat);

        devices.AskForNewRecoveryKeyCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));

        await Assert.That(chat.RecoveryKey).IsNotNull();
        await Assert.That(chat.RecoveryKey!.RecoveryKey).IsEqualTo("FRESH KEY");
        chat.RecoveryKey.CloseCommand.Execute(null);
        await Assert.That(chat.RecoveryKey).IsNull();
    }

    [Test]
    public async Task New_Recovery_Key_Clears_Key_Backup_Mismatch_Warning()
    {
        var session = new DevicesSession { CurrentBackupState = ChatKeyBackupState.Mismatched };
        await using var chat = new ChatViewModel(session, _ => { });
        var devices = await OpenDevicesAsync(chat);

        await Assert.That(chat.HasKeyBackupWarning).IsTrue();
        await Assert.That(devices.IsKeyBackupMismatched).IsTrue();

        devices.AskForNewRecoveryKeyCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));

        await Assert.That(chat.HasKeyBackupWarning).IsFalse();
        await Assert.That(devices.IsKeyBackupMismatched).IsFalse();
    }

    [Test]
    public async Task Reset_Encryption_Asks_For_Password_Reloads_Devices_And_Shows_The_New_Key()
    {
        var session = new DevicesSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var devices = await OpenDevicesAsync(chat);
        await Assert.That(devices.OtherDevices[0].Details).Contains("Verified");

        devices.AskToResetEncryptionCommand.Execute(null);
        await Assert.That(chat.Question!.IsPassword).IsTrue();
        await Assert.That(chat.Question.HasWarning).IsTrue();
        await Assert.That(chat.Question.EnterChoice).IsNull();
        chat.Question.InputText = DevicesSession.Password;
        await chat.AnswerCommand.ExecuteAsync(chat.Question.Choices.Single(c => c.IsAccent));

        await Assert.That(chat.RecoveryKey).IsNotNull();
        await Assert.That(chat.RecoveryKey!.RecoveryKey).IsEqualTo("RESET KEY");
        await Assert.That(devices.OtherDevices[0].Details).Contains("Not verified");
    }

    private static async Task<DevicesViewModel> OpenDevicesAsync(ChatViewModel chat)
    {
        chat.OpenAccountSettingsCommand.Execute(null);
        var devices = chat.AccountSettings!.Devices;
        for (var i = 0; i < 100 && devices.CurrentDevice == null; i++)
            await Task.Delay(20);
        return devices;
    }

    [Test]
    public async Task On_Servers_That_Manage_Accounts_In_The_Browser_Sign_Out_And_Reset_Open_The_Browser()
    {
        var session = new OAuthDevicesSession();
        List<Uri> opened = [];
        await using var chat = new ChatViewModel(session, _ => { }, openBrowser: uri => opened.Add(uri));
        var devices = await OpenDevicesAsync(chat);

        // Signing out another device on OAuth opens the account management device_delete URL directly (no password dialog).
        var phone = devices.OtherDevices.Single(d => d.Id == "PIXEL");
        phone.SignOutCommand.Execute(null);
        await Assert.That(chat.Question).IsNull();
        await Assert.That(opened).IsEquivalentTo([new Uri("https://auth.example.org/account/?action=org.matrix.device_delete&device_id=PIXEL")]);

        // Reset encryption confirms without password input, opens ApprovalUrl, and shows the new recovery key.
        devices.AskToResetEncryptionCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.IsPassword).IsFalse();

        var reset = new FakeOAuthReset(new Uri("https://auth.example.org/account/?action=org.matrix.cross_signing_reset"));
        session.NextReset = reset;
        var confirmTask = chat.AnswerCommand.ExecuteAsync(chat.Question.Choices.Single(c => c.IsAccent));
        await Assert.That(devices.IsWaitingForBrowserApproval).IsTrue();
        await Assert.That(devices.ApprovalUrl).IsEqualTo("https://auth.example.org/account/?action=org.matrix.cross_signing_reset");
        await Assert.That(opened.Last()).IsEqualTo(new Uri("https://auth.example.org/account/?action=org.matrix.cross_signing_reset"));

        reset.Complete("OAUTH DEVICES RESET KEY");
        await confirmTask;

        await Assert.That(devices.IsWaitingForBrowserApproval).IsFalse();
        await Assert.That(chat.RecoveryKey?.RecoveryKey).IsEqualTo("OAUTH DEVICES RESET KEY");

        // Without an openBrowser handler, DevicesViewModel reports an error instead of hanging.
        await using var noBrowserChat = new ChatViewModel(session, _ => { });
        var noBrowserDevices = await OpenDevicesAsync(noBrowserChat);
        session.NextReset = new FakeOAuthReset(new Uri("https://auth.example.org/account/?action=org.matrix.cross_signing_reset"));
        noBrowserDevices.AskToResetEncryptionCommand.Execute(null);
        await noBrowserChat.AnswerCommand.ExecuteAsync(noBrowserChat.Question!.Choices.Single(c => c.IsAccent));
        await Assert.That(noBrowserDevices.IsWaitingForBrowserApproval).IsFalse();
        await Assert.That(noBrowserDevices.ErrorText).Contains("Browser approval");
    }

    private sealed class OAuthDevicesSession : DevicesSession
    {
        public FakeOAuthReset? NextReset { get; set; }
        public override bool ManagesAccountInBrowser => true;

        public override Uri? GetAccountManagementUrl(ChatAccountManagementAction? action = null, string? deviceId = null) => action switch
        {
            ChatAccountManagementAction.DeviceDelete => new Uri($"https://auth.example.org/account/?action=org.matrix.device_delete&device_id={deviceId}"),
            null => new Uri("https://auth.example.org/account/"),
            _ => null,
        };

        public override Task<IEncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken)
            => Task.FromResult<IEncryptionReset>(NextReset ?? throw new InvalidOperationException("No reset configured."));
    }

    private sealed class FakeOAuthReset(Uri? approvalUrl) : IEncryptionReset
    {
        private readonly TaskCompletionSource<string> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Uri? ApprovalUrl { get; } = approvalUrl;
        public Task<string> CompleteAsync(CancellationToken cancellationToken) => _tcs.Task.WaitAsync(cancellationToken);
        public void Complete(string key) => _tcs.TrySetResult(key);
    }

    /// <summary>This device, a phone and a laptop nobody used for months. Renaming and signing out change the list.</summary>
    private class DevicesSession : TestChatSession
    {
        public const string Password = "secret";

        private readonly List<ChatDevice> _devices =
        [
            new("THIS", "RSMatrix on Fedora Linux", Now, "5.6.7.8", IsCurrent: true, IsVerified: true),
            new("PIXEL", "Element X on Pixel 8", Now.AddHours(-2), "1.2.3.4", IsCurrent: false, IsVerified: true),
            new("OLDLAPTOP", null, Now.AddDays(-120), null, IsCurrent: false, IsVerified: false),
        ];

        public override Task<IReadOnlyList<ChatDevice>> GetDevicesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ChatDevice>>([.. _devices]);

        public override Task RenameDeviceAsync(string deviceId, string name, CancellationToken cancellationToken)
        {
            var index = _devices.FindIndex(d => d.Id == deviceId);
            _devices[index] = _devices[index] with { Name = name };
            return Task.CompletedTask;
        }

        public override Task SignOutDeviceAsync(string deviceId, string password, CancellationToken cancellationToken)
        {
            if (password != Password)
                throw new ArgumentException("The password is wrong.");
            _devices.RemoveAll(d => d.Id == deviceId);
            return Task.CompletedTask;
        }

        public ChatKeyBackupState CurrentBackupState { get; set; } = ChatKeyBackupState.Active;
        public override ChatKeyBackupState KeyBackupState => CurrentBackupState;

        public override Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken)
        {
            CurrentBackupState = ChatKeyBackupState.Active;
            return Task.FromResult("FRESH KEY");
        }

        public override Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken)
        {
            if (password != Password)
                throw new ArgumentException("The password is wrong.");
            for (var i = 0; i < _devices.Count; i++)
                if (!_devices[i].IsCurrent)
                    _devices[i] = _devices[i] with { IsVerified = false };
            return Task.FromResult("RESET KEY");
        }
    }
}
