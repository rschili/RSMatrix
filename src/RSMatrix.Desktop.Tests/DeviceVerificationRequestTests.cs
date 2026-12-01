using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class DeviceVerificationRequestTests
{
    private static readonly IReadOnlyList<VerificationEmoji> SomeEmojis = [new("🐶", "Dog"), new("🔑", "Key")];

    [Test]
    public async Task New_Device_Is_Verified_After_The_Emojis_Match()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var request = new FakeVerificationRequest();
        chat.Apply(new DeviceVerificationRequested(request));

        var dialog = chat.DeviceVerificationRequest!;
        await Assert.That(dialog.Page).IsEqualTo(DeviceVerificationRequestPage.Ask);
        await Assert.That(dialog.DeviceName).IsEqualTo("Element X on Pixel");

        var started = dialog.StartCommand.ExecuteAsync(null);
        await Assert.That(dialog.Page).IsEqualTo(DeviceVerificationRequestPage.Waiting);
        request.Verification.Emojis.SetResult(SomeEmojis);
        await started;
        await Assert.That(dialog.Page).IsEqualTo(DeviceVerificationRequestPage.CompareEmojis);
        await Assert.That(dialog.Emojis).IsEquivalentTo(SomeEmojis);

        await dialog.EmojisMatchCommand.ExecuteAsync(null);
        await Assert.That(request.Verification.Confirmed).IsTrue();
        await Assert.That(dialog.Page).IsEqualTo(DeviceVerificationRequestPage.Done);

        await dialog.DismissCommand.ExecuteAsync(null);
        await Assert.That(chat.DeviceVerificationRequest).IsNull();
    }

    [Test]
    public async Task Emojis_That_Do_Not_Match_Cancel_The_Comparison()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var request = new FakeVerificationRequest();
        request.Verification.Emojis.SetResult(SomeEmojis);
        chat.Apply(new DeviceVerificationRequested(request));
        await chat.DeviceVerificationRequest!.StartCommand.ExecuteAsync(null);

        await chat.DeviceVerificationRequest!.EmojisDoNotMatchCommand.ExecuteAsync(null);

        await Assert.That(request.Verification.Confirmed).IsFalse();
        await Assert.That(request.Verification.Disposed).IsTrue();
        await Assert.That(chat.DeviceVerificationRequest).IsNull();
    }

    [Test]
    public async Task Declining_Tells_The_Other_Login_And_Closes()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var request = new FakeVerificationRequest();
        chat.Apply(new DeviceVerificationRequested(request));

        await chat.DeviceVerificationRequest!.DeclineCommand.ExecuteAsync(null);

        await Assert.That(request.Declined).IsTrue();
        await Assert.That(chat.DeviceVerificationRequest).IsNull();
    }

    [Test]
    public async Task Expired_Request_Closes_The_Dialog_And_Further_Requests_Wait_For_None()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var first = new FakeVerificationRequest();
        chat.Apply(new DeviceVerificationRequested(first));
        var dialog = chat.DeviceVerificationRequest;

        // A second request while the first is open is ignored.
        chat.Apply(new DeviceVerificationRequested(new FakeVerificationRequest()));
        await Assert.That(chat.DeviceVerificationRequest).IsSameReferenceAs(dialog);

        first.Expire();
        // The dialog closes from a continuation of the expiry.
        for (var i = 0; i < 100 && chat.DeviceVerificationRequest != null; i++)
            await Task.Delay(10);
        await Assert.That(chat.DeviceVerificationRequest).IsNull();
    }

    [Test]
    public async Task Failure_Shows_The_Message()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var request = new FakeVerificationRequest();
        request.Verification.Emojis.SetException(new InvalidOperationException("The other device cancelled."));
        chat.Apply(new DeviceVerificationRequested(request));

        await chat.DeviceVerificationRequest!.StartCommand.ExecuteAsync(null);

        await Assert.That(chat.DeviceVerificationRequest!.Page).IsEqualTo(DeviceVerificationRequestPage.Failed);
        await Assert.That(chat.DeviceVerificationRequest!.ErrorMessage).IsEqualTo("The other device cancelled.");
        await Assert.That(request.Verification.Disposed).IsTrue();
    }

    private sealed class FakeVerificationRequest : IDeviceVerificationRequest
    {
        private readonly CancellationTokenSource _expired = new();

        public FakeEmojiVerification Verification { get; } = new();
        public bool Declined { get; private set; }

        public string? DeviceName => "Element X on Pixel";
        public string DeviceId => "PIXEL";
        public CancellationToken Expired => _expired.Token;

        public Task<IEmojiVerification> AcceptAsync(CancellationToken cancellationToken) => Task.FromResult<IEmojiVerification>(Verification);

        public Task DeclineAsync(CancellationToken cancellationToken)
        {
            Declined = true;
            return Task.CompletedTask;
        }

        public void Expire() => _expired.Cancel();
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
}
