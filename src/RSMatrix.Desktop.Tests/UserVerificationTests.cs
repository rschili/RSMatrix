using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class UserVerificationTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly IReadOnlyList<VerificationEmoji> SomeEmojis = [new("🐶", "Dog"), new("🔑", "Key")];

    [Test]
    public async Task Initiating_Verification_Shows_Intro_Then_Emojis_And_Completes()
    {
        var session = new VerifyingSession();
        await using var chat = new ChatViewModel(session, _ => { });

        chat.StartUserVerification(Alice);
        var panel = chat.UserVerification!;
        await Assert.That(panel.Page).IsEqualTo(UserVerificationPage.Intro);
        await Assert.That(chat.IsUserVerificationOpen).IsTrue();
        await Assert.That(session.StartedUserId).IsNull();

        var started = panel.StartCommand.ExecuteAsync(null);
        await Assert.That(panel.Page).IsEqualTo(UserVerificationPage.Waiting);
        await Assert.That(session.StartedUserId).IsEqualTo(Alice.UserId);

        session.Verification.Emojis.SetResult(SomeEmojis);
        await started;
        await Assert.That(panel.Page).IsEqualTo(UserVerificationPage.CompareEmojis);
        await Assert.That(panel.Emojis).IsEquivalentTo(SomeEmojis);

        await panel.ConfirmMatchCommand.ExecuteAsync(null);
        await Assert.That(session.Verification.Confirmed).IsTrue();
        await Assert.That(panel.Page).IsEqualTo(UserVerificationPage.Done);

        await panel.CancelCommand.ExecuteAsync(null);
        await Assert.That(chat.UserVerification).IsNull();
        await Assert.That(chat.IsUserVerificationOpen).IsFalse();
    }

    [Test]
    public async Task Cancelling_From_Emojis_Disposes_Verification_And_Closes_Panel()
    {
        var session = new VerifyingSession();
        session.Verification.Emojis.SetResult(SomeEmojis);
        await using var chat = new ChatViewModel(session, _ => { });

        chat.StartUserVerification(Alice);
        await chat.UserVerification!.StartCommand.ExecuteAsync(null);
        await chat.UserVerification!.CancelCommand.ExecuteAsync(null);

        await Assert.That(session.Verification.Confirmed).IsFalse();
        await Assert.That(session.Verification.Disposed).IsTrue();
        await Assert.That(chat.UserVerification).IsNull();
    }

    [Test]
    public async Task Incoming_Request_Shows_Banner_And_Accepting_Opens_Side_Panel()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var request = new FakeUserVerificationRequest(Alice);
        chat.Apply(new UserVerificationRequested(request));

        var banner = chat.IncomingUserVerification!;
        await Assert.That(banner.PromptText).IsEqualTo("Alice wants to confirm identities with you.");
        await Assert.That(chat.UserVerification).IsNull();

        banner.AcceptCommand.Execute(null);
        await Assert.That(chat.IncomingUserVerification).IsNull();
        var panel = chat.UserVerification!;
        await Assert.That(panel.Page).IsEqualTo(UserVerificationPage.Waiting);

        request.Verification.Emojis.SetResult(SomeEmojis);
        for (var i = 0; i < 100 && panel.Page != UserVerificationPage.CompareEmojis; i++)
            await Task.Delay(10);
        await Assert.That(panel.Page).IsEqualTo(UserVerificationPage.CompareEmojis);

        await panel.ConfirmMatchCommand.ExecuteAsync(null);
        await Assert.That(request.Verification.Confirmed).IsTrue();
        await Assert.That(panel.Page).IsEqualTo(UserVerificationPage.Done);
    }

    [Test]
    public async Task Declining_Incoming_Banner_Notifies_Sender_And_Dismisses()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var request = new FakeUserVerificationRequest(Alice);
        chat.Apply(new UserVerificationRequested(request));

        await chat.IncomingUserVerification!.DeclineCommand.ExecuteAsync(null);

        await Assert.That(request.Declined).IsTrue();
        await Assert.That(chat.IncomingUserVerification).IsNull();
    }

    [Test]
    public async Task Expiring_Incoming_Request_Dismisses_Banner()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var request = new FakeUserVerificationRequest(Alice);
        chat.Apply(new UserVerificationRequested(request));

        request.Expire();
        for (var i = 0; i < 100 && chat.IncomingUserVerification != null; i++)
            await Task.Delay(10);
        await Assert.That(chat.IncomingUserVerification).IsNull();
    }

    [Test]
    public async Task Mismatch_Failure_Shows_Warning_And_Plain_Failure_Shows_Error()
    {
        var session = new VerifyingSession();
        session.Verification.Emojis.SetException(new InvalidOperationException("The other user reported that the emojis didn't match.",
            new VerificationCancelledException("m.mismatched_sas", "Mismatch")));
        await using var chat = new ChatViewModel(session, _ => { });

        chat.StartUserVerification(Alice);
        await chat.UserVerification!.StartCommand.ExecuteAsync(null);

        await Assert.That(chat.UserVerification!.Page).IsEqualTo(UserVerificationPage.Failed);
        await Assert.That(chat.UserVerification!.IsMismatchWarning).IsTrue();
        await Assert.That(chat.UserVerification!.IsPlainError).IsFalse();

        var plainSession = new VerifyingSession();
        plainSession.Verification.Emojis.SetException(new InvalidOperationException("This user hasn't set up encryption."));
        await using var chat2 = new ChatViewModel(plainSession, _ => { });
        chat2.StartUserVerification(Alice);
        await chat2.UserVerification!.StartCommand.ExecuteAsync(null);

        await Assert.That(chat2.UserVerification!.Page).IsEqualTo(UserVerificationPage.Failed);
        await Assert.That(chat2.UserVerification!.IsMismatchWarning).IsFalse();
        await Assert.That(chat2.UserVerification!.IsPlainError).IsTrue();
    }

    [Test]
    public async Task Member_CanVerify_Follows_Verification_And_Notice_State()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var member = new MemberViewModel(new ChatMember(Alice, IsInvited: false), () => DateTimeOffset.UtcNow, chat);
        await Assert.That(member.CanVerify).IsTrue();

        member.Encryption = new ChatUserEncryption(IsVerified: true);
        await Assert.That(member.CanVerify).IsFalse();

        member.Encryption = new ChatUserEncryption(IsVerified: false,
            new ChatUserEncryptionNotice(ChatUserEncryptionNoticeKind.VerifiedIdentityChanged, "Keys changed"));
        await Assert.That(member.CanVerify).IsTrue();
    }

    private sealed class VerifyingSession : TestChatSession
    {
        public string? StartedUserId { get; private set; }
        public FakeEmojiVerification Verification { get; } = new();

        public override Task<IEmojiVerification> VerifyUserAsync(string userId, CancellationToken cancellationToken)
        {
            StartedUserId = userId;
            return Task.FromResult<IEmojiVerification>(Verification);
        }
    }

    private sealed class FakeUserVerificationRequest(ChatUser from) : IUserVerificationRequest
    {
        private readonly CancellationTokenSource _expiry = new();
        public FakeEmojiVerification Verification { get; } = new();
        public bool Declined { get; private set; }

        public ChatUser From => from;
        public string RoomId => "!dm:example.org";
        public CancellationToken Expired => _expiry.Token;

        public Task<IEmojiVerification> AcceptAsync(CancellationToken cancellationToken)
            => Task.FromResult<IEmojiVerification>(Verification);

        public Task DeclineAsync(CancellationToken cancellationToken)
        {
            Declined = true;
            return Task.CompletedTask;
        }

        public void Expire() => _expiry.Cancel();
    }

    private sealed class FakeEmojiVerification : IEmojiVerification
    {
        public TaskCompletionSource<IReadOnlyList<VerificationEmoji>> Emojis { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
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
