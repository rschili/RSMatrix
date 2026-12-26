using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class UserVerificationTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");

    [Test]
    public async Task Expiring_Incoming_Request_Dismisses_Banner()
    {
        using var context = new RSMatrix.Tests.MatrixTestContext();
        await using var chat = new ChatViewModel(context.Client, _ => { });
        var room = context.Room();
        var request = new Models.UserVerificationRequest(null!, room, TestRoomExtensions.ToRoomUser(room, Alice),
            new(Alice.UserId, "PHONE", "", ""), new("", null), "$request", TimeSpan.FromMinutes(1), chat.Lifetime);
        chat.Apply((Models.Request)request);
        await Assert.That(chat.IncomingUserVerification!.PromptText).IsEqualTo("Alice wants to confirm identities with you.");
        request.Expire();
        await Wait.UntilAsync(() => chat.IncomingUserVerification == null);
    }

    [Test]
    [Arguments("m.mismatched_sas", true, "The other user reported that the emojis didn't match.")]
    [Arguments("m.user", false, "The other user cancelled.")]
    public async Task Only_Emoji_Mismatch_Shows_A_Warning(string code, bool mismatch, string description)
    {
        var dialog = new UserVerificationViewModel(Alice, _ => throw new VerificationCancelledException(code, "cancelled"), () => { });
        await dialog.StartCommand.ExecuteAsync(null);
        await Assert.That(dialog.IsMismatchWarning).IsEqualTo(mismatch);
        await Assert.That(dialog.IsPlainError).IsEqualTo(!mismatch);
        await Assert.That(dialog.ErrorText).IsEqualTo(description);
    }

    [Test]
    public async Task Member_CanVerify_Follows_Verification_And_Notice_State()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var member = new MemberViewModel(new ChatMember(Alice, IsInvited: false), () => DateTimeOffset.UtcNow, chat);
        await Assert.That(member.CanVerify).IsTrue();

        member.Encryption = new ChatUserEncryption(IsVerified: true);
        await Assert.That(member.CanVerify).IsFalse();

        member.Encryption = new ChatUserEncryption(IsVerified: false,
            new Models.UserEncryptionNotice(Models.UserEncryptionNoticeKind.VerifiedIdentityChanged, "Keys changed"));
        await Assert.That(member.CanVerify).IsFalse();

        member.Encryption = new ChatUserEncryption(IsVerified: false,
            new Models.UserEncryptionNotice(Models.UserEncryptionNoticeKind.IdentityChanged, "Keys changed"));
        await Assert.That(member.CanVerify).IsTrue();
    }

    [Test]
    public async Task Dismissing_While_Start_Is_In_Flight_Cancels_Start_Token()
    {
        var startGate = new TaskCompletionSource<Models.EmojiVerification>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;
        var closed = false;
        var dialog = new UserVerificationViewModel(Alice, ct =>
        {
            observedToken = ct;
            return startGate.Task.WaitAsync(ct);
        }, () => closed = true);
        var startTask = dialog.StartCommand.ExecuteAsync(null);
        await Assert.That(dialog.Page).IsEqualTo(UserVerificationPage.Waiting);
        await Assert.That(observedToken.CanBeCanceled).IsTrue();
        await Assert.That(observedToken.IsCancellationRequested).IsFalse();

        await dialog.DismissCommand.ExecuteAsync(null);
        await Assert.That(observedToken.IsCancellationRequested).IsTrue();
        await Assert.That(closed).IsTrue();
        await startTask;
    }

    [Test]
    public async Task DirectRoom_CanVerifyDirectPartner_Follows_Partner_Encryption_And_Starts_Verification()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });

        var groupRoom = new TestRoom("!group:example.org", "Group", IsEncrypted: true);
        var dm = new TestRoom("!dm:example.org", "Alice", IsEncrypted: true, IsDirect: true) { Members = [Alice] };
        chat.Join(groupRoom);
        chat.Join(dm);

        var groupVm = chat.Rooms.Single(r => r.RoomId == groupRoom.RoomId);
        var dmVm = chat.Rooms.Single(r => r.RoomId == dm.RoomId);
        await Assert.That(groupVm.CanVerifyDirectPartner).IsFalse();
        await Assert.That(dmVm.CanVerifyDirectPartner).IsTrue();

        // Verified partner hides Verify….
        var alice = session.Client.GetOrAddUser(Alice.MatrixId);
        alice.IsVerified = true;
        chat.Apply(new Models.UserEncryptionChanged(alice));
        await Assert.That(dmVm.CanVerifyDirectPartner).IsFalse();

        // VerifiedIdentityChanged stays hidden until accepted.
        alice.IsVerified = false;
        alice.EncryptionNotice = new(Models.UserEncryptionNoticeKind.VerifiedIdentityChanged, "Keys changed");
        chat.Apply(new Models.UserEncryptionChanged(alice));
        await Assert.That(dmVm.CanVerifyDirectPartner).IsFalse();

        // Once accepted back to unverified, Verify… returns and starts verification.
        alice.EncryptionNotice = null;
        chat.Apply(new Models.UserEncryptionChanged(alice));
        await Assert.That(dmVm.CanVerifyDirectPartner).IsTrue();

        dmVm.VerifyDirectPartnerCommand.Execute(null);
        await Assert.That(chat.UserVerification).IsNotNull();
        await Assert.That(chat.UserVerification!.User.UserId).IsEqualTo(Alice.UserId);
    }
}
