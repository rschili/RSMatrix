namespace RSMatrix.Models;

/// <summary>
/// The current user's read position in a room: the newest timeline events from the sync, the user's own read receipt
/// and the server's notification counts. Guarded by <see cref="Room.TimelineLock"/>.
/// </summary>
internal sealed class ReadState
{
    // A receipt further back than this many events counts as older than all of them.
    internal const int MaxEvents = 100;

    private readonly List<(string EventId, bool IsOwn, bool IsMessage, bool IsThreadReply)> _events = []; // oldest first

    /// <summary>The event the user's newest read receipt points at, from any of their devices.</summary>
    public string? ReceiptEventId { get; private set; }

    // Timestamp of ReceiptEventId when it arrived from a receipt event; orders receipts when neither is in _events.
    private DateTimeOffset _receiptTimestamp;

    public int NotificationCount { get; set; }

    public int MentionCount { get; set; }

    /// <param name="isMessage">Whether the event is a message that isn't deleted.</param>
    public void Add(string eventId, bool isOwn, bool isMessage, bool isThreadReply)
    {
        if (IndexOf(eventId) >= 0)
            return;
        _events.Add((eventId, isOwn, isMessage, isThreadReply));
        if (_events.Count > MaxEvents)
            _events.RemoveAt(0);
    }

    /// <summary>Forgets the events after a gap in the sync, since the events of the gap are unknown.</summary>
    public void Clear() => _events.Clear();

    /// <summary>Takes a receipt of the user, unless it points before the one they have.</summary>
    public void SetReceipt(string eventId, DateTimeOffset? timestamp = null)
    {
        if (IsBefore(eventId, ReceiptEventId))
            return;
        if (timestamp is { } ts && ReceiptEventId != null && IndexOf(eventId) < 0 && IndexOf(ReceiptEventId) < 0 && ts < _receiptTimestamp)
            return;
        ReceiptEventId = eventId;
        if (timestamp is { } accepted && accepted > _receiptTimestamp)
            _receiptTimestamp = accepted;
    }

    /// <summary>
    /// Whether someone else wrote a message after the user's read receipt and after the user's own newest event,
    /// or the server counts notifications.
    /// </summary>
    public bool HasUnread
    {
        get
        {
            if (NotificationCount > 0)
                return true;
            for (var i = ReadUpToIndex + 1; i < _events.Count; i++)
            {
                if (_events[i] is { IsMessage: true, IsOwn: false })
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Finds the first message from someone else in the main timeline after the read position, the later of the user's
    /// receipt and their own newest event. Returns false when the receipt is further back than the events kept here.
    /// </summary>
    public bool TryFindFirstUnread(out string? eventId)
    {
        eventId = null;
        var readUpTo = ReadUpToIndex;
        if (readUpTo < 0 && ReceiptEventId != null)
            return false;
        var index = _events.FindIndex(readUpTo + 1, e => e is { IsMessage: true, IsOwn: false, IsThreadReply: false });
        if (index >= 0)
            eventId = _events[index].EventId;
        return true;
    }

    /// <summary>
    /// The newest message in the main timeline at or before the given event, so a receipt on a reaction or a join can be
    /// shown at a message. Null if the event isn't among the events kept here or no message comes before it.
    /// </summary>
    public string? MessageAtOrBefore(string eventId)
    {
        var index = IndexOf(eventId);
        var found = index < 0 ? -1 : _events.FindLastIndex(index, index + 1, e => e is { IsMessage: true, IsThreadReply: false });
        return found < 0 ? null : _events[found].EventId;
    }

    /// <summary>The newest event of any type from someone else. Read receipts point there, never at our own events.</summary>
    public string? NewestFromOthers => _events.FindLast(e => !e.IsOwn).EventId;

    /// <summary>The newest event from someone else at or before the given one, or null if none is known.</summary>
    public string? FromOthersUpTo(string eventId)
    {
        var index = IndexOf(eventId);
        var found = index < 0 ? -1 : _events.FindLastIndex(index, index + 1, e => !e.IsOwn);
        return found < 0 ? null : _events[found].EventId;
    }

    /// <summary>
    /// Whether <paramref name="eventId"/> comes before <paramref name="other"/>. An unknown event is older than all
    /// known ones; two unknown events aren't ordered.
    /// </summary>
    public bool IsBefore(string eventId, string? other) => other != null && IndexOf(eventId) < IndexOf(other);

    /// <summary>Records a receipt the server accepted. Returns whether the room's unread state changed.</summary>
    public bool MarkAsRead(string eventId, bool isNewest = false)
    {
        var before = (NotificationCount, MentionCount, HasUnread);
        SetReceipt(eventId);
        if (eventId == NewestFromOthers || (isNewest && NewestFromOthers == null))
        {
            NotificationCount = 0;
            MentionCount = 0;
        }
        return before != (NotificationCount, MentionCount, HasUnread);
    }

    private int ReadUpToIndex => Math.Max(IndexOf(ReceiptEventId), _events.FindLastIndex(e => e.IsOwn));

    private int IndexOf(string? eventId) => eventId == null ? -1 : _events.FindIndex(e => e.EventId == eventId);
}
