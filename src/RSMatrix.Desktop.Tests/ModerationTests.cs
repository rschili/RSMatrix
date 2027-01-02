using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using System.Collections.Immutable;

namespace RSMatrix.Desktop.Tests;

public class ModerationTests
{
    private static readonly ChatUser Me = new("@me:example.org", "Me");
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Erin = new("@erin:example.org", "Erin");
    private static readonly TestRoom General = new("!general:example.org", "General")
    {
        Members = [Me, Alice, new("@dave:example.org", "Dave"), Erin],
        InvitedMembers = [new("@frank:example.org", "Frank")],
        PowerLevels = new() { Users = ImmutableDictionary<Models.MatrixId, long>.Empty.Add(Me.MatrixId, 100).Add(Alice.MatrixId, 100) },
    };
    private static readonly TestRoom AliceDirect = new("!alice:example.org", "Alice", IsEncrypted: true, IsDirect: true) { Members = [Alice] };
    private static readonly TestRoom DaveDirect = new("!dave:example.org", "Dave", IsDirect: true);

    private static async Task<ChatViewModel> OpenMemberListAsync(TestRoom room, DesktopTestContext? session = null)
    {
        var chat = new ChatViewModel((session ?? new DesktopTestContext()).Client, _ => { });
        chat.Join(room);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.MainPane.ToggleMemberListCommand.Execute(null);
        await Wait.UntilAsync(() => chat.MainPane.Members.Count > 0);
        return chat;
    }

    private static MemberViewModel Member(ChatViewModel chat, string name) => chat.MainPane.Members.Single(m => m.User.DisplayName == name);

    private static QuestionChoice Choice(ChatViewModel chat, string text) => chat.Question!.Choices.Single(c => c.Text == text);

    [Test]
    public async Task The_Member_Menu_Offers_Only_What_The_User_May_Do()
    {
        await using var chat = await OpenMemberListAsync(General);

        await Assert.That((Member(chat, "Dave").CanIgnore, Member(chat, "Dave").CanKick, Member(chat, "Dave").CanBan)).IsEqualTo((true, true, true));
        await Assert.That((Member(chat, "Alice").CanKick, Member(chat, "Alice").CanBan)).IsEqualTo((false, false));
        await Assert.That(Member(chat, "Me").CanIgnore).IsFalse();
        await Assert.That(Member(chat, "Frank").KickText).IsEqualTo("Cancel invite…");
        await Assert.That(Member(chat, "Dave").CanMessage).IsTrue();
    }

    [Test]
    public async Task Member_Colors_Apply_Only_On_Confirmation_And_Can_Be_Reset()
    {
        await using var chat = await OpenMemberListAsync(General);
        var member = Member(chat, "Me");
        member.SetColorCommand.Execute(null);
        chat.UserColorDialog!.Close();
        await Assert.That(member.HasCustomColor).IsFalse();

        member.SetColorCommand.Execute(null);
        chat.UserColorDialog!.ApplyCommand.Execute(null);
        await Assert.That(chat.UserColorDialog).IsNull();
        await Assert.That(member.HasCustomColor).IsTrue();
        await Assert.That(Member(chat, "Dave").HasCustomColor).IsFalse();

        member.ResetColorCommand.Execute(null);
        await Assert.That(member.HasCustomColor).IsFalse();
        await Assert.That(chat.UserColors.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Direct_Room_Colors_Follow_And_Update_The_Other_Person()
    {
        await using var chat = await OpenMemberListAsync(AliceDirect);
        chat.Join(General);
        chat.Join(DaveDirect);

        var directRoom = chat.Rooms.Single(r => r.RoomId == AliceDirect.RoomId);
        var generalRoom = chat.Rooms.Single(r => r.RoomId == General.RoomId);
        var groupOrEmptyDirect = chat.Rooms.Single(r => r.RoomId == DaveDirect.RoomId);

        await Assert.That(directRoom.DirectPartnerUserId).IsEqualTo(Alice.UserId);
        await Assert.That(directRoom.TitleColorUserId).IsEqualTo(Alice.UserId);
        await Assert.That(directRoom.CanSetDirectPartnerColor).IsTrue();
        await Assert.That(directRoom.HasCustomDirectPartnerColor).IsFalse();
        await Assert.That(generalRoom.DirectPartnerUserId).IsNull();
        await Assert.That(generalRoom.CanSetDirectPartnerColor).IsFalse();
        await Assert.That(groupOrEmptyDirect.DirectPartnerUserId).IsNull();
        await Assert.That(groupOrEmptyDirect.CanSetDirectPartnerColor).IsFalse();

        directRoom.SetDirectPartnerColorCommand.Execute(null);
        chat.UserColorDialog!.ApplyCommand.Execute(null);
        await Assert.That(directRoom.HasCustomDirectPartnerColor).IsTrue();
        await Assert.That(Member(chat, "Alice").HasCustomColor).IsTrue();

        directRoom.ResetDirectPartnerColorCommand.Execute(null);
        await Assert.That(directRoom.HasCustomDirectPartnerColor).IsFalse();
        await Assert.That(Member(chat, "Alice").HasCustomColor).IsFalse();
        await Assert.That(chat.UserColors.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Message_Opens_The_Direct_Chat_With_The_Member()
    {
        using var session = new DesktopTestContext();
        await using var chat = await OpenMemberListAsync(General, session);

        chat.Join(DaveDirect);
        await session.Context.Process("""
            {"next_batch":"dm","account_data":{"events":[{"type":"m.direct","content":{"@dave:example.org":["!dave:example.org"]}}]}}
            """);
        await Member(chat, "Dave").MessageCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(session.Context.Requests.Any(r => r.Path.EndsWith("/createRoom"))).IsFalse();
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(DaveDirect.RoomId);
    }

    [Test]
    public async Task UserCards_UseKnownRolesAndReuseMemberRowsWhenOpen()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(General);
        chat.SelectedConversation = chat.Rooms.Single();
        var dave = new ChatUser("@dave:example.org", "Dave");

        var card = chat.MainPane.GetUserCard(dave)!;
        var alice = chat.MainPane.GetUserCard(new ChatUser("@alice:example.org", "Alice"))!;
        await Assert.That(card.CanKick).IsTrue();
        await Assert.That(alice.CardDetailText).IsEqualTo("Admin");

        chat.MainPane.ToggleMemberListCommand.Execute(null);
        await Wait.UntilAsync(() => chat.MainPane.Members.Count > 0);
        await Assert.That(chat.MainPane.GetUserCard(dave)).IsSameReferenceAs(Member(chat, "Dave"));

        var own = chat.GetOwnCard();
        await Assert.That(own.User).IsEqualTo(chat.CurrentUser);
        await Assert.That(own.HasCardActions).IsFalse();
    }

    [Test]
    public async Task UserCards_ForSendersKnownOnlyFromHistory_ShowRolesAndActions()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(General);
        chat.SelectedConversation = chat.Rooms.Single();
        var dave = new ChatUser("@dave:example.org", "Dave");
        var users = chat.Rooms.Single().Model.Users;
        users[Alice.MatrixId].Membership = null;
        users[dave.MatrixId].Membership = null;
        session.SetPushRules(new { sender = new[] { new { rule_id = dave.UserId, @default = false, enabled = true, actions = Array.Empty<object>() } } });

        await Assert.That(chat.MainPane.GetUserCard(Alice)!.RoleText).IsEqualTo("Admin");
        var card = chat.MainPane.GetUserCard(dave)!;
        await Assert.That((card.IsMuted, card.CanKick, card.CanBan)).IsEqualTo((true, true, true));

        users[dave.MatrixId].Membership = Models.Membership.Leave;
        card = chat.MainPane.GetUserCard(dave)!;
        await Assert.That((card.CanKick, card.CanBan)).IsEqualTo((false, true));
        users[dave.MatrixId].Membership = Models.Membership.Ban;
        await Assert.That(chat.MainPane.GetUserCard(dave)!.CanBan).IsFalse();
    }

    [Test]
    public async Task Direct_Chats_Offer_No_Removing()
    {
        await using var chat = await OpenMemberListAsync(AliceDirect);

        await Assert.That(Member(chat, "Alice").CanIgnore).IsTrue();
        await Assert.That(Member(chat, "Alice").CanKick).IsFalse();
        await Assert.That(Member(chat, "Alice").CanMessage).IsFalse();
    }

    [Test]
    public async Task Banning_Asks_For_A_Reason_And_Trims_It()
    {
        using var session = new DesktopTestContext();
        await using var chat = await OpenMemberListAsync(General, session);

        Member(chat, "Dave").AskToBanCommand.Execute(null);
        await Assert.That(chat.Question!.Title).IsEqualTo("Ban Dave from General?");
        chat.Question.InputText = " Spam links ";
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Ban"));

        var ban = session.Context.Requests.Single(r => r.Path.EndsWith("/ban"));
        await Assert.That(ban.Body).Contains("\"Spam links\"");
    }

    [Test]
    public async Task Unbanning_And_Canceling_An_Invite_Ask_First_And_Take_The_Row_Away()
    {
        using var session = new DesktopTestContext();
        var ban = new
        {
            type = "m.room.member", state_key = "@mallory:example.org", sender = session.CurrentUser.UserId, event_id = "$ban", origin_server_ts = 1,
            content = new { membership = "ban", displayname = "Mallory", reason = "Spam links" },
        };
        session.RespondOnce("/members", new { chunk = new[] { ban } });
        await using var chat = await OpenMemberListAsync(General, session);
        chat.OpenRoomSettings(chat.Rooms.Single());
        var settings = chat.RoomSettings!;
        await Wait.UntilAsync(() => !settings.IsLoading);
        await Assert.That(settings.Banned.Single().Detail).IsEqualTo("Banned by Me: Spam links");

        settings.Banned.Single().ActCommand.Execute(null);
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Cancel"));
        await Assert.That(settings.Banned.Count).IsEqualTo(1);
        settings.Banned.Single().ActCommand.Execute(null);
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Unban"));
        settings.Invited.Single().ActCommand.Execute(null);
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Cancel invite"));

        await Assert.That(settings.Banned).IsEmpty();
        await Assert.That(settings.Invited).IsEmpty();
        await Assert.That(settings.HasNoBanned).IsTrue();
    }

    [Test]
    public async Task Ignoring_Asks_First_And_Account_Settings_Can_Undo_It()
    {
        using var session = new DesktopTestContext();
        await using var chat = await OpenMemberListAsync(General, session);

        session.Client.GetKnownUser(Erin.MatrixId)!.ProfileName = "Erin's profile";
        Member(chat, "Erin").ToggleIgnoreCommand.Execute(null);
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Ignore"));
        await Wait.UntilAsync(() => Member(chat, "Erin").IsIgnored);
        await Assert.That(Member(chat, "Erin").IgnoreText).IsEqualTo("Stop ignoring");

        chat.OpenAccountSettingsCommand.Execute(null);
        var settings = chat.AccountSettings!;
        await Assert.That(settings.IgnoredUsers.Select(u => u.User.DisplayName)).IsEquivalentTo(["Erin's profile"]);
        session.DelayResponse("m.ignored_user_list").SetException(new InvalidOperationException("Offline"));
        settings.IgnoredUsers.Single().ActCommand.Execute(null);
        await Wait.UntilAsync(() => settings.IgnoredUsersError != null);
        await Assert.That(settings.IgnoredUsersError).Contains("Offline");
        await Assert.That(chat.MainPane.Issue).IsNull();

        settings.IgnoredUsers.Single().ActCommand.Execute(null);
        await Wait.UntilAsync(() => settings.IgnoredUsers.Count == 0);
        await Assert.That(settings.IgnoredUsersError).IsNull();

        await Assert.That(session.Client.IgnoredUsers).IsEmpty();
        await Wait.UntilAsync(() => !Member(chat, "Erin").IsIgnored);
        await Assert.That(Member(chat, "Erin").IsIgnored).IsFalse();
    }

    [Test]
    public async Task Muted_Users_Stay_Quiet_In_Member_List_And_Account_Settings()
    {
        using var session = new DesktopTestContext();
        await using var chat = await OpenMemberListAsync(General, session);

        var erin = Member(chat, "Erin");
        await Assert.That(erin.MuteText).IsEqualTo("Mute notifications");
        session.Client.GetKnownUser(Erin.MatrixId)!.ProfileName = "Erin";
        var mute = session.DelayResponse(Erin.UserId);
        erin.ToggleMuteCommand.Execute(null);
        var condition = new { kind = "event_match", key = "sender", pattern = Erin.UserId };
        session.SetPushRules(new { @override = new[] { new { rule_id = Erin.UserId, conditions = new[] { condition } } } });
        mute.SetResult(DesktopTestContext.Json(new { }));
        await Wait.UntilAsync(() => Member(chat, "Erin").IsMuted);
        await Assert.That(Member(chat, "Erin").MuteText).IsEqualTo("Unmute notifications");
        await Assert.That(Member(chat, "Erin").ShowMutedBadge).IsTrue();

        chat.OpenAccountSettingsCommand.Execute(null);
        var settings = chat.AccountSettings!;
        await Assert.That(settings.MutedUsers.Select(u => u.User.DisplayName)).IsEquivalentTo(["Erin"]);
        session.DelayResponse(Erin.UserId).SetException(new InvalidOperationException("Offline"));
        settings.MutedUsers.Single().ActCommand.Execute(null);
        await Wait.UntilAsync(() => settings.MutedUsersError != null);
        await Assert.That(settings.MutedUsersError).Contains("Offline");
        await Assert.That(chat.MainPane.Issue).IsNull();

        var unmute = session.DelayResponse(Erin.UserId);
        settings.MutedUsers.Single().ActCommand.Execute(null);
        session.Client.PushRules = Models.PushRules.Empty;
        unmute.SetResult(DesktopTestContext.Json(new { }));
        await Wait.UntilAsync(() => settings.MutedUsers.Count == 0);
        await Assert.That(settings.MutedUsersError).IsNull();

        await Assert.That(session.Client.NotificationSettings.MutedUsers).IsEmpty();
        await Wait.UntilAsync(() => !Member(chat, "Erin").IsMuted);
    }

    [Test]
    public async Task Being_Removed_Takes_The_Room_Away_And_Says_Who_Did_It()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(General);
        chat.OpenRoomSettings(chat.Rooms.Single());

        var alice = TestRoomExtensions.ToRoomUser(chat.Rooms.Single().Model, new ChatUser("@alice:example.org", "Alice"));
        chat.Leave(General.RoomId, new Models.RoomRemoval(alice, "Off topic", IsBanned: true));

        await Assert.That(chat.Rooms).IsEmpty();
        await Assert.That(chat.RoomSettings).IsNull();
        await Assert.That(chat.MainPane.Issue).IsEqualTo("Alice banned you from General: Off topic");
    }
}
