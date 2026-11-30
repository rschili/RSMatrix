using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Sample;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class ModerationTests
{
    private static readonly ChatRoomInfo General = new("!general:sample.local", "General", IsEncrypted: false, IsDirect: false);
    private static readonly ChatRoomInfo AliceDirect = new("!alice:sample.local", "Alice", IsEncrypted: true, IsDirect: true);

    private static async Task<ChatViewModel> OpenMemberListAsync(ChatRoomInfo room, SampleChatSession? session = null)
    {
        var chat = new ChatViewModel(session ?? new SampleChatSession(), _ => { });
        chat.Apply(new RoomJoined(room, null));
        chat.SelectedConversation = chat.Rooms.Single();
        chat.ToggleMemberListCommand.Execute(null);
        await WaitUntil(() => chat.Members.Count > 0);
        return chat;
    }

    private static MemberViewModel Member(ChatViewModel chat, string name) => chat.Members.Single(m => m.User.DisplayName == name);

    private static QuestionChoice Choice(ChatViewModel chat, string text) => chat.Question!.Choices.Single(c => c.Text == text);

    [Test]
    public async Task The_Member_Menu_Offers_Only_What_The_User_May_Do()
    {
        await using var chat = await OpenMemberListAsync(General);

        await Assert.That((Member(chat, "Dave").CanIgnore, Member(chat, "Dave").CanKick, Member(chat, "Dave").CanBan)).IsEqualTo((true, true, true));
        await Assert.That((Member(chat, "Alice").CanKick, Member(chat, "Alice").CanBan)).IsEqualTo((false, false));
        await Assert.That(Member(chat, "Rob").HasMenu).IsFalse();
        await Assert.That(Member(chat, "Frank").KickText).IsEqualTo("Cancel invite…");
    }

    [Test]
    public async Task Direct_Chats_Offer_No_Removing()
    {
        await using var chat = await OpenMemberListAsync(AliceDirect);

        await Assert.That(Member(chat, "Alice").CanIgnore).IsTrue();
        await Assert.That(Member(chat, "Alice").CanKick).IsFalse();
    }

    [Test]
    public async Task Banning_Asks_For_A_Reason_And_Room_Settings_Lists_The_Ban()
    {
        await using var chat = await OpenMemberListAsync(General);

        Member(chat, "Dave").AskToBanCommand.Execute(null);
        await Assert.That(chat.Question!.Title).IsEqualTo("Ban Dave from General?");
        chat.Question.InputText = " Spam links ";
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Ban"));

        ((RoomViewModel)chat.SelectedConversation!).OpenRoomSettingsCommand.Execute(null);
        var settings = chat.RoomSettings!;
        await WaitUntil(() => !settings.IsLoading);
        await Assert.That(settings.Banned.Select(b => $"{b.User.DisplayName}, {b.Detail}"))
            .IsEquivalentTo(["Dave, Banned by Rob: Spam links", "Mallory, Banned by Alice: Spam links"]);
        await Assert.That(settings.Invited.Select(i => i.User.DisplayName)).IsEquivalentTo(["Frank"]);
    }

    [Test]
    public async Task Unbanning_And_Canceling_An_Invite_Ask_First_And_Take_The_Row_Away()
    {
        await using var chat = await OpenMemberListAsync(General);
        chat.OpenRoomSettings((RoomViewModel)chat.SelectedConversation!);
        var settings = chat.RoomSettings!;
        await WaitUntil(() => !settings.IsLoading);

        settings.Banned.Single().ActCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Cancel"));
        await Assert.That(settings.Banned.Count).IsEqualTo(1);
        settings.Banned.Single().ActCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Unban"));
        settings.Invited.Single().ActCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Cancel invite"));

        await Assert.That(settings.Banned).IsEmpty();
        await Assert.That(settings.Invited).IsEmpty();
        await Assert.That(settings.HasNoBanned).IsTrue();
    }

    [Test]
    public async Task Ignoring_Asks_First_And_Account_Settings_Can_Undo_It()
    {
        var session = new SampleChatSession();
        await using var chat = await OpenMemberListAsync(General, session);

        Member(chat, "Erin").ToggleIgnoreCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Ignore"));
        await WaitUntil(() => Member(chat, "Erin").IsIgnored);
        await Assert.That(Member(chat, "Erin").IgnoreText).IsEqualTo("Stop ignoring");

        chat.OpenAccountSettingsCommand.Execute(null);
        var settings = chat.AccountSettings!;
        await Assert.That(settings.IgnoredUsers.Select(u => u.User.DisplayName)).IsEquivalentTo(["Best Deals", "Erin"]);
        settings.IgnoredUsers.Single(u => u.User.DisplayName == "Erin").ActCommand.Execute(null);
        await WaitUntil(() => settings.IgnoredUsers.Count == 1);

        await Assert.That(session.IgnoredUsers.Select(u => u.UserId)).IsEquivalentTo(["@deals:spam.example"]);
        await WaitUntil(() => !Member(chat, "Erin").IsIgnored);
        await Assert.That(Member(chat, "Erin").IsIgnored).IsFalse();
    }

    [Test]
    public async Task Being_Removed_Takes_The_Room_Away_And_Says_Who_Did_It()
    {
        var session = new SampleChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));
        chat.OpenRoomSettings(chat.Rooms.Single());

        chat.Apply(new RoomLeft(General.RoomId, new ChatRemoval(new ChatUser("@alice:sample.local", "Alice"), "Off topic", IsBanned: true)));

        await Assert.That(chat.Rooms).IsEmpty();
        await Assert.That(chat.RoomSettings).IsNull();
        await Assert.That(chat.Issue).IsEqualTo("Alice banned you from General: Off topic");
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }
}
