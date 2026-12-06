using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class NotificationSoundTests
{
    private static readonly ChatRoomInfo Lounge = new("!lounge:example.org", "Lounge", IsEncrypted: false, IsDirect: false);
    private static readonly ChatRoomInfo AliceChat = new("!alice:example.org", "Alice", IsEncrypted: false, IsDirect: true);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");

    private DateTimeOffset _now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private int _sounds;

    [Test]
    public async Task By_Default_Direct_Chats_And_Mentions_Sound_Other_Room_Messages_Not()
    {
        await using var chat = CreateChat(new TestChatSession());

        Receive(chat, Lounge, "$1");
        await Assert.That(_sounds).IsEqualTo(0);
        Receive(chat, Lounge, "$2", mentionsMe: true);
        await Assert.That(_sounds).IsEqualTo(1);
        Receive(chat, AliceChat, "$3");
        await Assert.That(_sounds).IsEqualTo(2);
    }

    [Test]
    public async Task Room_Modes_Decide()
    {
        await using var chat = CreateChat(new TestChatSession());

        Receive(chat, Lounge with { NotificationMode = ChatNotificationMode.AllMessages }, "$1");
        await Assert.That(_sounds).IsEqualTo(1);

        var mentionsOnly = AliceChat with { NotificationMode = ChatNotificationMode.MentionsOnly };
        Receive(chat, mentionsOnly, "$2");
        await Assert.That(_sounds).IsEqualTo(1);
        Receive(chat, mentionsOnly, "$3", mentionsMe: true);
        await Assert.That(_sounds).IsEqualTo(2);

        Receive(chat, AliceChat with { NotificationMode = ChatNotificationMode.Mute }, "$4", mentionsMe: true);
        await Assert.That(_sounds).IsEqualTo(2);

        Receive(chat, AliceChat with { DefaultNotificationMode = ChatNotificationMode.MentionsOnly }, "$5");
        await Assert.That(_sounds).IsEqualTo(2);
    }

    [Test]
    public async Task Nothing_Sounds_For_The_Open_Room_While_The_Window_Has_Focus()
    {
        await using var chat = CreateChat(new TestChatSession());
        var alice = chat.Rooms.Single(r => r.RoomId == AliceChat.RoomId);
        chat.SelectedConversation = alice;

        Receive(chat, AliceChat, "$1");
        await Assert.That(_sounds).IsEqualTo(0);

        chat.SelectedConversation = alice.GetOrCreateThread("$1");
        Receive(chat, AliceChat, "$2", threadRootId: "$1");
        await Assert.That(_sounds).IsEqualTo(0);
        Receive(chat, AliceChat, "$3");
        await Assert.That(_sounds).IsEqualTo(1);

        chat.IsWindowActive = false;
        Receive(chat, AliceChat, "$4", threadRootId: "$1");
        await Assert.That(_sounds).IsEqualTo(2);
    }

    [Test]
    public async Task Bot_Messages_Sound_Only_When_The_Account_Says_So()
    {
        var session = new TestChatSession();
        await using var chat = CreateChat(session);

        Receive(chat, AliceChat, "$1", kind: ChatMessageKind.Notice);
        await Assert.That(_sounds).IsEqualTo(0);

        session.NotificationSettings = session.NotificationSettings with { BotMessagesNotify = true };
        Receive(chat, AliceChat, "$2", kind: ChatMessageKind.Notice);
        await Assert.That(_sounds).IsEqualTo(1);
    }

    [Test]
    public async Task Nothing_Sounds_With_Notifications_Or_The_Sound_Off()
    {
        var session = new TestChatSession();
        await using var chat = CreateChat(session);

        chat.PlaySound = false;
        Receive(chat, AliceChat, "$1");
        chat.PlaySound = true;
        session.NotificationSettings = session.NotificationSettings with { Enabled = false };
        Receive(chat, AliceChat, "$2");

        await Assert.That(_sounds).IsEqualTo(0);
    }

    [Test]
    public async Task A_Burst_Sounds_Once_A_Second()
    {
        await using var chat = CreateChat(new TestChatSession());

        chat.Apply(new MessageReceived(AliceChat, Message(AliceChat, "$1")));
        _now += TimeSpan.FromMilliseconds(900);
        chat.Apply(new MessageReceived(AliceChat, Message(AliceChat, "$2")));
        _now += TimeSpan.FromMilliseconds(100);
        chat.Apply(new MessageReceived(AliceChat, Message(AliceChat, "$3")));

        await Assert.That(_sounds).IsEqualTo(2);
    }

    [Test]
    public async Task Messages_Of_The_First_Sync_And_Own_Messages_Stay_Silent()
    {
        var chat = new ChatViewModel(new TestChatSession(), _ => { }, getNow: () => _now, playNotificationSound: () => _sounds++);
        await using var _ = chat;
        chat.Apply(new RoomJoined(AliceChat, null));

        Receive(chat, AliceChat, "$1");
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        chat.Apply(new MessageReceived(AliceChat, Message(AliceChat, "$2") with { Sender = chat.CurrentUser }));

        await Assert.That(_sounds).IsEqualTo(0);
    }

    [Test]
    public async Task Muted_Users_Stay_Silent_In_Sound_And_Window_Title()
    {
        var session = new MutedUserSession([Alice]);
        await using var chat = CreateChat(session);
        chat.IsWindowActive = false;

        Receive(chat, AliceChat, "$1", mentionsMe: true);
        Receive(chat, Lounge with { NotificationMode = ChatNotificationMode.AllMessages }, "$2", mentionsMe: true);

        await Assert.That(_sounds).IsEqualTo(0);
        await Assert.That(chat.HasMessagesWhileAway).IsFalse();

        session.Muted = [];
        Receive(chat, AliceChat, "$3");
        await Assert.That(_sounds).IsEqualTo(1);
        await Assert.That(chat.HasMessagesWhileAway).IsTrue();
    }

    [Test]
    public async Task Filtered_Messages_Stay_Silent_Unless_Filters_Are_Off()
    {
        await using var chat = CreateChat(new TestChatSession());
        chat.IsWindowActive = false;
        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("🟩")] });

        Receive(chat, AliceChat, "$1", body: "Wordle 🟩🟩🟩");
        await Assert.That(_sounds).IsEqualTo(0);
        await Assert.That(chat.HasMessagesWhileAway).IsFalse();

        // A filter scoped to a different user doesn't silence Alice.
        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("🟩", "@bob:example.org")] });
        Receive(chat, AliceChat, "$2", body: "Wordle 🟩🟩🟩");
        await Assert.That(_sounds).IsEqualTo(1);
        await Assert.That(chat.HasMessagesWhileAway).IsTrue();

        chat.IsWindowActive = true;
        chat.IsWindowActive = false;
        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Off, Rules = [new("🟩")] });
        Receive(chat, AliceChat, "$3", body: "Wordle 🟩🟩🟩");
        await Assert.That(_sounds).IsEqualTo(2);
        await Assert.That(chat.HasMessagesWhileAway).IsTrue();
    }

    private sealed class MutedUserSession(List<ChatUser> muted) : TestChatSession
    {
        public List<ChatUser> Muted { get; set; } = muted;
        public override IReadOnlyList<ChatUser> MutedUsers => Muted;
    }

    private ChatViewModel CreateChat(TestChatSession session)
    {
        var chat = new ChatViewModel(session, _ => { }, getNow: () => _now, playNotificationSound: () => _sounds++);
        chat.Apply(new RoomJoined(Lounge, null));
        chat.Apply(new RoomJoined(AliceChat, null));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        chat.SelectedConversation = null;
        return chat;
    }

    /// <summary>Each message comes a second after the previous one, so the limit of one sound a second stays out of the way.</summary>
    private void Receive(ChatViewModel chat, ChatRoomInfo room, string eventId, bool mentionsMe = false, string? threadRootId = null,
        ChatMessageKind kind = ChatMessageKind.Text, string body = "hi")
    {
        _now += TimeSpan.FromSeconds(1);
        chat.Apply(new MessageReceived(room, Message(room, eventId, body) with
        {
            MentionsCurrentUser = mentionsMe,
            ThreadRootId = threadRootId,
            Kind = kind,
        }));
    }

    private ChatMessage Message(ChatRoomInfo room, string eventId, string body = "hi")
        => new(room.RoomId, eventId, Alice, _now, ChatMessageKind.Text, body, PlainTextParser.Parse(body), IsEncrypted: false);
}
