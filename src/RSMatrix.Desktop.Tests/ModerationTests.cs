using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class ModerationTests
{
    private static readonly ChatRoomInfo General = new("!general:example.org", "General", IsEncrypted: false, IsDirect: false);
    private static readonly ChatRoomInfo AliceDirect = new("!alice:example.org", "Alice", IsEncrypted: true, IsDirect: true);
    private static readonly ChatRoomInfo DaveDirect = new("!dave:example.org", "Dave", IsEncrypted: false, IsDirect: true);

    private static async Task<ChatViewModel> OpenMemberListAsync(ChatRoomInfo room, ModerationSession? session = null)
    {
        var chat = new ChatViewModel(session ?? new ModerationSession(), _ => { });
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
        var alice = new ChatUser("@alice:example.org", "Alice");
        var directWithAlice = AliceDirect with { DirectPartner = alice };
        await using var chat = await OpenMemberListAsync(directWithAlice);
        chat.Apply(new RoomJoined(General, null));
        chat.Apply(new RoomJoined(DaveDirect, null));

        var directRoom = chat.Rooms.Single(r => r.RoomId == directWithAlice.RoomId);
        var generalRoom = chat.Rooms.Single(r => r.RoomId == General.RoomId);
        var groupOrEmptyDirect = chat.Rooms.Single(r => r.RoomId == DaveDirect.RoomId);

        await Assert.That(directRoom.DirectPartnerUserId).IsEqualTo(alice.UserId);
        await Assert.That(directRoom.TitleColorUserId).IsEqualTo(alice.UserId);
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
        var session = new ModerationSession();
        await using var chat = await OpenMemberListAsync(General, session);

        await Member(chat, "Dave").MessageCommand.ExecuteAsync(null);
        await Assert.That(session.Calls).IsEquivalentTo(["direct @dave:example.org"]);

        chat.Apply(new RoomJoined(DaveDirect, null));
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(DaveDirect.RoomId);
    }

    [Test]
    public async Task A_User_Card_Is_The_Member_List_Entry_Or_Fills_In_Once_The_Members_Are_Loaded()
    {
        await using var chat = new ChatViewModel(new ModerationSession(), _ => { });
        chat.Apply(new RoomJoined(General, null));
        chat.SelectedConversation = chat.Rooms.Single();
        var dave = new ChatUser("@dave:example.org", "Dave");

        var card = chat.GetUserCard(dave)!;
        var alice = chat.GetUserCard(new ChatUser("@alice:example.org", "Alice"))!;
        await WaitUntil(() => card.CanKick && alice.RoleText != null);
        await Assert.That(alice.CardDetailText).IsEqualTo("Admin");

        chat.ToggleMemberListCommand.Execute(null);
        await WaitUntil(() => chat.Members.Count > 0);
        await Assert.That(chat.GetUserCard(dave)).IsSameReferenceAs(Member(chat, "Dave"));

        var own = chat.GetOwnCard();
        await Assert.That(own.User).IsEqualTo(chat.CurrentUser);
        await Assert.That(own.HasCardActions).IsFalse();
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
            .IsEquivalentTo(["Dave, Banned by Me: Spam links", "Mallory, Banned by Alice: Spam links"]);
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
        var session = new ModerationSession();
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

        await Assert.That(session.IgnoredUsers.Select(u => u.UserId)).IsEquivalentTo(["@deals:example.org"]);
        await WaitUntil(() => !Member(chat, "Erin").IsIgnored);
        await Assert.That(Member(chat, "Erin").IsIgnored).IsFalse();
    }

    [Test]
    public async Task Muted_Users_Stay_Quiet_In_Member_List_And_Account_Settings()
    {
        var session = new ModerationSession();
        await using var chat = await OpenMemberListAsync(General, session);

        var erin = Member(chat, "Erin");
        await Assert.That(erin.MuteText).IsEqualTo("Mute notifications");
        erin.ToggleMuteCommand.Execute(null);
        await WaitUntil(() => Member(chat, "Erin").IsMuted);
        await Assert.That(Member(chat, "Erin").MuteText).IsEqualTo("Unmute notifications");
        await Assert.That(Member(chat, "Erin").ShowMutedBadge).IsTrue();

        chat.OpenAccountSettingsCommand.Execute(null);
        var settings = chat.AccountSettings!;
        await Assert.That(settings.MutedUsers.Select(u => u.User.DisplayName)).IsEquivalentTo(["Erin"]);
        settings.MutedUsers.Single().ActCommand.Execute(null);
        await WaitUntil(() => settings.MutedUsers.Count == 0);

        await Assert.That(session.MutedUsers).IsEmpty();
        await WaitUntil(() => !Member(chat, "Erin").IsMuted);
    }

    [Test]
    public async Task Being_Removed_Takes_The_Room_Away_And_Says_Who_Did_It()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        chat.Apply(new RoomJoined(General, null));
        chat.OpenRoomSettings(chat.Rooms.Single());

        chat.Apply(new RoomLeft(General.RoomId, new ChatRemoval(new ChatUser("@alice:example.org", "Alice"), "Off topic", IsBanned: true)));

        await Assert.That(chat.Rooms).IsEmpty();
        await Assert.That(chat.RoomSettings).IsNull();
        await Assert.That(chat.Issue).IsEqualTo("Alice banned you from General: Off topic");
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }

    /// <summary>
    /// General has two admins (the user and Alice), Dave and Erin, and an invite for Frank; Mallory is banned. Removing,
    /// banning and ignoring change what the session returns afterwards.
    /// </summary>
    private sealed class ModerationSession : TestChatSession
    {
        private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
        private static readonly ChatUser Dave = new("@dave:example.org", "Dave");
        private static readonly ChatUser Erin = new("@erin:example.org", "Erin");
        private static readonly ChatUser Frank = new("@frank:example.org", "Frank");
        private static readonly ChatUser Mallory = new("@mallory:example.org", "Mallory");

        private readonly List<ChatUser> _joined = [Alice, Dave, Erin];
        private readonly List<ChatUser> _invited = [Frank];
        private readonly List<ChatBan> _banned = [new(Mallory, Alice, "Spam links", CanUnban: true)];
        private readonly List<ChatUser> _ignored = [new("@deals:example.org", "Best Deals")];
        private readonly List<ChatUser> _muted = [];

        public override IReadOnlyList<ChatUser> IgnoredUsers => [.. _ignored];

        public override IReadOnlyList<ChatUser> MutedUsers => [.. _muted];

        public override Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
        {
            IReadOnlyList<ChatMember> members = roomId == General.RoomId
                ? [Member(CurrentUser, ChatRole.Admin), .. _joined.Select(u => Member(u, u == Alice ? ChatRole.Admin : ChatRole.User)),
                    .. _invited.Select(u => Member(u, ChatRole.User, isInvited: true))]
                : [Member(CurrentUser, ChatRole.User), Member(Alice, ChatRole.User)];
            return Task.FromResult(members);

            ChatMember Member(ChatUser user, ChatRole role, bool isInvited = false)
            {
                var canRemove = roomId == General.RoomId && role < ChatRole.Admin;
                return new(user, isInvited, Role: role, IsIgnored: _ignored.Any(u => u.UserId == user.UserId),
                    CanKick: canRemove, CanBan: canRemove, IsMuted: _muted.Any(u => u.UserId == user.UserId));
            }
        }

        public List<string> Calls { get; } = [];

        public override Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken)
        {
            Calls.Add($"direct {userId}");
            return Task.FromResult(DaveDirect.RoomId);
        }

        public override Task<IReadOnlyList<ChatBan>> GetBannedUsersAsync(string roomId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ChatBan>>([.. _banned]);

        public override Task KickAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken)
        {
            _joined.RemoveAll(u => u.UserId == userId);
            _invited.RemoveAll(u => u.UserId == userId);
            return Task.CompletedTask;
        }

        public override Task BanAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken)
        {
            _banned.Add(new ChatBan(Find(userId), CurrentUser, reason, CanUnban: true));
            return KickAsync(roomId, userId, reason, cancellationToken);
        }

        public override Task UnbanAsync(string roomId, string userId, CancellationToken cancellationToken)
        {
            _banned.RemoveAll(ban => ban.User.UserId == userId);
            return Task.CompletedTask;
        }

        public override Task IgnoreUserAsync(string userId, CancellationToken cancellationToken)
        {
            _ignored.Add(Find(userId));
            return Task.CompletedTask;
        }

        public override Task UnignoreUserAsync(string userId, CancellationToken cancellationToken)
        {
            _ignored.RemoveAll(u => u.UserId == userId);
            return Task.CompletedTask;
        }

        public override Task MuteUserAsync(string userId, CancellationToken cancellationToken)
        {
            _muted.Add(Find(userId));
            return Task.CompletedTask;
        }

        public override Task UnmuteUserAsync(string userId, CancellationToken cancellationToken)
        {
            _muted.RemoveAll(u => u.UserId == userId);
            return Task.CompletedTask;
        }

        private static ChatUser Find(string userId) => new[] { Alice, Dave, Erin, Frank }.Single(u => u.UserId == userId);
    }
}
