using System.Text.Json;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Controls;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Tests;

namespace RSMatrix.Desktop.Tests;

public class SearchTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly TestRoom Room = new("!room:example.org", "Room");
    private static readonly TestRoom OtherRoom = new("!other:example.org", "Other");
    private static readonly TestRoom EncryptedRoom = new("!encrypted:example.org", "Encrypted", IsEncrypted: true);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");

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
    public async Task Search_OpensThePanelShowsNewestFirstAndSummarizesTheEstimate()
    {
        var session = new SearchSession();
        session.EnqueueSearch([Message("$new", "newest result"), Message("$old", "older result")], ["result"], totalEstimate: 5);
        await using var chat = CreateChat(session, Room);
        chat.SelectedConversation = chat.Rooms.Single();

        chat.Search.Query = "result";
        await chat.Search.SearchCommand.ExecuteAsync(null);

        await Assert.That(chat.Search.IsOpen).IsTrue();
        await Assert.That(chat.Search.Results.Select(result => result.EventId).ToList())
            .IsEquivalentTo(["$new", "$old"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chat.Search.SummaryText).IsEqualTo("About 5 results");
    }

    [Test]
    public async Task Search_ShowsNoResultsAndOneResult()
    {
        var session = new SearchSession();
        session.EnqueueSearch([], [], totalEstimate: 0);
        session.EnqueueSearch([Message("$one", "one")], [], totalEstimate: 1);
        await using var chat = CreateChat(session, Room);
        chat.SelectedConversation = chat.Rooms.Single();

        chat.Search.Query = "none";
        await chat.Search.SearchCommand.ExecuteAsync(null);
        await Assert.That(chat.Search.SummaryText).IsEqualTo("No results");

        chat.Search.Query = "one";
        await chat.Search.SearchCommand.ExecuteAsync(null);
        await Assert.That(chat.Search.SummaryText).IsEqualTo("1 result");
    }

    [Test]
    public async Task BlankQuery_DoesNothing()
    {
        var session = new SearchSession();
        await using var chat = CreateChat(session, Room);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.Search.Query = "   ";

        await chat.Search.SearchCommand.ExecuteAsync(null);

        await Assert.That(session.SearchCalls).IsEqualTo(0);
        await Assert.That(chat.Search.IsOpen).IsFalse();
    }

    [Test]
    public async Task AFailedSearchShowsAnErrorAndKeepsThePanelOpen()
    {
        var session = new SearchSession { Failure = new InvalidOperationException("Server unavailable") };
        await using var chat = CreateChat(session, Room);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.Search.Query = "term";

        await chat.Search.SearchCommand.ExecuteAsync(null);

        await Assert.That(chat.Search.ErrorText).IsEqualTo("Search failed: Server unavailable");
        await Assert.That(chat.Search.IsOpen).IsTrue();
    }

    [Test]
    public async Task LoadMore_AppendsTheNextPageAndTracksHasMore()
    {
        var session = new SearchSession();
        session.EnqueueSearch([Message("$first", "first")], [], totalEstimate: null, nextBatch: "page-2");
        session.EnqueueSearch([Message("$second", "second")], [], totalEstimate: null);
        await using var chat = CreateChat(session, Room);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.Search.Query = "result";

        await chat.Search.SearchCommand.ExecuteAsync(null);
        await Assert.That(chat.Search.HasMore).IsTrue();

        await chat.Search.LoadMoreCommand.ExecuteAsync(null);

        await Assert.That(chat.Search.Results.Select(result => result.EventId).ToList())
            .IsEquivalentTo(["$first", "$second"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chat.Search.HasMore).IsFalse();
    }

    [Test]
    public async Task Close_EmptiesTheQueryAndResults()
    {
        var session = new SearchSession();
        session.EnqueueSearch([Message("$one", "one")], [], totalEstimate: 1);
        await using var chat = CreateChat(session, Room);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.Search.Query = "one";
        await chat.Search.SearchCommand.ExecuteAsync(null);

        chat.Search.CloseCommand.Execute(null);

        await Assert.That(chat.Search.Query).IsEqualTo("");
        await Assert.That(chat.Search.IsOpen).IsFalse();
        await Assert.That(chat.Search.Results).IsEmpty();
    }

    [Test]
    public async Task SwitchingRoomsClearsResultsKeepsTheQueryAndClosesForEncryptedRooms()
    {
        var session = new SearchSession();
        session.EnqueueSearch([Message("$one", "one")], [], totalEstimate: 1);
        await using var chat = CreateChat(session, Room, OtherRoom, EncryptedRoom);
        var room = chat.Rooms.Single(r => r.RoomId == Room.RoomId);
        chat.SelectedConversation = room;
        chat.Search.Query = "one";
        await chat.Search.SearchCommand.ExecuteAsync(null);

        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == OtherRoom.RoomId);
        await Assert.That(chat.Search.Results).IsEmpty();
        await Assert.That(chat.Search.Query).IsEqualTo("one");
        await Assert.That(chat.Search.IsOpen).IsTrue();

        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == EncryptedRoom.RoomId);
        await Assert.That(chat.Search.Query).IsEqualTo("");
        await Assert.That(chat.Search.IsOpen).IsFalse();
    }

    [Test]
    public async Task OpeningAThreadReplyJumpsToItsThreadRoot()
    {
        var session = new SearchSession
        {
            AroundMessages = [Message("$root", "root")],
        };
        session.EnqueueSearch([Message("$reply", "reply", threadRootId: "$root")], [], totalEstimate: 1);
        await using var chat = CreateChat(session, Room);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        chat.Search.Query = "reply";
        await chat.Search.SearchCommand.ExecuteAsync(null);

        chat.Search.OpenResultCommand.Execute(chat.Search.Results.Single());
        await WaitUntil(() => session.AroundEventIds.Count == 1);

        await Assert.That(session.AroundEventIds)
            .IsEquivalentTo(["$root"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task SearchThatCompletesAfterSwitchingRoomsDoesNotShowStaleResults()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new SearchSession { PendingSearch = pending.Task };
        await using var chat = CreateChat(session, Room, OtherRoom);
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == Room.RoomId);
        chat.Search.Query = "stale";

        var searching = chat.Search.SearchCommand.ExecuteAsync(null);
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == OtherRoom.RoomId);
        pending.SetResult(SearchSession.SearchResponse([Message("$old", "stale")], [], totalEstimate: 1));
        await searching;

        await Assert.That(chat.Search.Results).IsEmpty();
        await Assert.That(chat.Search.SummaryText).IsNull();
    }

    private static ChatViewModel CreateChat(SearchSession session, params TestRoom[] rooms)
    {
        var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        foreach (var room in rooms)
            chat.Join(room);
        return chat;
    }

    private static ChatMessage Message(string eventId, string body, string? threadRootId = null)
        => new(Room.RoomId, eventId, Alice, Noon, ChatMessageKind.Text, body, PlainTextParser.Parse(body),
            ThreadRootId: threadRootId);

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);
    }

    private sealed class SearchSession : TestChatSession
    {
        public Task<HttpResponseMessage>? PendingSearch { get; init; }
        public Queue<HttpResponseMessage> SearchResponses { get; } = [];
        public Exception? Failure { get; init; }
        public IReadOnlyList<ChatMessage> AroundMessages { get; init; } = [];
        public List<string> AroundEventIds { get; } = [];
        public int SearchCalls { get; private set; }

        public void EnqueueSearch(IReadOnlyList<ChatMessage> messages, IReadOnlyList<string> highlights,
            int? totalEstimate, string? nextBatch = null)
            => SearchResponses.Enqueue(SearchResponse(messages, highlights, totalEstimate, nextBatch));

        public static HttpResponseMessage SearchResponse(IReadOnlyList<ChatMessage> messages, IReadOnlyList<string> highlights,
            int? totalEstimate, string? nextBatch = null)
        {
            var results = messages.Select(m =>
            {
                var ev = RoomEvent(m.EventId, m.Sender.UserId, m.Body, m.Timestamp, m.ThreadRootId);
                ev["room_id"] = m.RoomId;
                return new { result = ev };
            }).ToList();
            return MatrixTestContext.Json(JsonSerializer.Serialize(new
            {
                search_categories = new
                {
                    room_events = new
                    {
                        count = totalEstimate,
                        highlights,
                        next_batch = nextBatch,
                        results,
                    },
                },
            }));
        }

        internal override Task<HttpResponseMessage> DefaultSendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/search", StringComparison.Ordinal))
            {
                SearchCalls++;
                if (PendingSearch is { } pending)
                    return pending;
                if (Failure is { } failure)
                    return Task.FromException<HttpResponseMessage>(failure);
                if (SearchResponses.Count > 0)
                    return Task.FromResult(SearchResponses.Dequeue());
            }
            var parts = path.Split('/');
            if (request.Method == HttpMethod.Get && parts is [.., "rooms", _, "context", var rawEvent])
            {
                AroundEventIds.Add(Uri.UnescapeDataString(rawEvent));
                var target = AroundMessages.FirstOrDefault();
                var payload = target == null
                    ? "{}"
                    : JsonSerializer.Serialize(new { @event = RoomEvent(target.EventId, target.Sender.UserId, target.Body, target.Timestamp) });
                return Task.FromResult(MatrixTestContext.Json(payload));
            }
            return base.DefaultSendAsync(request, token);
        }
    }
}
