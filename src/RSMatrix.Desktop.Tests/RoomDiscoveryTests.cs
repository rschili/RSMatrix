using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using JoinRule = RSMatrix.Models.JoinRule;

namespace RSMatrix.Desktop.Tests;

public class RoomDiscoveryTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");
    private static readonly TestRoom Lounge = new("!lounge:example.org", "Lounge");

    private const string ClubKnock = """
        {"next_batch":"knocked","rooms":{"knock":{"!club:example.org":{"knock_state":{"events":[
            {"type":"m.room.name","state_key":"","sender":"@alice:example.org","content":{"name":"Club"}},
            {"type":"m.room.canonical_alias","state_key":"","sender":"@alice:example.org","content":{"alias":"#club:example.org"}}
        ]}}}}}
        """;
    private const string ClubWithdrawal = """{"next_batch":"withdrawn","rooms":{"leave":{"!club:example.org":{}}}}""";

    private static QuestionChoice Choice(ChatViewModel chat, string text) => chat.Question!.Choices.Single(c => c.Text == text);

    [Test]
    public async Task RoomPreview_AllowsKnockingAndCancelling_ForKnockRooms()
    {
        var session = new TestChatSession();
        session.RespondOnce("/room_summary/#club:example.org", new { room_id = "!club:example.org", name = "Club", join_rule = "knock", num_joined_members = 12 });
        session.RespondOnce("/knock/#club:example.org", new { room_id = "!club:example.org" });
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenRoomPreview("#club:example.org");
        var preview = chat.RoomPreview!;
        await Wait.UntilAsync(() => !preview.IsLoading);
        await Assert.That(preview.MemberCountText).IsEqualTo("12 members");
        await Assert.That(preview.CanKnock).IsTrue();
        await Assert.That(preview.CanJoin).IsFalse();

        preview.KnockReason = "  Found your repo  ";
        var knocking = preview.KnockCommand.ExecuteAsync(null);
        await session.Context.Process(ClubKnock);
        await knocking.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(session.Context.Requests.Last().Body).IsEqualTo("""{"reason":"Found your repo"}""");
        await Assert.That(preview.CanCancelKnock).IsTrue();
        await Assert.That(preview.CanKnock).IsFalse();

        var withdrawing = preview.CancelKnockCommand.ExecuteAsync(null);
        await session.Context.Process(ClubWithdrawal);
        await withdrawing;
        await Assert.That(preview.CanKnock).IsTrue();
    }

    [Test]
    public async Task RoomPreview_InviteOnly_BlocksJoinAndKnock()
    {
        var session = new TestChatSession();
        session.RespondOnce("/room_summary/!secret:example.org", new { room_id = "!secret:example.org", join_rule = "invite" });
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenRoomPreview("!secret:example.org");
        var preview = chat.RoomPreview!;
        await Wait.UntilAsync(() => !preview.IsLoading);
        await Assert.That(preview.IsInviteOnly).IsTrue();
        await Assert.That(preview.CanJoin).IsFalse();
        await Assert.That(preview.CanKnock).IsFalse();
    }

    [Test]
    public async Task RoomPreview_OnLoadFailure_JoinAnywayOpensRoomWhenJoined()
    {
        var session = new TestChatSession();
        session.DelayResponse("/room_summary/#lounge:example.org").SetException(new InvalidOperationException("Not found."));
        session.RespondOnce("/join/#lounge:example.org", new { room_id = Lounge.RoomId });
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenRoomPreview("#lounge:example.org");
        var preview = chat.RoomPreview!;
        await Wait.UntilAsync(() => !preview.IsLoading);
        await Assert.That(preview.CanTryJoinFallback).IsTrue();

        var joining = preview.JoinCommand.ExecuteAsync(null);
        await session.Context.Process("""{"next_batch":"joined","rooms":{"join":{"!lounge:example.org":{}}}}""");
        await joining.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(chat.RoomPreview).IsNull();
        await Assert.That(chat.SelectedConversation).IsNull();
        chat.Join(Lounge);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task KnockedRooms_StayOutOfSidebar_ShowInManageRoomsInvites_AndCanBeCancelled()
    {
        var session = new TestChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(Lounge);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.OpenManageRooms(ManageRoomsPage.Invites);
        var manage = chat.ManageRooms!;

        await session.Context.Process(ClubKnock);
        chat.Apply(new KnockedRoomsChanged());
        await Assert.That(chat.SidebarEntries.Single()).IsEqualTo(chat.Rooms.Single());
        var sent = manage.SentRequests.Single();
        await Assert.That(sent.Name).IsEqualTo("Club");
        await Assert.That(sent.Address).IsEqualTo("#club:example.org");

        var withdrawing = sent.CancelRequestCommand.ExecuteAsync(null);
        await session.Context.Process(ClubWithdrawal);
        await withdrawing;
        await Assert.That(manage.SentRequests).IsEmpty();
    }

    private static JoinRequestReceived Knock(TestChatSession session, ChatUser user, string? reason = null)
    {
        var room = session.Context.Room(Lounge.RoomId);
        return new(new Models.JoinRequest(room, TestRoomExtensions.ToRoomUser(room, user), reason));
    }

    [Test]
    public async Task SkippedJoinRequests_ShowRoomBanner_AndCanBeAnsweredInRoomSettings()
    {
        var session = new TestChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(Lounge with { JoinRule = JoinRule.Knock });
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;

        chat.Apply(Knock(session, Bob, "Let me in"));
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Later"));
        await Assert.That(room.ShowJoinRequestBanner).IsTrue();
        await Assert.That(room.JoinRequestBannerText).IsEqualTo("Bob asked to join this room.");

        room.ReviewJoinRequestsCommand.Execute(null);
        var settings = chat.RoomSettings!;
        await settings.LoadAsync();
        await Assert.That(settings.SelectedPageIndex).IsEqualTo((int)RoomSettingsPage.JoinRequests);
        await Assert.That(settings.ShowJoinRequestsPage).IsTrue();
        var row = settings.JoinRequests.Single();
        await Assert.That(row.User.UserId).IsEqualTo(Bob.UserId);
        await Assert.That(row.Reason).IsEqualTo("Let me in");

        await row.AcceptCommand.ExecuteAsync(null);
        await Assert.That(settings.JoinRequests).IsEmpty();
        await Assert.That(room.ShowJoinRequestBanner).IsFalse();
    }

    [Test]
    public async Task JoinRequests_ShowInQuestionDialog_AndAcceptOrDecline()
    {
        var session = new TestChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(Lounge);
        chat.Apply(Knock(session, Bob, "Let me in"));
        chat.Apply(Knock(session, Alice));

        await Assert.That(chat.Question?.Title).IsEqualTo("Bob asks to join Lounge");
        await Assert.That(chat.Question?.Quote).IsEqualTo("Let me in");
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice asks to join Lounge");
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Decline"));

        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Context.Requests.Select(r => r.Path.Split('/').Last()))
            .IsEquivalentTo(["invite", "kick"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task PublicRoomDirectory_CancelsPendingKnockInPlace_AndOpensPreviewToAskAgain()
    {
        var session = new TestChatSession();
        session.RespondOnce("/publicRooms", new { chunk = new[] { new { room_id = "!club:example.org", name = "Club", join_rule = "knock" } } });
        await using var chat = new ChatViewModel(session, _ => { });
        chat.OpenManageRooms(ManageRoomsPage.JoinRooms);
        var manage = chat.ManageRooms!;
        await Wait.UntilAsync(() => !manage.IsLoadingPublicRooms);
        var entry = manage.PublicEntries.Single();

        await session.Context.Process(ClubKnock);
        chat.Apply(new KnockedRoomsChanged());
        await Assert.That(entry.IsKnocked).IsTrue();
        await Assert.That(entry.ActionText).IsEqualTo("Cancel request");
        var withdrawing = entry.ActCommand.ExecuteAsync(null);
        await session.Context.Process(ClubWithdrawal);
        await withdrawing;
        await Assert.That(entry.IsKnocked).IsFalse();
        await Assert.That(entry.ActionText).IsEqualTo("Ask to join…");

        chat.Apply(new KnockedRoomsChanged());
        await entry.ActCommand.ExecuteAsync(null);
        await Assert.That(chat.ManageRooms).IsNotNull();
        await Assert.That(chat.RoomPreview?.DisplayName).IsEqualTo("Club");
        await Assert.That(chat.RoomPreview?.CanKnock).IsTrue();
    }

    [Test]
    public async Task RoomSettings_AccessPage_SavesJoinRuleAndRevertsOnError()
    {
        var session = new TestChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(Lounge with { JoinRule = JoinRule.Invite });
        var room = chat.Rooms.Single();
        var settings = new RoomSettingsViewModel(chat, room, () => { });

        await Assert.That(settings.IsInviteJoinRule).IsTrue();
        await Assert.That(settings.CanChangeJoinRule).IsTrue();

        session.Context.Send = session.EchoStateAsync;
        await settings.SaveJoinRuleAsync(JoinRule.Knock);
        await Assert.That(room.Model.JoinRule).IsEqualTo(JoinRule.Knock);
        await Assert.That(settings.IsKnockJoinRule).IsTrue();

        chat.Apply(new RoomUpdated(room.Model, Models.RoomChange.JoinRule));
        session.Context.Send = (_, _) => throw new InvalidOperationException("Forbidden.");
        await settings.SaveJoinRuleAsync(JoinRule.Public);
        await Assert.That(settings.JoinRuleError).IsNotNull();
        await Assert.That(settings.IsKnockJoinRule).IsTrue();
    }

    [Test]
    public async Task RoomDirectory_IgnoresStaleSearchAndLoadMoreResults()
    {
        static object Page(string name, string? next = null) => new
        {
            chunk = new[] { new { room_id = $"!{name}:example.org", name } }, next_batch = next, total_room_count_estimate = 2,
        };

        var session = new TestChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        using var manage = new ManageRoomsViewModel(chat, () => { });
        var staleSearch = session.DelayResponse("/publicRooms");
        var searching = manage.SearchPublicRoomsAsync();
        session.RespondOnce("/publicRooms", Page("New", "more"));
        await manage.SearchPublicRoomsAsync();
        staleSearch.SetResult(TestChatSession.Json(Page("Old")));
        await searching;
        await Assert.That(manage.PublicEntries.Single().DisplayName).IsEqualTo("New");
        await Assert.That(manage.PublicEntries.Single().ActionText).IsEqualTo("Join");
        await Assert.That(manage.PublicSummaryText).IsEqualTo("About 2 rooms");
        await Assert.That(manage.PublicRoomsError).IsNull();

        var stalePage = session.DelayResponse("/publicRooms");
        var loadingMore = manage.LoadMorePublicRoomsCommand.ExecuteAsync(null);
        await Assert.That(manage.IsLoadingMorePublicRooms).IsTrue();
        session.RespondOnce("/publicRooms", Page("Third", "next"));
        session.RespondOnce("/publicRooms", Page("Fourth"));
        await manage.SearchPublicRoomsAsync();
        await Assert.That(manage.CanLoadMorePublicRooms).IsTrue();
        await Assert.That(manage.LoadMorePublicRoomsCommand.CanExecute(null)).IsTrue();
        await manage.LoadMorePublicRoomsCommand.ExecuteAsync(null);
        stalePage.SetException(new InvalidOperationException("Stale failure"));
        await loadingMore;

        await Assert.That(manage.PublicEntries.Select(e => e.DisplayName))
            .IsEquivalentTo(["Third", "Fourth"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(manage.HasMorePublicRooms).IsFalse();
        await Assert.That(manage.PublicRoomsError).IsNull();
    }
}
