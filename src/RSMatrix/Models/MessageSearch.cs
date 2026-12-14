using RSMatrix.Http;

namespace RSMatrix.Models;

/// <summary>The order of search results.</summary>
public enum SearchOrder
{
    Newest,
    /// <summary>The server's ranking, most relevant first. Usually slower than <see cref="Newest"/>.</summary>
    BestMatch,
}

/// <summary>
/// One page of messages that match a search on the server. <see cref="GetNextAsync"/> loads the next one; the server
/// only offers moving forward, page by page.
/// </summary>
public sealed class MessageSearchPage
{
    private readonly MatrixClient _client;
    private readonly SearchRequest _request;
    private readonly string? _nextBatch;

    private MessageSearchPage(MatrixClient client, SearchRequest request, string? nextBatch, IReadOnlyList<Message> messages,
        IReadOnlyList<string> highlights, int? totalEstimate)
    {
        _client = client;
        _request = request;
        _nextBatch = nextBatch;
        Messages = messages;
        Highlights = highlights;
        TotalEstimate = totalEstimate;
    }

    /// <summary>
    /// The matching messages, in the requested order. A match in an edit shows as the edited message. Deleted messages,
    /// messages of ignored users and of rooms the user isn't in are left out, so a page can be smaller than asked for.
    /// </summary>
    public IReadOnlyList<Message> Messages { get; }

    /// <summary>
    /// Words to highlight in the results. The server may add forms of the searched words it matched as well, like
    /// "deployed" for "deploy".
    /// </summary>
    public IReadOnlyList<string> Highlights { get; }

    /// <summary>About how many messages match in total, if the server says. It may be an estimate.</summary>
    public int? TotalEstimate { get; }

    public bool HasMore => _nextBatch != null;

    /// <summary>Loads the next page. Throws <see cref="InvalidOperationException"/> without <see cref="HasMore"/>.</summary>
    public Task<MessageSearchPage> GetNextAsync(CancellationToken cancellationToken = default)
        => _nextBatch == null
            ? throw new InvalidOperationException("There are no more results.")
            : LoadAsync(_client, _request, _nextBatch, cancellationToken);

    internal static Task<MessageSearchPage> SearchAsync(MatrixClient client, string searchTerm, IEnumerable<Room>? rooms, SearchOrder order,
        int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(searchTerm);
        if (!Enum.IsDefined(order))
            throw new ArgumentOutOfRangeException(nameof(order));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var request = new SearchRequest
        {
            Categories = new SearchCategories
            {
                RoomEvents = new RoomEventsCriteria
                {
                    SearchTerm = searchTerm,
                    Keys = ["content.body"],
                    OrderBy = order == SearchOrder.Newest ? "recent" : "rank",
                    Filter = new SearchFilter { Limit = limit, Rooms = rooms?.Select(r => r.RoomId.Full).Distinct().ToList() },
                },
            },
        };
        return LoadAsync(client, request, null, cancellationToken);
    }

    private static async Task<MessageSearchPage> LoadAsync(MatrixClient client, SearchRequest request, string? nextBatch,
        CancellationToken cancellationToken)
    {
        var response = await MatrixHelper.SearchAsync(client.HttpClientParameters, request, nextBatch, cancellationToken).ConfigureAwait(false);
        var results = response.Categories?.RoomEvents;
        List<Message> messages = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var item in results?.Results ?? [])
        {
            if (item.Result is not { RoomId: { } roomId } e || !client.KnownRooms.TryGetValue(roomId, out var room) || !room.IsJoined)
                continue;
            if (await ReadMessageAsync(room, e, cancellationToken).ConfigureAwait(false) is { IsDeleted: false } message
                && !client.IsIgnored(message.Sender.User.UserId) && seen.Add(message.Id))
                messages.Add(message);
        }
        // An empty page with a token would only make the caller ask again for nothing.
        var next = results?.Results is { Count: > 0 } ? results.NextBatch : null;
        return new MessageSearchPage(client, request, next, messages, results?.Highlights ?? [], results?.Count);
    }

    /// <summary>The message a result is, or the message a matching edit changed. Null for other events.</summary>
    private static async Task<Message?> ReadMessageAsync(Room room, RoomEvent e, CancellationToken cancellationToken)
    {
        string? editedId;
        lock (room.TimelineLock)
        {
            if (room.Cache.FindMessage(e.EventId) is { } known)
                return room.Cache.Build(known);
            var entries = room.Client.EventReader.ReadHistoryEntries(room, [e]);
            switch (entries.SingleOrDefault())
            {
                case MessageEntry entry:
                    var cache = new TimelineCache(room, holdsNewest: false);
                    cache.Prepend([entry], null, false);
                    return cache.Build(entry);
                case EditEntry edit:
                    editedId = edit.TargetId;
                    break;
                default:
                    return null;
            }
        }
        return await room.GetMessageAsync(editedId, cancellationToken).ConfigureAwait(false);
    }
}
