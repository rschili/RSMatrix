using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class LoginSecurityTests
{
    [Test]
    public async Task Account_Without_Encryption_Gets_It_And_Sees_The_Recovery_Key_Before_The_Chats()
    {
        var session = new SecuritySession(LoginSecurity.EncryptionNotSetUp);
        await using var chat = new ChatViewModel(session, _ => { });

        var screen = chat.SecurityScreen!;
        await Assert.That(session.SetUpCount).IsEqualTo(1);
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.RecoveryKey);
        await Assert.That(screen.RecoveryKey).IsEqualTo("NEW KEY");

        screen.ContinueCommand.Execute(null);
        await Assert.That(chat.SecurityScreen).IsNull();
    }

    [Test]
    public async Task Failed_Setup_Shows_The_Error_And_Can_Be_Retried()
    {
        var session = new SecuritySession(LoginSecurity.EncryptionNotSetUp) { SetUpFailure = new InvalidOperationException("offline") };
        await using var chat = new ChatViewModel(session, _ => { });

        var screen = chat.SecurityScreen!;
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.SettingUp);
        await Assert.That(screen.ErrorMessage).IsEqualTo("Encryption couldn't be set up: offline");

        session.SetUpFailure = null;
        await screen.SetUpCommand.ExecuteAsync(null);
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.RecoveryKey);
        await Assert.That(screen.ErrorMessage).IsNull();
    }

    [Test]
    public async Task Unconfirmed_Login_Is_Confirmed_With_The_Recovery_Key()
    {
        var session = new SecuritySession(LoginSecurity.NotConfirmed);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.Confirm);
        await Assert.That(screen.Notice).IsNull();
        await Assert.That(screen.ConfirmCommand.CanExecute(null)).IsFalse();

        screen.EnteredRecoveryKey = "WRONG";
        await screen.ConfirmCommand.ExecuteAsync(null);
        await Assert.That(screen.ErrorMessage).IsEqualTo("That recovery key doesn't match your account.");
        await Assert.That(chat.SecurityScreen).IsSameReferenceAs(screen);

        screen.EnteredRecoveryKey = "  RIGHT KEY \n";
        await screen.ConfirmCommand.ExecuteAsync(null);
        await Assert.That(session.ConfirmedWith).IsEqualTo("RIGHT KEY");
        await Assert.That(chat.SecurityScreen).IsNull();
    }

    [Test]
    public async Task Matching_Emojis_From_Another_App_Confirm_The_Login()
    {
        var session = new SecuritySession(LoginSecurity.NotConfirmed);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;

        var asking = screen.ConfirmFromOtherAppCommand.ExecuteAsync(null);
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.WaitingForOtherApp);
        session.Confirmation.Emojis.SetResult([new("🐶", "Dog"), new("🔑", "Key")]);
        await asking;
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.CompareEmojis);
        await Assert.That(screen.Emojis.Select(e => e.Name)).IsEquivalentTo(["Dog", "Key"]);

        await screen.EmojisMatchCommand.ExecuteAsync(null);
        await Assert.That(session.Confirmation.Confirmed).IsTrue();
        await Assert.That(session.Confirmation.Disposed).IsTrue();
        await Assert.That(chat.SecurityScreen).IsNull();
    }

    [Test]
    public async Task Emojis_That_Do_Not_Match_Cancel_And_Go_Back()
    {
        var session = new SecuritySession(LoginSecurity.NotConfirmed);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;
        var asking = screen.ConfirmFromOtherAppCommand.ExecuteAsync(null);
        session.Confirmation.Emojis.SetResult([new("🐶", "Dog")]);
        await asking;

        await screen.EmojisDoNotMatchCommand.ExecuteAsync(null);

        await Assert.That(session.Confirmation.Disposed).IsTrue();
        await Assert.That(session.Confirmation.Confirmed).IsFalse();
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.Confirm);
        await Assert.That(screen.ErrorMessage).IsEqualTo("This login wasn't confirmed, because the emojis didn't match.");
    }

    [Test]
    public async Task Other_App_Cancelling_Goes_Back_And_Says_Why()
    {
        var session = new SecuritySession(LoginSecurity.NotConfirmed);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;
        var asking = screen.ConfirmFromOtherAppCommand.ExecuteAsync(null);

        session.Confirmation.Emojis.SetException(new InvalidOperationException("The other app cancelled."));
        await asking;

        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.Confirm);
        await Assert.That(screen.ErrorMessage).IsEqualTo("The other app cancelled.");
        await Assert.That(session.Confirmation.Disposed).IsTrue();
    }

    [Test]
    public async Task Cancel_While_Waiting_Stops_Asking()
    {
        var session = new SecuritySession(LoginSecurity.NotConfirmed);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;
        var asking = screen.ConfirmFromOtherAppCommand.ExecuteAsync(null);

        await screen.StopWaitingCommand.ExecuteAsync(null);
        session.Confirmation.Emojis.SetException(new InvalidOperationException("cancelled"));
        await asking;

        await Assert.That(session.Confirmation.Disposed).IsTrue();
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.Confirm);
        await Assert.That(screen.ErrorMessage).IsNull();
    }

    [Test]
    public async Task Lost_Recovery_Key_Resets_Encryption_With_The_Password_And_Shows_The_New_Key()
    {
        var session = new SecuritySession(LoginSecurity.NotConfirmed);
        await using var chat = new ChatViewModel(session, _ => { });
        var screen = chat.SecurityScreen!;

        screen.ShowResetCommand.Execute(null);
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.Reset);
        await Assert.That(screen.ResetCommand.CanExecute(null)).IsFalse();
        screen.Password = "secret";
        await screen.ResetCommand.ExecuteAsync(null);

        await Assert.That(session.ResetWith).IsEqualTo("secret");
        await Assert.That(screen.Password).IsEqualTo("");
        await Assert.That(screen.Page).IsEqualTo(LoginSecurityPage.RecoveryKey);
        await Assert.That(screen.RecoveryKey).IsEqualTo("RESET KEY");
    }

    [Test]
    [Arguments(LoginSecurity.Confirmed, "Your encryption was reset in another app.")]
    [Arguments(LoginSecurity.EncryptionNotSetUp, "Encryption was set up for your account in another app.")]
    public async Task Change_From_Another_App_Covers_The_Chats_And_Says_What_Happened(LoginSecurity before, string notice)
    {
        // Setting up fails here, so the account is still without encryption when the other app sets it up.
        var session = new SecuritySession(before) { SetUpFailure = new InvalidOperationException("offline") };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.Apply(new LoginSecurityChanged(LoginSecurity.NotConfirmed));

        await Assert.That(chat.SecurityScreen!.Page).IsEqualTo(LoginSecurityPage.Confirm);
        await Assert.That(chat.SecurityScreen.Notice).IsEqualTo(notice);
    }

    [Test]
    public async Task Reset_After_Our_Own_Setup_Says_It_Was_Reset()
    {
        var session = new SecuritySession(LoginSecurity.EncryptionNotSetUp);
        await using var chat = new ChatViewModel(session, _ => { });
        chat.SecurityScreen!.ContinueCommand.Execute(null);

        chat.Apply(new LoginSecurityChanged(LoginSecurity.NotConfirmed));

        await Assert.That(chat.SecurityScreen!.Notice).IsEqualTo("Your encryption was reset in another app.");
    }

    [Test]
    public async Task Sign_Out_Removes_The_Login_And_Ends_The_Session()
    {
        var session = new SecuritySession(LoginSecurity.NotConfirmed);
        var ended = false;
        string? error = "not called";
        await using var chat = new ChatViewModel(session, e => { ended = true; error = e; });

        await chat.SecurityScreen!.SignOutCommand.ExecuteAsync(null);

        await Assert.That(session.SignedOut).IsTrue();
        await Assert.That(session.Disposed).IsTrue();
        await Assert.That(ended).IsTrue();
        await Assert.That(error).IsNull();
    }

    [Test]
    public async Task Sign_Out_From_The_Menu_Asks_First()
    {
        var session = new SecuritySession(LoginSecurity.Confirmed);
        var ended = false;
        await using var chat = new ChatViewModel(session, _ => ended = true);

        chat.AskToSignOutCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        await Assert.That(session.SignedOut).IsFalse();

        chat.AskToSignOutCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));
        await Assert.That(session.SignedOut).IsTrue();
        await Assert.That(ended).IsTrue();
    }

    private sealed class SecuritySession(LoginSecurity security) : IChatSession
    {
        public LoginSecurity Security { get; } = security;
        public int SetUpCount { get; private set; }
        public Exception? SetUpFailure { get; set; }
        public string? ConfirmedWith { get; private set; }
        public string? ResetWith { get; private set; }
        public bool SignedOut { get; private set; }
        public bool Disposed { get; private set; }

        public Task<string> SetUpEncryptionAsync()
        {
            SetUpCount++;
            return SetUpFailure != null ? Task.FromException<string>(SetUpFailure) : Task.FromResult("NEW KEY");
        }

        public Task ConfirmWithRecoveryKeyAsync(string recoveryKey)
        {
            if (recoveryKey != "RIGHT KEY")
                return Task.FromException(new ArgumentException("The recovery key does not belong to the account."));
            ConfirmedWith = recoveryKey;
            return Task.CompletedTask;
        }

        public Task<string> ResetEncryptionAsync(string password)
        {
            ResetWith = password;
            return Task.FromResult("RESET KEY");
        }

        public FakeEmojiConfirmation Confirmation { get; } = new();

        public Task<IEmojiConfirmation> ConfirmFromOtherAppAsync(CancellationToken cancellationToken)
            => Task.FromResult<IEmojiConfirmation>(Confirmation);

        public Task SignOutAsync()
        {
            SignedOut = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        public ChatUser CurrentUser { get; } = new("@me:example.org", "Me");
        public ChatPresence? CurrentUserPresence => null;
        public string ServerName => "example.org";
        public long? MaxUploadSize => null;
        public IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> SendTextAsync(string roomId, string text, string? replyToEventId, string? threadRootId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task EditMessageAsync(string roomId, string eventId, string text, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task DeleteMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task SendReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task RemoveReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<HistoryPage> LoadHistoryAsync(string roomId, string? beforeEventId, int limit, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<ChatMessage?> GetMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatReaction>?> GetReactionsAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<byte[]?> DownloadMediaAsync(string mxcUri, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DownloadMediaAsync(string mxcUri, Stream destination, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<byte[]?> DownloadThumbnailAsync(string mxcUri, int width, int height, bool crop, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task SetPresenceAsync(PresenceState state, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetStatusMessageAsync(string? statusMessage, CancellationToken cancellationToken) => Task.CompletedTask;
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
