using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class MembershipTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatRoomInfo Lounge = new("!lounge:example.org", "Lounge", IsEncrypted: false, IsDirect: false);
    private static readonly ChatRoomInfo Design = new("!design:example.org", "Design", IsEncrypted: false, IsDirect: false);
    private static readonly ChatRoomInfo AliceDirect = new("!alice-direct:example.org", "Alice", IsEncrypted: false, IsDirect: true);

    private static InviteReceived Invite(ChatRoomInfo room, bool isDirect = false)
        => new(room.RoomId, room.Name, Alice, Topic: null, isDirect, IsSpace: false);

    private static QuestionChoice Choice(ChatViewModel chat, string text) => chat.Question!.Choices.Single(c => c.Text == text);

    [Test]
    public async Task Invites_Are_Asked_One_After_Another_And_An_Accepted_Room_Opens_Once_Joined()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(Invite(Lounge));
        chat.Apply(Invite(Design, isDirect: true));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice invited you to Lounge");

        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice wants to chat with you");
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Decline"));
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Answers).IsEquivalentTo(["accept !lounge:example.org", "decline !design:example.org"]);

        chat.Apply(new RoomJoined(Lounge, null));
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task An_Invite_Accepted_Elsewhere_Goes_Away_And_Later_Answers_Nothing()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(Invite(Lounge));
        chat.Apply(Invite(Design));

        chat.Apply(new RoomJoined(Lounge, null));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice invited you to Design");
        await Assert.That(chat.SelectedConversation).IsNull();

        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Answers).IsEmpty();
    }

    [Test]
    public async Task A_Failed_Answer_Is_Reported()
    {
        await using var chat = new ChatViewModel(new MembershipSession { Fail = true }, _ => { });
        chat.Apply(Invite(Lounge));

        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));

        await Assert.That(chat.Issue).IsEqualTo("Joining Lounge failed: Gone.");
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

        chat.Apply(new RoomJoined(Lounge, null));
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

        chat.Apply(new RoomJoined(Lounge, null));
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task Skipped_Invites_Stay_In_ManageRooms_With_Badge_Until_Answered()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var spaceInvite = new InviteReceived("!team:example.org", "Team", Alice, "Join us", IsDirect: false, IsSpace: true);

        chat.Apply(Invite(Lounge));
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
        await Assert.That(session.Answers).Contains($"decline {Lounge.RoomId}");
        await Assert.That(manage.PendingInvites.Count).IsEqualTo(1);
        await Assert.That(chat.HasPendingInvites).IsTrue();

        // Accepting the space invite clears the badge and switches Manage rooms to Discover.
        await manage.PendingInvites[0].AcceptCommand.ExecuteAsync(null);
        await Assert.That(session.Answers).Contains("accept !team:example.org");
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

        chat.Apply(new RoomJoined(AliceDirect, null));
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
        chat.Apply(new RoomJoined(AliceDirect with { JoinedMemberCount = 1, InvitedMemberCount = 1 }, null));
        var room = chat.Rooms.Single();
        await Assert.That(room.DirectChatNote).IsEqualTo("Alice hasn't accepted your invite yet. They'll see your messages once they join.");

        chat.Apply(new RoomUpdated(AliceDirect with { JoinedMemberCount = 2 }));
        await Assert.That(room.DirectChatNote).IsNull();

        chat.Apply(new RoomUpdated(AliceDirect with { JoinedMemberCount = 1 }));
        await Assert.That(room.DirectChatNote).IsEqualTo("Nobody else is in this chat anymore. Your messages won't reach anyone.");

        chat.Apply(new RoomJoined(Lounge with { JoinedMemberCount = 1 }, null));
        await Assert.That(chat.Rooms.Single(r => r.RoomId == Lounge.RoomId).DirectChatNote).IsNull();
    }

    [Test]
    public async Task The_Room_Card_Shows_The_Address_Or_Else_The_Room_ID()
    {
        await using var chat = new ChatViewModel(new MembershipSession(), _ => { });
        chat.Apply(new RoomJoined(Lounge with { IsEncrypted = true, JoinedMemberCount = 3, InvitedMemberCount = 1 }, null));
        var room = chat.Rooms.Single();
        await Assert.That(room.Address).IsEqualTo(Lounge.RoomId);
        await Assert.That(room.CardDetailText).IsEqualTo("Encrypted · 3 members, 1 invited");

        chat.Apply(new RoomUpdated(Lounge with { Alias = "#lounge:example.org", Topic = "Coffee and chat" }));
        await Assert.That(room.Address).IsEqualTo("#lounge:example.org");
        await Assert.That(room.HasTopic).IsTrue();
        await Assert.That(room.CardDetailText).IsNull();
    }

    [Test]
    public async Task A_Room_Link_Opens_A_Joined_Room_And_Previews_Others()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(Lounge, null));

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
    public async Task Leaving_And_Inviting_Go_To_Their_Room()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(Lounge, null));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.Rooms.Single().AskToInviteCommand.Execute(null);
        chat.Question!.InputText = "@carol:example.org";
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Invite"));
        chat.Rooms.Single().AskToLeaveCommand.Execute(null);
        await Assert.That(chat.Question?.Title).IsEqualTo("Leave Lounge?");
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Leave"));

        await Assert.That(session.Answers).IsEquivalentTo(["invite !lounge:example.org @carol:example.org", "leave !lounge:example.org"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Inviting_Needs_Permission()
    {
        await using var chat = new ChatViewModel(new MembershipSession(), _ => { });
        chat.Apply(new RoomJoined(Lounge with { Permissions = ChatRoomPermissions.All with { Invite = false } }, null));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.Rooms.Single().AskToInviteCommand.Execute(null);

        await Assert.That(chat.Question).IsNull();
    }

    [Test]
    public async Task An_Upgraded_Room_Hides_The_Composer_And_Opens_The_New_Room_Once_Joined()
    {
        var session = new MembershipSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(Lounge with { IsUpgraded = true, Permissions = ChatRoomPermissions.All with { SendMessages = false } }, null));
        var old = chat.Rooms.Single();
        chat.SelectedConversation = old;
        await Assert.That(old.CanSendMessages).IsFalse();
        await Assert.That(old.IsReadOnly).IsFalse();

        await old.JoinReplacementRoomCommand.ExecuteAsync(null);
        await Assert.That(session.Answers).IsEquivalentTo(["join replacement !lounge:example.org"]);

        chat.Apply(new RoomLeft(Lounge.RoomId));
        chat.Apply(new RoomJoined(Design, null));
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Design.RoomId);
    }

    [Test]
    public async Task A_Failed_Join_Of_The_New_Room_Is_Reported_In_The_Old_Room()
    {
        await using var chat = new ChatViewModel(new MembershipSession { Fail = true }, _ => { });
        chat.Apply(new RoomJoined(Lounge with { IsUpgraded = true }, null));
        var old = chat.Rooms.Single();

        await old.JoinReplacementRoomCommand.ExecuteAsync(null);

        await Assert.That(old.Issue).IsEqualTo("Joining the new room failed: Gone.");
    }

    private sealed class MembershipSession : TestChatSession
    {
        public List<string> Answers { get; } = [];
        public bool Fail { get; init; }

        public override ChatRoomLink? ReadRoomLink(string link)
            => link.StartsWith("https://matrix.to/#/", StringComparison.Ordinal)
                ? new ChatRoomLink(link[20..], link.EndsWith("#lounge:example.org", StringComparison.Ordinal) ? Lounge.RoomId : null)
                : null;

        public override Task<ChatRoomPreview> GetRoomPreviewAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        {
            var isLounge = roomIdAliasOrLink.Contains("lounge", StringComparison.Ordinal);
            var room = isLounge ? Lounge : Design;
            return Task.FromResult(new ChatRoomPreview(room.RoomId, room.Name, Topic: null, AvatarUrl: null,
                CanonicalAlias: isLounge ? "#lounge:example.org" : "#design:example.org", MemberCount: 5,
                ChatJoinRule.Public, IsSpace: false, IsWorldReadable: false, IsEncrypted: false,
                IsJoined: false, IsKnocked: false, CanJoinRestricted: false));
        }

        public override async Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        {
            await Answer($"join {roomIdAliasOrLink}");
            return roomIdAliasOrLink.Contains("lounge", StringComparison.Ordinal) ? Lounge.RoomId : Design.RoomId;
        }

        public override async Task<string> JoinReplacementRoomAsync(string roomId, CancellationToken cancellationToken)
        {
            await Answer($"join replacement {roomId}");
            return Design.RoomId;
        }

        public override async Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken)
        {
            await Answer($"create {request.Name}");
            return Lounge.RoomId;
        }

        public override async Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken)
        {
            await Answer($"direct {userId}");
            return AliceDirect.RoomId;
        }

        public override Task LeaveRoomAsync(string roomId, CancellationToken cancellationToken) => Answer($"leave {roomId}");

        public override Task InviteAsync(string roomId, string userId, CancellationToken cancellationToken) => Answer($"invite {roomId} {userId}");

        public override Task AcceptInviteAsync(string roomId, CancellationToken cancellationToken) => Answer($"accept {roomId}");

        public override Task DeclineInviteAsync(string roomId, CancellationToken cancellationToken) => Answer($"decline {roomId}");

        private Task Answer(string answer)
        {
            if (Fail)
                return Task.FromException(new InvalidOperationException("Gone."));
            Answers.Add(answer);
            return Task.CompletedTask;
        }
    }
}
