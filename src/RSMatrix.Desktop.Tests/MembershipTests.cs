using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using JoinRule = RSMatrix.Models.JoinRule;

namespace RSMatrix.Desktop.Tests;

public class MembershipTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly TestRoom Lounge = new("!lounge:example.org", "Lounge");
    private static readonly TestRoom Design = new("!design:example.org", "Design");
    private static readonly TestRoom AliceDirect = new("!alice-direct:example.org", "Alice", IsDirect: true);

    private static InviteReceived Invite(TestChatSession session, TestRoom room, bool isDirect = false, bool isSpace = false)
    {
        var model = session.Context.Room(room.RoomId);
        return new(new Models.RoomInvite(session.Context.Client, model.RoomId, TestRoomExtensions.ToRoomUser(model, Alice),
            room.Name, room.Topic, null, null, isDirect, isEncrypted: false, isSpace));
    }

    private static QuestionChoice Choice(ChatViewModel chat, string text) => chat.Question!.Choices.Single(c => c.Text == text);

    [Test]
    public async Task Invites_Are_Asked_One_After_Another_And_An_Accepted_Room_Opens_Once_Joined()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(Invite(session, Lounge));
        chat.Apply(Invite(session, Design, isDirect: true));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice invited you to Lounge");

        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice wants to chat with you");
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Decline"));
        await Assert.That(chat.Question).IsNull();
        await Assert.That(chat.HasPendingInvites).IsFalse();

        chat.Join(Lounge);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task An_Invite_Accepted_Elsewhere_Goes_Away_And_Later_Answers_Nothing()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(Invite(session, Lounge));
        chat.Apply(Invite(session, Design));

        chat.Join(Lounge);
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice invited you to Design");
        await Assert.That(chat.SelectedConversation).IsNull();

        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Context.Requests).IsEmpty();
    }

    [Test]
    public async Task Joining_By_Address_In_ManageRooms_Previews_And_Opens_The_Room()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });

        chat.OpenManageRooms(ManageRoomsPage.JoinRooms);
        var manage = chat.ManageRooms!;
        manage.AddressInput = " #lounge:example.org ";
        manage.PreviewAddressCommand.Execute(null);
        await Assert.That(chat.RoomPreview).IsNotNull();
        await chat.RoomPreview!.LoadAsync();
        await chat.RoomPreview.JoinCommand.ExecuteAsync(null);
        await Assert.That(session.Answers).IsEquivalentTo(["join #lounge:example.org"]);

        chat.Join(Lounge);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task Creating_From_ManageRooms_Asks_For_A_Name_And_Opens_The_Room()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });

        chat.OpenManageRoomsCommand.Execute(null);
        chat.ManageRooms!.CreateRoomCommand.Execute(null);
        var dialog = chat.CreateRoom!;
        dialog.Name = " Lounge ";
        await dialog.CreateCommand.ExecuteAsync(null);
        await Assert.That(chat.CreateRoom).IsNull();
        await Assert.That(session.Answers).IsEquivalentTo(["create Lounge"]);

        chat.Join(Lounge);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task Skipped_Invites_Stay_In_ManageRooms_With_Badge_Until_Answered()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var spaceInvite = Invite(session, new TestRoom("!team:example.org", "Team"), isSpace: true);

        chat.Apply(Invite(session, Lounge));
        chat.Apply(spaceInvite);
        await Assert.That(chat.HasPendingInvites).IsTrue();
        await Assert.That(chat.PendingInviteCount).IsEqualTo(2);

        // Skipping both popups keeps them pending and keeps the space-bar dot active.
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Later"));
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Later"));
        await Assert.That(chat.Question).IsNull();
        await Assert.That(chat.HasPendingInvites).IsTrue();

        chat.OpenManageRooms(ManageRoomsPage.Invites);
        var manage = chat.ManageRooms!;
        await Assert.That(manage.PendingInvites.Count).IsEqualTo(2);

        // Declining the room invite removes it from the list.
        await manage.PendingInvites[0].DeclineCommand.ExecuteAsync(null);
        await Assert.That(manage.PendingInvites.Count).IsEqualTo(1);
        await Assert.That(chat.HasPendingInvites).IsTrue();

        // Accepting the space invite clears the badge and switches Manage rooms to Discover.
        await manage.PendingInvites[0].AcceptCommand.ExecuteAsync(null);
        await Assert.That(chat.HasPendingInvites).IsFalse();
        await Assert.That(manage.SelectedPageIndex).IsEqualTo((int)ManageRoomsPage.JoinRooms);
    }

    [Test]
    public async Task A_New_Direct_Message_Asks_For_The_Matrix_ID_And_Opens_The_Chat()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });

        chat.AskToOpenDirectChatCommand.Execute(null);
        chat.Question!.InputText = " @alice:example.org ";
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Start chat"));
        await Assert.That(session.Answers).IsEquivalentTo(["direct @alice:example.org"]);

        chat.Join(AliceDirect);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(AliceDirect.RoomId);
    }

    [Test]
    public async Task A_Direct_Chat_With_Oneself_Is_Refused()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });

        chat.AskToOpenDirectChatCommand.Execute(null);
        chat.Question!.InputText = chat.CurrentUser.UserId;
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Start chat"));

        await Assert.That(session.Answers).IsEmpty();
        await Assert.That(chat.Issue).IsEqualTo("You can't start a direct chat with yourself.");
    }

    [Test]
    public async Task A_Direct_Chat_Tells_While_Nobody_Else_Is_In_It()
    {
        await using var chat = new ChatViewModel(new MembershipSession(), _ => { });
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
        await using var chat = new ChatViewModel(new MembershipSession(), _ => { });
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
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(Lounge with { Alias = "#lounge:example.org" });

        await Assert.That(chat.OpenRoomLink("https://example.org")).IsFalse();
        await Assert.That(chat.OpenRoomLink("https://matrix.to/#/#lounge:example.org")).IsTrue();
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
        await Assert.That(chat.RoomPreview).IsNull();

        await Assert.That(chat.OpenRoomLink("https://matrix.to/#/#design:example.org")).IsTrue();
        await Assert.That(chat.RoomPreview).IsNotNull();
        await chat.RoomPreview!.LoadAsync();
        await chat.RoomPreview.JoinCommand.ExecuteAsync(null);
        await Assert.That(session.Answers).IsEquivalentTo(["join https://matrix.to/#/#design:example.org"]);
    }

    [Test]
    public async Task Inviting_Needs_Permission()
    {
        await using var chat = new ChatViewModel(new MembershipSession(), _ => { });
        chat.Join(Lounge with { CanInvite = false });
        chat.SelectedConversation = chat.Rooms.Single();

        chat.Rooms.Single().AskToInviteCommand.Execute(null);

        await Assert.That(chat.Question).IsNull();
    }

    [Test]
    public async Task An_Upgraded_Room_Hides_The_Composer_And_ReadOnly_Notice()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        chat.Join(Lounge with { IsUpgraded = true, RestrictedEvents = ["m.room.message"] });
        var old = chat.Rooms.Single();
        chat.SelectedConversation = old;
        await Assert.That(old.CanSendMessages).IsFalse();
        await Assert.That(old.IsReadOnly).IsFalse();
    }

    private sealed class MembershipSession : TestChatSession
    {
        public List<string> Answers { get; } = [];

        public override Task<ChatRoomPreview> GetRoomPreviewAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        {
            var isLounge = roomIdAliasOrLink.Contains("lounge", StringComparison.Ordinal);
            var room = isLounge ? Lounge : Design;
            return Task.FromResult(new ChatRoomPreview(room.RoomId, room.Name, Topic: null, AvatarUrl: null,
                CanonicalAlias: isLounge ? "#lounge:example.org" : "#design:example.org", MemberCount: 5,
                JoinRule.Public, IsSpace: false, IsWorldReadable: false, IsEncrypted: false,
                IsJoined: false, IsKnocked: false, CanJoinRestricted: false));
        }

        public override Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        {
            Answers.Add($"join {roomIdAliasOrLink}");
            return Task.FromResult(roomIdAliasOrLink.Contains("lounge", StringComparison.Ordinal) ? Lounge.RoomId : Design.RoomId);
        }

        public override Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken)
        {
            Answers.Add($"create {request.Name}");
            return Task.FromResult(Lounge.RoomId);
        }

        public override Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken)
        {
            Answers.Add($"direct {userId}");
            return Task.FromResult(AliceDirect.RoomId);
        }
    }
}
