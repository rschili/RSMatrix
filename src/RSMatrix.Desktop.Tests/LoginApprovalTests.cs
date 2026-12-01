using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class LoginApprovalTests
{
    private static readonly IReadOnlyList<ConfirmationEmoji> SomeEmojis = [new("🐶", "Dog"), new("🔑", "Key")];

    [Test]
    public async Task New_Login_Is_Confirmed_After_The_Emojis_Match()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var approval = new FakeLoginApproval();
        chat.Apply(new LoginApprovalRequested(approval));

        var dialog = chat.LoginApproval!;
        await Assert.That(dialog.Page).IsEqualTo(LoginApprovalPage.Ask);
        await Assert.That(dialog.LoginName).IsEqualTo("Element X on Pixel");

        var started = dialog.StartCommand.ExecuteAsync(null);
        await Assert.That(dialog.Page).IsEqualTo(LoginApprovalPage.Waiting);
        approval.Confirmation.Emojis.SetResult(SomeEmojis);
        await started;
        await Assert.That(dialog.Page).IsEqualTo(LoginApprovalPage.CompareEmojis);
        await Assert.That(dialog.Emojis).IsEquivalentTo(SomeEmojis);

        await dialog.EmojisMatchCommand.ExecuteAsync(null);
        await Assert.That(approval.Confirmation.Confirmed).IsTrue();
        await Assert.That(dialog.Page).IsEqualTo(LoginApprovalPage.Done);

        await dialog.DismissCommand.ExecuteAsync(null);
        await Assert.That(chat.LoginApproval).IsNull();
    }

    [Test]
    public async Task Emojis_That_Do_Not_Match_Cancel_The_Comparison()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var approval = new FakeLoginApproval();
        approval.Confirmation.Emojis.SetResult(SomeEmojis);
        chat.Apply(new LoginApprovalRequested(approval));
        await chat.LoginApproval!.StartCommand.ExecuteAsync(null);

        await chat.LoginApproval!.EmojisDoNotMatchCommand.ExecuteAsync(null);

        await Assert.That(approval.Confirmation.Confirmed).IsFalse();
        await Assert.That(approval.Confirmation.Disposed).IsTrue();
        await Assert.That(chat.LoginApproval).IsNull();
    }

    [Test]
    public async Task Declining_Tells_The_Other_Login_And_Closes()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var approval = new FakeLoginApproval();
        chat.Apply(new LoginApprovalRequested(approval));

        await chat.LoginApproval!.DeclineCommand.ExecuteAsync(null);

        await Assert.That(approval.Declined).IsTrue();
        await Assert.That(chat.LoginApproval).IsNull();
    }

    [Test]
    public async Task Expired_Request_Closes_The_Dialog_And_Further_Requests_Wait_For_None()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var first = new FakeLoginApproval();
        chat.Apply(new LoginApprovalRequested(first));
        var dialog = chat.LoginApproval;

        // A second request while the first is open is ignored.
        chat.Apply(new LoginApprovalRequested(new FakeLoginApproval()));
        await Assert.That(chat.LoginApproval).IsSameReferenceAs(dialog);

        first.Expire();
        // The dialog closes from a continuation of the expiry.
        for (var i = 0; i < 100 && chat.LoginApproval != null; i++)
            await Task.Delay(10);
        await Assert.That(chat.LoginApproval).IsNull();
    }

    [Test]
    public async Task Failure_Shows_The_Message()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var approval = new FakeLoginApproval();
        approval.Confirmation.Emojis.SetException(new InvalidOperationException("The other app cancelled."));
        chat.Apply(new LoginApprovalRequested(approval));

        await chat.LoginApproval!.StartCommand.ExecuteAsync(null);

        await Assert.That(chat.LoginApproval!.Page).IsEqualTo(LoginApprovalPage.Failed);
        await Assert.That(chat.LoginApproval!.ErrorMessage).IsEqualTo("The other app cancelled.");
        await Assert.That(approval.Confirmation.Disposed).IsTrue();
    }

    private sealed class FakeLoginApproval : ILoginApproval
    {
        private readonly CancellationTokenSource _expired = new();

        public FakeEmojiConfirmation Confirmation { get; } = new();
        public bool Declined { get; private set; }

        public string? LoginName => "Element X on Pixel";
        public string LoginId => "PIXEL";
        public CancellationToken Expired => _expired.Token;

        public Task<IEmojiConfirmation> AcceptAsync(CancellationToken cancellationToken) => Task.FromResult<IEmojiConfirmation>(Confirmation);

        public Task DeclineAsync(CancellationToken cancellationToken)
        {
            Declined = true;
            return Task.CompletedTask;
        }

        public void Expire() => _expired.Cancel();
    }

    private sealed class FakeEmojiConfirmation : IEmojiConfirmation
    {
        public TaskCompletionSource<IReadOnlyList<ConfirmationEmoji>> Emojis { get; } = new();
        public bool Confirmed { get; private set; }
        public bool Disposed { get; private set; }

        public Task<IReadOnlyList<ConfirmationEmoji>> GetEmojisAsync(CancellationToken cancellationToken) => Emojis.Task;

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
