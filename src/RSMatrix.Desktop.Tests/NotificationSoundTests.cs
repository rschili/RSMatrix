using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RoomNotificationMode = RSMatrix.Models.RoomNotificationMode;

namespace RSMatrix.Desktop.Tests;

public class NotificationSoundTests
{
    private static readonly TestRoom Lounge = new("!lounge:example.org", "Lounge");
    private static readonly TestRoom AliceChat = new("!alice:example.org", "Alice", IsDirect: true);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");

    private DateTimeOffset _now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private int _sounds;

    [Test]
    public async Task Bundled_Sounds_Open_By_Filename_And_Missing_Selections_Use_Default()
    {
        await Assert.That(SoundOption.Resolve("missing.wav", null).Label).IsEqualTo("Default");
        foreach (var sound in SoundOption.BuiltIn)
        {
            var selected = SoundOption.Resolve(sound.Id, null);
            await Assert.That(selected).IsEqualTo(sound);
            using var audio = selected.Open();
            await Assert.That(audio.Length).IsGreaterThan(0);
        }
    }

    [Test]
    public async Task By_Default_Direct_Chats_And_Mentions_Sound_Other_Room_Messages_Not()
    {
        await using var chat = CreateChat(new DesktopTestContext());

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
        await using var chat = CreateChat(new DesktopTestContext());

        chat.UpdateRoom(Lounge with { NotificationMode = RoomNotificationMode.AllMessages });
        Receive(chat, Lounge, "$1");
        await Assert.That(_sounds).IsEqualTo(1);

        chat.UpdateRoom(AliceChat with { NotificationMode = RoomNotificationMode.MentionsOnly });
        Receive(chat, AliceChat, "$2");
        await Assert.That(_sounds).IsEqualTo(1);
        Receive(chat, AliceChat, "$3", mentionsMe: true);
        await Assert.That(_sounds).IsEqualTo(2);

        chat.UpdateRoom(AliceChat with { NotificationMode = RoomNotificationMode.Mute });
        Receive(chat, AliceChat, "$4", mentionsMe: true);
        await Assert.That(_sounds).IsEqualTo(2);

        chat.UpdateRoom(AliceChat with { DefaultNotificationMode = RoomNotificationMode.MentionsOnly });
        Receive(chat, AliceChat, "$5");
        await Assert.That(_sounds).IsEqualTo(2);
    }

    [Test]
    public async Task Nothing_Sounds_For_The_Open_Room_While_The_Window_Has_Focus()
    {
        await using var chat = CreateChat(new DesktopTestContext());
        var alice = chat.Rooms.Single(r => r.RoomId == AliceChat.RoomId);
        chat.SelectedConversation = alice;

        Receive(chat, AliceChat, "$1");
        await Assert.That(_sounds).IsEqualTo(0);

        chat.SelectedConversation = alice.GetOrCreateThread("$1");
        Receive(chat, AliceChat, "$2", threadRootId: "$1");
        await Assert.That(_sounds).IsEqualTo(0);
        Receive(chat, AliceChat, "$3");
        await Assert.That(_sounds).IsEqualTo(1);

        chat.MainPane.IsWindowActive = false;
        Receive(chat, AliceChat, "$4", threadRootId: "$1");
        await Assert.That(_sounds).IsEqualTo(2);
    }

    [Test]
    public async Task OnlyTheConversationInTheFocusedPaneSuppressesSounds()
    {
        using var session = new DesktopTestContext();
        await using var chat = CreateChat(session);
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        var second = chat.NavigationState.Detach(chat.Rooms.Single(r => r.RoomId == AliceChat.RoomId));
        Receive(chat, AliceChat, "$1");
        await Assert.That(_sounds).IsEqualTo(1);

        chat.MainPane.IsWindowActive = false;
        second.IsWindowActive = true;
        Receive(chat, AliceChat, "$2");
        await Assert.That(_sounds).IsEqualTo(1);
        Receive(chat, Lounge, "$3", mentionsMe: true);
        await Assert.That(_sounds).IsEqualTo(2);
    }

    [Test]
    public async Task Bot_Messages_Sound_Only_When_The_Account_Says_So()
    {
        using var session = new DesktopTestContext();
        await using var chat = CreateChat(session);

        Receive(chat, AliceChat, "$1", kind: Models.MessageKind.Notice);
        await Assert.That(_sounds).IsEqualTo(0);

        session.SetPushRules(new { @override = new[] { new { rule_id = ".m.rule.suppress_notices", enabled = false } } });
        Receive(chat, AliceChat, "$2", kind: Models.MessageKind.Notice);
        await Assert.That(_sounds).IsEqualTo(1);
    }

    [Test]
    public async Task Nothing_Sounds_With_Notifications_Off()
    {
        using var session = new DesktopTestContext();
        await using var chat = CreateChat(session);

        session.SetPushRules(new { @override = new[] { new { rule_id = ".m.rule.master", enabled = true } } });
        Receive(chat, AliceChat, "$2");

        await Assert.That(_sounds).IsEqualTo(0);
    }

    [Test]
    public async Task A_Burst_Sounds_Once_A_Second()
    {
        var play = NotificationSound.OncePerSecond(() => _sounds++, () => _now);
        await using var first = CreateChat(new DesktopTestContext(), play);
        await using var second = CreateChat(new DesktopTestContext(), play);

        first.Receive(AliceChat, Message(first, AliceChat, "$1"));
        _now += TimeSpan.FromMilliseconds(900);
        second.Receive(AliceChat, Message(second, AliceChat, "$2"));
        _now += TimeSpan.FromMilliseconds(100);
        second.Receive(AliceChat, Message(second, AliceChat, "$3"));

        await Assert.That(_sounds).IsEqualTo(2);
    }

    [Test]
    public async Task Messages_Of_The_First_Sync_And_Own_Messages_Stay_Silent()
    {
        var chat = new ChatViewModel(new DesktopTestContext().Client, _ => { }, getNow: () => _now, onAlert: _ => _sounds++);
        await using var _ = chat;
        chat.Join(AliceChat);

        Receive(chat, AliceChat, "$1");
        chat.SetConnection(ConnectionState.Online);
        chat.Receive(AliceChat, chat.Message(AliceChat, "$2", chat.CurrentUser, "hi", _now));

        await Assert.That(_sounds).IsEqualTo(0);
    }

    [Test]
    public async Task Muted_Users_Stay_Silent_In_Sound_And_Window_Title()
    {
        using var session = new DesktopTestContext();
        await using var chat = CreateChat(session);
        chat.MainPane.IsWindowActive = false;

        session.SetPushRules(new { sender = new[] { new { rule_id = Alice.UserId } } });
        Receive(chat, AliceChat, "$1", mentionsMe: true);
        Receive(chat, Lounge, "$2", mentionsMe: true);

        await Assert.That(_sounds).IsEqualTo(0);

        session.Client.PushRules = Models.PushRules.Empty;
        Receive(chat, AliceChat, "$3");
        await Assert.That(_sounds).IsEqualTo(1);
    }

    [Test]
    public async Task Filtered_Messages_Stay_Silent_Unless_Filters_Are_Off()
    {
        await using var chat = CreateChat(new DesktopTestContext());
        chat.MainPane.IsWindowActive = false;
        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("🟩")] });

        Receive(chat, AliceChat, "$1", body: "Wordle 🟩🟩🟩");
        await Assert.That(_sounds).IsEqualTo(0);

        // A filter scoped to a different user doesn't silence Alice.
        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("🟩", "@bob:example.org")] });
        Receive(chat, AliceChat, "$2", body: "Wordle 🟩🟩🟩");
        await Assert.That(_sounds).IsEqualTo(1);

        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Off, Rules = [new("🟩")] });
        Receive(chat, AliceChat, "$3", body: "Wordle 🟩🟩🟩");
        await Assert.That(_sounds).IsEqualTo(2);
    }

    private ChatViewModel CreateChat(DesktopTestContext session, Action? play = null)
    {
        play ??= () => _sounds++;
        var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => _now, onAlert: _ => play());
        chat.Join(Lounge);
        chat.Join(AliceChat);
        chat.SetConnection(ConnectionState.Online);
        chat.SelectedConversation = null;
        return chat;
    }

    /// <summary>Each message comes a second after the previous one, so the limit of one sound a second stays out of the way.</summary>
    private void Receive(ChatViewModel chat, TestRoom room, string eventId, bool mentionsMe = false, string? threadRootId = null,
        Models.MessageKind kind = Models.MessageKind.Text, string body = "hi")
    {
        _now += TimeSpan.FromSeconds(1);
        chat.Receive(room, chat.Message(room, eventId, Alice, body, _now, kind, threadRootId: threadRootId, mentionsMe: mentionsMe));
    }

    private Models.Message Message(ChatViewModel chat, TestRoom room, string eventId, string body = "hi")
        => chat.Message(room, eventId, Alice, body, _now);
}
