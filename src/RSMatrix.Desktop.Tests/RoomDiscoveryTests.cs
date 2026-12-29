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
        using var session = new DesktopTestContext();
        session.RespondOnce("/room_summary/#club:example.org", new { room_id = "!club:example.org", name = "Club", join_rule = "knock", num_joined_members = 12 });
        session.RespondOnce("/knock/#club:example.org", new { room_id = "!club:example.org" });
        await using var chat = new ChatViewModel(session.Client, _ => { });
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
        using var session = new DesktopTestContext();
        session.RespondOnce("/room_summary/!secret:example.org", new { room_id = "!secret:example.org", join_rule = "invite" });
        await using var chat = new ChatViewModel(session.Client, _ => { });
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
        using var session = new DesktopTestContext();
        session.DelayResponse("/room_summary/#lounge:example.org").SetException(
            new MatrixResponseException("M_NOT_FOUND", "This room does not exist.", System.Net.HttpStatusCode.NotFound));
        session.RespondOnce("/join/#lounge:example.org", new { room_id = Lounge.RoomId });
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenRoomPreview("https://matrix.to/#/%23lounge:example.org");
        var preview = chat.RoomPreview!;
        await Wait.UntilAsync(() => !preview.IsLoading);
        await Assert.That(preview.HasError).IsFalse();
        await Assert.That(preview.CanTryJoinFallback).IsTrue();

        var joining = preview.JoinCommand.ExecuteAsync(null);
        await Assert.That(preview.TargetAddress).IsEqualTo("#lounge:example.org");
        await Assert.That(preview.JoinCommand.IsRunning).IsTrue();
        await Assert.That(preview.CanTryJoinFallback).IsFalse();
        await session.Context.Process("""{"next_batch":"joined","rooms":{"join":{"!lounge:example.org":{}}}}""");
        await joining.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(chat.RoomPreview).IsNull();
        await Assert.That(chat.SelectedConversation).IsNull();
        chat.Join(Lounge);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task InvalidAddress_CanBeCorrectedWithoutAttemptingAJoin()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenJoinRooms();
        var join = chat.JoinRooms!;
        join.AddressInput = "club:example.org";
        join.PreviewAddressCommand.Execute(null);
        var preview = chat.RoomPreview!;
        await Assert.That(preview.HasError).IsTrue();
        await Assert.That(preview.CanTryJoinFallback).IsFalse();
        preview.CloseCommand.Execute(null);
        await Assert.That(chat.JoinRooms?.AddressInput).IsEqualTo("club:example.org");
    }

    [Test]
    public async Task ClosingWhileWaitingForSync_DoesNotOpenTheRoomLater()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/room_summary/#lounge:example.org", new { room_id = Lounge.RoomId, name = "Lounge" });
        session.RespondOnce("/join/#lounge:example.org", new { room_id = Lounge.RoomId });
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenRoomPreview("#lounge:example.org");
        var preview = chat.RoomPreview!;
        await Wait.UntilAsync(() => !preview.IsLoading);
        await Assert.That(preview.CanJoin).IsTrue();
        await Assert.That(preview.IsInviteOnly).IsFalse();
        var joining = preview.JoinCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => session.Context.Requests.Count == 2);
        preview.CloseCommand.Execute(null);
        await joining.WaitAsync(TimeSpan.FromSeconds(5));
        await session.Context.Process("""{"next_batch":"joined","rooms":{"join":{"!lounge:example.org":{}}}}""");
        chat.Join(Lounge);
        await Assert.That(chat.RoomPreview).IsNull();
        await Assert.That(chat.SelectedConversation).IsNull();
    }

    [Test]
    public async Task RoomPreview_FailedDirectJoinShowsJoinErrorAndAllowsRetry()
    {
        using var session = new DesktopTestContext();
        session.DelayResponse("/room_summary/#club:example.org").SetException(new MatrixResponseException("M_NOT_FOUND", "No summary."));
        session.DelayResponse("/join/#club:example.org").SetException(new MatrixResponseException("M_FORBIDDEN", "Invite required."));
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenRoomPreview("#club:example.org");
        var preview = chat.RoomPreview!;
        await Wait.UntilAsync(() => !preview.IsLoading);
        await preview.JoinCommand.ExecuteAsync(null);
        await Assert.That(preview.ErrorText).IsEqualTo("Joining failed: Invite required.");
        await Assert.That(preview.CanTryJoinFallback).IsTrue();
    }

    [Test]
    public async Task KnockedRooms_AppearBetweenOpenAndJoinedRooms_AndCanBeCancelled()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Lounge);
        chat.SelectedConversation = chat.Rooms.Single();

        await session.Context.Process(ClubKnock);
        chat.Apply(new Models.KnockedRoomsChanged());
        await Assert.That(chat.SidebarEntries.Select(e => e.Item).OfType<RoomGroupViewModel>().Select(g => g.Name))
            .IsEquivalentTo(["Open rooms", "Pending", "Joined rooms"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var sent = chat.SidebarEntries.Select(e => e.Item).OfType<PendingRoomViewModel>().Single();
        await Assert.That(sent.Name).IsEqualTo("Club");
        await Assert.That(sent.Detail).Contains("#club:example.org");

        sent.OpenCommand.Execute(null);
        await Assert.That(chat.Question!.PendingRoom?.Address).IsEqualTo("#club:example.org");
        await Assert.That(chat.Question.EnterChoice).IsNull();
        await chat.Question.AnswerCommand.ExecuteAsync(Choice(chat, "Close"));
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Context.Requests.Any(r => r.Path.Contains("/room_summary/") || r.Path.EndsWith("/leave", StringComparison.Ordinal))).IsFalse();

        sent.OpenCommand.Execute(null);
        var withdrawing = chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Cancel request"));
        await session.Context.Process(ClubWithdrawal);
        await withdrawing;
        await Assert.That(chat.SidebarEntries.Any(e => e.Item == chat.PendingGroup)).IsFalse();
    }

    [Test]
    public async Task CancellingAStaleRequestDoesNotLeaveARoomJoinedOnAnotherDevice()
    {
        using var session = new DesktopTestContext();
        await session.Context.Process(ClubKnock);
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var sent = chat.SidebarEntries.Select(e => e.Item).OfType<PendingRoomViewModel>().Single();

        sent.OpenCommand.Execute(null);
        await session.Context.Process("""{"next_batch":"joined","rooms":{"join":{"!club:example.org":{}}}}""");
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Cancel request"));

        await Assert.That(session.Context.Requests.Any(r => r.Path.EndsWith("/leave", StringComparison.Ordinal))).IsFalse();
        await Assert.That(chat.SidebarEntries.Any(e => e.Item == chat.PendingGroup)).IsFalse();
    }

    [Test]
    public async Task ARequestWithdrawnElsewhereClosesItsDialog()
    {
        using var session = new DesktopTestContext();
        await session.Context.Process(ClubKnock);
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var sent = chat.SidebarEntries.Select(e => e.Item).OfType<PendingRoomViewModel>().Single();
        sent.OpenCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();

        await session.Context.Process(ClubWithdrawal);
        chat.Apply(new Models.KnockedRoomsChanged());
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Context.Requests).IsEmpty();
    }

    private static Models.Request Knock(DesktopTestContext session, ChatUser user, string? reason = null)
    {
        var room = session.Context.Room(Lounge.RoomId);
        return new Models.JoinRequest(room, TestRoomExtensions.ToRoomUser(room, user), reason);
    }

    [Test]
    public async Task SkippedJoinRequests_ShowRoomBanner_AndCanBeAnsweredInRoomSettings()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Lounge with { JoinRule = JoinRule.Knock });
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;

        chat.Apply(Knock(session, Bob, "Let me in"));
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Later"));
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
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Lounge);
        chat.Apply(Knock(session, Bob, "Let me in"));
        chat.Apply(Knock(session, Alice));

        await Assert.That(chat.Question?.Title).IsEqualTo("Bob asks to join Lounge");
        await Assert.That(chat.Question?.Quote).IsEqualTo("Let me in");
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice asks to join Lounge");
        await chat.Question!.AnswerCommand.ExecuteAsync(Choice(chat, "Decline"));

        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Context.Requests.Select(r => r.Path.Split('/').Last()))
            .IsEquivalentTo(["invite", "kick"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task PublicRoomDirectory_CancelsPendingKnockInPlace_AndOpensPreviewToAskAgain()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/publicRooms", new { chunk = new[] { new { room_id = "!club:example.org", name = "Club", join_rule = "knock" } } });
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.OpenJoinRooms();
        var join = chat.JoinRooms!;
        await Wait.UntilAsync(() => !join.IsLoadingPublicRooms);
        var entry = join.PublicEntries.Single();

        await session.Context.Process(ClubKnock);
        chat.Apply(new Models.KnockedRoomsChanged());
        await Assert.That(entry.IsKnocked).IsTrue();
        await Assert.That(entry.ActionText).IsEqualTo("Cancel request");
        var withdrawing = entry.ActCommand.ExecuteAsync(null);
        await session.Context.Process(ClubWithdrawal);
        await withdrawing;
        await Assert.That(entry.IsKnocked).IsFalse();
        await Assert.That(entry.ActionText).IsEqualTo("Ask to join…");

        chat.Apply(new Models.KnockedRoomsChanged());
        await entry.ActCommand.ExecuteAsync(null);
        await Assert.That(chat.JoinRooms).IsNotNull();
        await Assert.That(chat.RoomPreview?.DisplayName).IsEqualTo("Club");
        await Assert.That(chat.RoomPreview?.CanKnock).IsTrue();
    }

    [Test]
    public async Task RoomSettings_AccessPage_SavesJoinRuleAndRevertsOnError()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Lounge with { JoinRule = JoinRule.Invite });
        var room = chat.Rooms.Single();
        var settings = new RoomSettingsViewModel(chat, room, () => { });

        await Assert.That(settings.IsInviteJoinRule).IsTrue();
        await Assert.That(settings.CanChangeJoinRule).IsTrue();

        session.Context.Send = session.EchoStateAsync;
        await settings.SaveJoinRuleAsync(JoinRule.Knock);
        await Assert.That(room.Model.JoinRule).IsEqualTo(JoinRule.Knock);
        await Assert.That(settings.IsKnockJoinRule).IsTrue();

        chat.Apply(new Models.RoomChanged(room.Model, Models.RoomChange.JoinRule));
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

        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        using var join = new JoinRoomsViewModel(chat, () => { });
        var staleSearch = session.DelayResponse("/publicRooms");
        var searching = join.LoadAsync();
        session.RespondOnce("/publicRooms", Page("New", "more"));
        await join.SearchPublicRoomsAsync();
        staleSearch.SetResult(DesktopTestContext.Json(Page("Old")));
        await searching;
        await Assert.That(join.PublicEntries.Single().DisplayName).IsEqualTo("New");
        await Assert.That(join.PublicEntries.Single().ActionText).IsEqualTo("Join");
        await Assert.That(join.PublicSummaryText).IsEqualTo("About 2 rooms");
        await Assert.That(join.PublicRoomsError).IsNull();

        var stalePage = session.DelayResponse("/publicRooms");
        var loadingMore = join.LoadMorePublicRoomsCommand.ExecuteAsync(null);
        await Assert.That(join.IsLoadingMorePublicRooms).IsTrue();
        session.RespondOnce("/publicRooms", Page("Third", "next"));
        session.RespondOnce("/publicRooms", Page("Fourth"));
        await join.SearchPublicRoomsAsync();
        await Assert.That(join.CanLoadMorePublicRooms).IsTrue();
        await Assert.That(join.LoadMorePublicRoomsCommand.CanExecute(null)).IsTrue();
        await join.LoadMorePublicRoomsCommand.ExecuteAsync(null);
        stalePage.SetException(new InvalidOperationException("Stale failure"));
        await loadingMore;

        await Assert.That(join.PublicEntries.Select(e => e.DisplayName))
            .IsEquivalentTo(["Third", "Fourth"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(join.HasMorePublicRooms).IsFalse();
        await Assert.That(join.PublicRoomsError).IsNull();
    }
}
