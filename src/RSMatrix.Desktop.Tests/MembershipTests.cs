using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class MembershipTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly TestRoom Lounge = new("!lounge:example.org", "Lounge");
    private static readonly TestRoom Design = new("!design:example.org", "Design");
    private static readonly TestRoom AliceDirect = new("!alice-direct:example.org", "Alice", IsDirect: true);

    private static Models.Request Invite(DesktopTestContext session, TestRoom room, bool isDirect = false, bool isSpace = false)
    {
        var model = session.Context.Room(room.RoomId);
        return new Models.RoomInvite(session.Context.Client, model.RoomId, TestRoomExtensions.ToRoomUser(model, Alice),
            room.Name, room.Topic, room.AvatarUrl, null, isDirect, isEncrypted: false, isSpace);
    }

    private static QuestionChoice Choice(ChatViewModel chat, string text) => chat.Question!.Choices.Single(c => c.Text == text);

    [Test]
    public async Task Invites_Are_Asked_One_After_Another_And_An_Accepted_Room_Opens_Once_Joined()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Apply(Invite(session, Lounge));
        chat.Apply(Invite(session, Design, isDirect: true));
        await Assert.That(chat.Question?.PendingRoom?.Name).IsEqualTo(Lounge.Name);

        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice wants to chat with you");
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Decline"));
        await Assert.That(chat.Question).IsNull();
        await Assert.That(chat.HasPendingInvites).IsFalse();

        chat.Join(Lounge);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task An_Invite_Accepted_Elsewhere_Goes_Away_And_Later_Answers_Nothing()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Apply(Invite(session, Lounge));
        chat.Apply(Invite(session, Design));

        chat.Join(Lounge);
        await Assert.That(chat.Question?.PendingRoom?.Name).IsEqualTo(Design.Name);
        await Assert.That(chat.SelectedConversation).IsNull();

        await chat.Question!.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Context.Requests).IsEmpty();
    }

    [Test]
    public async Task Joining_By_Address_Previews_And_Opens_The_Room()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });

        chat.OpenJoinRoomsCommand.Execute(null);
        var join = chat.JoinRooms!;
        session.RespondOnce("/room_summary/#lounge:example.org", new { room_id = Lounge.RoomId, name = Lounge.Name, join_rule = "public" });
        session.RespondOnce("/join/#lounge:example.org", new { room_id = Lounge.RoomId });
        join.AddressInput = " #lounge:example.org ";
        join.PreviewAddressCommand.Execute(null);
        var preview = chat.RoomPreview!;
        await Assert.That(preview.CanJoin).IsTrue();
        Lounge.Apply(chat);
        await preview.JoinCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(chat.JoinRooms).IsNull();
        await Assert.That(chat.SelectedConversation).IsNull();

        chat.Join(Lounge);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task Skipped_Invites_Stay_In_Pending_With_Badge_Until_Answered()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var team = new TestRoom("!team:example.org", "Team") { Topic = "Our projects", AvatarUrl = "mxc://example.org/team" };
        var spaceInvite = Invite(session, team, isSpace: true);

        chat.Apply(Invite(session, Lounge));
        chat.Apply(spaceInvite);
        await Assert.That(chat.HasPendingInvites).IsTrue();
        await Assert.That(chat.PendingInviteCount).IsEqualTo(2);

        // Skipping both popups keeps them pending and keeps the invitation badge on the avatar.
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Later"));
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Later"));
        await Assert.That(chat.Question).IsNull();
        await Assert.That(chat.HasPendingInvites).IsTrue();

        var invites = chat.SidebarEntries.Select(e => e.Item).OfType<PendingRoomViewModel>().ToList();
        await Assert.That(invites.Count).IsEqualTo(2);

        invites[1].OpenCommand.Execute(null);
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice invited you to a space");
        var details = chat.Question!.PendingRoom!;
        await Assert.That(details.Topic).IsEqualTo(team.Topic);
        await Assert.That(details.AvatarUrl).IsEqualTo(team.AvatarUrl);
        await Assert.That(details.Address).IsEqualTo(team.RoomId);
        await Assert.That(details.InviterId).IsEqualTo(Alice.UserId);
        await chat.Question.AnswerCommand.ExecuteAsync(Choice(chat, "Later"));
        await Assert.That(session.Context.Requests).IsEmpty();

        invites[0].OpenCommand.Execute(null);
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Decline"));
        await Assert.That(chat.PendingInviteCount).IsEqualTo(1);
        await Assert.That(chat.HasPendingInvites).IsTrue();

        invites[1].OpenCommand.Execute(null);
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));
        await Assert.That(chat.HasPendingInvites).IsFalse();
        await Assert.That(chat.SidebarEntries.Any(e => e.Item == chat.PendingGroup)).IsFalse();
        chat.AskToOpenDirectChatCommand.Execute(null);
        var question = chat.Question!;
        chat.ApplySpaces([chat.Space("!team:example.org", "Team", [])]);
        await Assert.That(chat.Question).IsSameReferenceAs(question);
        await Assert.That(chat.JoinRooms).IsNull();
        await question.AnswerCommand.ExecuteAsync(question.Choices[0]);
        await Assert.That(chat.JoinRooms).IsNotNull();
    }

    [Test]
    public async Task A_New_Direct_Message_Asks_For_The_Matrix_ID_And_Opens_The_Chat()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });

        chat.AskToOpenDirectChatCommand.Execute(null);
        chat.Question!.InputText = " @alice:example.org ";
        session.RespondOnce("/createRoom", new { room_id = AliceDirect.RoomId });
        AliceDirect.Apply(chat);
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Start chat")).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(chat.SelectedConversation).IsNull();

        chat.Join(AliceDirect);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(AliceDirect.RoomId);
    }

    [Test]
    public async Task A_Direct_Chat_With_Oneself_Is_Refused()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });

        chat.AskToOpenDirectChatCommand.Execute(null);
        chat.Question!.InputText = chat.CurrentUser.UserId;
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Start chat"));

        await Assert.That(session.Context.Requests).IsEmpty();
        await Assert.That(chat.MainPane.Issue).IsEqualTo("You can't start a direct chat with yourself.");
    }

    [Test]
    public async Task A_Direct_Chat_Tells_While_Nobody_Else_Is_In_It()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(AliceDirect with { JoinedMemberCount = 1, InvitedMemberCount = 1 });
        var room = chat.Rooms.Single();
        await Assert.That(room.DirectChatNote).IsEqualTo("Alice hasn't accepted your invite yet. They'll see your messages once they join.");

        chat.UpdateRoom(AliceDirect with { JoinedMemberCount = 2 });
        await Assert.That(room.DirectChatNote).IsNull();

        chat.UpdateRoom(AliceDirect with { JoinedMemberCount = 1 });
        await Assert.That(room.DirectChatNote).IsEqualTo("Nobody else is in this chat anymore. Your messages won't reach anyone.");

        chat.Join(Lounge with { JoinedMemberCount = 1 });
        await Assert.That(chat.Rooms.Single(r => r.RoomId == Lounge.RoomId).DirectChatNote).IsNull();
    }

    [Test]
    public async Task The_Room_Card_Shows_The_Address_Or_Else_The_Room_ID()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Lounge with { IsEncrypted = true, JoinedMemberCount = 3, InvitedMemberCount = 1 });
        var room = chat.Rooms.Single();
        await Assert.That(room.Address).IsEqualTo(Lounge.RoomId);
        await Assert.That(room.CardDetailText).IsEqualTo("Encrypted · 3 members, 1 invited");

        chat.UpdateRoom(Lounge with { Alias = "#lounge:example.org", Topic = "Coffee and chat" });
        await Assert.That(room.Address).IsEqualTo("#lounge:example.org");
        await Assert.That(room.HasTopic).IsTrue();
        await Assert.That(room.CardDetailText).IsNull();
    }

    [Test]
    public async Task A_Room_Link_Opens_A_Joined_Room_And_Previews_Others()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Lounge with { Alias = "#lounge:example.org" });

        await Assert.That(chat.OpenRoomLink("https://example.org")).IsFalse();
        await Assert.That(chat.OpenRoomLink("https://matrix.to/#/#lounge:example.org")).IsTrue();
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
        await Assert.That(chat.RoomPreview).IsNull();

        session.RespondOnce("/room_summary/#design:example.org", new { room_id = Design.RoomId, name = Design.Name, join_rule = "public" });
        await Assert.That(chat.OpenRoomLink("https://matrix.to/#/#design:example.org?via=remote.example")).IsTrue();
        await Assert.That(chat.RoomPreview?.DisplayName).IsEqualTo(Design.Name);
        await Assert.That(session.Context.Requests.Last().Path).EndsWith("?via=remote.example");
    }

    [Test]
    public async Task Inviting_Needs_Permission()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Lounge with { CanInvite = false });
        chat.SelectedConversation = chat.Rooms.Single();

        chat.Rooms.Single().AskToInviteCommand.Execute(null);

        await Assert.That(chat.Question).IsNull();
    }

    [Test]
    public async Task An_Upgraded_Room_Hides_The_Composer_And_ReadOnly_Notice()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Lounge with { IsUpgraded = true, RestrictedEvents = ["m.room.message"] });
        var old = chat.Rooms.Single();
        chat.SelectedConversation = old;
        await Assert.That(old.CanSendMessages).IsFalse();
        await Assert.That(old.IsReadOnly).IsFalse();
    }
}
