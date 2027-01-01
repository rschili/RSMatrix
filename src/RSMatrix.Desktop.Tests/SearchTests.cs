using RSMatrix.Desktop.Controls;
using RSMatrix.Desktop.ViewModels;
using static RSMatrix.Desktop.Tests.DesktopTestContext;

namespace RSMatrix.Desktop.Tests;

public class SearchTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly TestRoom Room = new("!room:example.org", "Room");
    private static readonly TestRoom OtherRoom = new("!other:example.org", "Other");
    private static readonly TestRoom EncryptedRoom = new("!encrypted:example.org", "Encrypted", IsEncrypted: true);

    [Test]
    public async Task CreateFragment_LeavesShortTextAndCollapsesWhitespace()
    {
        await Assert.That(SearchResultViewModel.CreateFragment("hello world", ["world"]))
            .IsEqualTo("hello world");
        await Assert.That(SearchResultViewModel.CreateFragment("  hello\n\n world \t again  ", ["world"]))
            .IsEqualTo("hello world again");
    }

    [Test]
    public async Task CreateFragment_StartsAtAWordBeforeTheMatchAndCutsTheTail()
    {
        var body = string.Join(" ", Enumerable.Repeat("before", 30)) + " needle " + new string('x', 350);

        var fragment = SearchResultViewModel.CreateFragment(body, ["needle"]);

        await Assert.That(fragment).StartsWith("…before");
        await Assert.That(fragment).Contains("needle");
        await Assert.That(fragment).EndsWith("…");
    }

    [Test]
    public async Task CreateFragment_WithNoMatchShowsTheStart()
    {
        var fragment = SearchResultViewModel.CreateFragment("start " + new string('x', 400), ["missing"]);

        await Assert.That(fragment).StartsWith("start");
        await Assert.That(fragment).EndsWith("…");
    }

    [Test]
    public async Task FindMatches_IsCaseInsensitiveNonOverlappingAndPrefersTheLongestWord()
    {
        var matches = HighlightedTextBlock.FindMatches("Catastrophe cat", ["at", "cat", "CATASTROPHE"]);

        await Assert.That(matches.Select(match => (match.Start, match.Length)).ToList())
            .IsEquivalentTo([(0, 11), (12, 3)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task SearchShowsTheEstimateAndAppendsTheNextPageInOrder()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/search", SearchPage("$first", count: 5, nextBatch: "page-2"));
        session.RespondOnce("/search", SearchPage("$second"));
        await using var chat = CreateChat(session);
        chat.Search.Query = "result";

        await chat.Search.SearchCommand.ExecuteAsync(null);
        await Assert.That(chat.Search.IsOpen).IsTrue();
        await Assert.That(chat.Search.SummaryText).IsEqualTo("About 5 results");
        await Assert.That(chat.Search.HasMore).IsTrue();
        await Assert.That(chat.Search.Results.Single().Highlights).Contains("highlight");

        await chat.Search.LoadMoreCommand.ExecuteAsync(null);
        await Assert.That(chat.Search.Results.Select(result => result.EventId).ToList())
            .IsEquivalentTo(["$first", "$second"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chat.Search.HasMore).IsFalse();
    }

    [Test]
    public async Task SwitchingRoomsClearsResultsKeepsTheQueryAndClosesForEncryptedRooms()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/search", SearchPage("$one"));
        await using var chat = CreateChat(session, OtherRoom, EncryptedRoom);
        chat.Search.Query = "one";
        await chat.Search.SearchCommand.ExecuteAsync(null);
        await Assert.That(chat.Search.SummaryText).IsEqualTo("1 result");

        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == OtherRoom.RoomId);
        await Assert.That(chat.Search.Results).IsEmpty();
        await Assert.That(chat.Search.Query).IsEqualTo("one");
        await Assert.That(chat.Search.IsOpen).IsTrue();

        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == EncryptedRoom.RoomId);
        await Assert.That(chat.Search.Query).IsEqualTo("");
        await Assert.That(chat.Search.IsOpen).IsFalse();
    }

    [Test]
    public async Task ClosingTheLastRoomClosesSearchAndDiscardsLateResults()
    {
        using var session = new DesktopTestContext();
        var pending = session.DelayResponse("/search");
        await using var chat = CreateChat(session);
        chat.Search.Query = "result";
        var searching = chat.Search.SearchCommand.ExecuteAsync(null);
        await Assert.That(chat.Search.IsOpen).IsTrue();

        chat.SidebarEntries.Single(row => row.IsOpenRoom).CloseRoomCommand.Execute(null);
        pending.SetResult(Json(SearchPage("$late")));
        await searching;

        await Assert.That(chat.SelectedConversation).IsNull();
        await Assert.That(chat.Search.IsOpen).IsFalse();
        await Assert.That(chat.Search.Query).IsEmpty();
        await Assert.That(chat.Search.Results).IsEmpty();
    }

    [Test]
    public async Task OpeningAThreadReplyJumpsToItsThreadRoot()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/search", SearchPage("$reply", threadRootId: "$root"));
        session.RespondOnce("/context/$root", new { @event = TextEvent("$root", "Root") });
        await using var chat = CreateChat(session);
        chat.Search.Query = "reply";
        await chat.Search.SearchCommand.ExecuteAsync(null);

        var result = chat.Search.Results.Single();
        await chat.Search.OpenResultCommand.ExecuteAsync(result);

        var root = chat.Rooms.Single().ScrollTarget!;
        await Assert.That(root.EventId).IsEqualTo("$root");
        await Assert.That(root.IsHighlighted).IsTrue();
        chat.Search.Close();
        await Assert.That(root.IsHighlighted).IsFalse();
        await Assert.That(result.IsSelected).IsFalse();
    }

    [Test]
    public async Task SearchSelectionFollowsTheResultAcrossPagesUntilTheNextSearch()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/search", SearchPage("$one", nextBatch: "more"));
        session.RespondOnce("/context/$one", new
        {
            @event = TextEvent("$one", "First"), events_after = new[] { TextEvent("$two", "Second") },
        });
        session.RespondOnce("/search", SearchPage("$two"));
        await using var chat = CreateChat(session);
        var search = chat.Search;
        search.Query = "result";
        await search.SearchCommand.ExecuteAsync(null);
        var first = search.Results.Single();
        await search.OpenResultCommand.ExecuteAsync(first);
        var room = chat.Rooms.Single();
        var firstMessage = room.ScrollTarget!;

        await search.LoadMoreCommand.ExecuteAsync(null);
        await Assert.That(first.IsSelected).IsTrue();
        await Assert.That(firstMessage.IsHighlighted).IsTrue();

        var second = search.Results.Last();
        await search.OpenResultCommand.ExecuteAsync(second);
        var secondMessage = room.ScrollTarget!;
        await Assert.That(first.IsSelected).IsFalse();
        await Assert.That(firstMessage.IsHighlighted).IsFalse();
        await Assert.That(second.IsSelected).IsTrue();
        await Assert.That(secondMessage.IsHighlighted).IsTrue();

        search.Query = "new query";
        await Assert.That(second.IsSelected).IsTrue();
        await search.SearchCommand.ExecuteAsync(null);
        await Assert.That(second.IsSelected).IsFalse();
        await Assert.That(secondMessage.IsHighlighted).IsFalse();
    }

    [Test]
    public async Task ClosingSearchWhileLoadingContextPreventsALateJump()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/search", SearchPage("$old"));
        var context = session.DelayResponse("/context/$old");
        await using var chat = CreateChat(session);
        chat.Search.Query = "old";
        await chat.Search.SearchCommand.ExecuteAsync(null);
        var result = chat.Search.Results.Single();
        var opening = chat.Search.OpenResultCommand.ExecuteAsync(result);
        await Assert.That(result.IsSelected).IsTrue();

        chat.Search.Close();
        context.SetResult(Json(new { @event = TextEvent("$old", "Old") }));
        await opening;

        await Assert.That(result.IsSelected).IsFalse();
        await Assert.That(chat.Rooms.Single().ScrollTarget).IsNull();
    }

    [Test]
    public async Task SearchThatCompletesAfterSwitchingRoomsDoesNotShowStaleResults()
    {
        using var session = new DesktopTestContext();
        var pending = session.DelayResponse("/search");
        await using var chat = CreateChat(session, OtherRoom);
        chat.Search.Query = "stale";

        var searching = chat.Search.SearchCommand.ExecuteAsync(null);
        await Assert.That(chat.Search.IsSearching).IsTrue();
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == OtherRoom.RoomId);
        pending.SetResult(Json(SearchPage("$old")));
        await searching;

        await Assert.That(chat.Search.Results).IsEmpty();
        await Assert.That(chat.Search.SummaryText).IsNull();
    }

    private static ChatViewModel CreateChat(DesktopTestContext session, params TestRoom[] otherRooms)
    {
        var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.Join(Room);
        chat.SelectedConversation = chat.Rooms.Single();
        foreach (var room in otherRooms)
            chat.Join(room);
        return chat;
    }

    private static object SearchPage(string eventId, int count = 1, string? nextBatch = null, string? threadRootId = null)
    {
        var result = TextEvent(eventId, "Search result", threadRootId);
        result.RoomId = Room.RoomId;
        var results = new[] { new { result } };
        var roomEvents = new { count, next_batch = nextBatch, highlights = new[] { "highlight" }, results };
        return new { search_categories = new { room_events = roomEvents } };
    }
}
