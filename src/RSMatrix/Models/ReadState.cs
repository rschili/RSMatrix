using System.Collections.Immutable;

namespace RSMatrix.Models;

/// <summary>
/// The current user's read position in a room: the newest timeline events from the sync, the user's own read receipts
/// and the server's notification counts for the main timeline and each thread. Guarded by <see cref="Room.TimelineLock"/>.
/// </summary>
internal sealed class ReadState
{
    // A receipt further back than this many events counts as older than all of them.
    internal const int MaxEvents = 100;

    private readonly List<(string EventId, bool IsOwn, bool IsMessage, bool IsThreadReply)> _events = []; // oldest first
    private readonly Dictionary<string, string> _threadReceipts = new(StringComparer.Ordinal);
    private ImmutableDictionary<string, UnreadCount> _threadCounts = ImmutableDictionary<string, UnreadCount>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>The event the user's newest main-timeline read receipt points at, from any of their devices.</summary>
    public string? ReceiptEventId { get; private set; }

    // Timestamp of ReceiptEventId when it arrived from a receipt event; orders receipts when neither is in _events.
    private DateTimeOffset _receiptTimestamp;

    public int MainNotificationCount { get; set; }

    public int MainMentionCount { get; set; }

    /// <summary>Total notifications across the main timeline and all threads.</summary>
    public int NotificationCount
    {
        get
        {
            var total = MainNotificationCount;
            foreach (var count in _threadCounts.Values)
                total += count.NotificationCount;
            return total;
        }
    }

    /// <summary>Total mentions across the main timeline and all threads.</summary>
    public int MentionCount
    {
        get
        {
            var total = MainMentionCount;
            foreach (var count in _threadCounts.Values)
                total += count.MentionCount;
            return total;
        }
    }

    /// <summary>Per-thread unread notification and mention counts (only threads with non-zero counts).</summary>
    public ImmutableDictionary<string, UnreadCount> ThreadUnreadCounts => _threadCounts;

    /// <summary>Incremented whenever <see cref="ThreadUnreadCounts"/> changes, for O(1) snapshot comparison.</summary>
    public int ThreadUnreadVersion { get; private set; }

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

    /// <summary>Replaces the per-thread unread counts from the server's sync response.</summary>
    public void SetThreadUnreadCounts(Dictionary<string, UnreadNotifications>? counts)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, UnreadCount>(StringComparer.Ordinal);
        if (counts != null)
        {
            foreach (var (threadRootId, entry) in counts)
            {
                if (string.IsNullOrEmpty(threadRootId) || entry == null)
                    continue;
                var notifications = entry.NotificationCount ?? 0;
                var mentions = entry.HighlightCount ?? 0;
                if (notifications > 0 || mentions > 0)
                    builder[threadRootId] = new UnreadCount(notifications, mentions);
            }
        }
        var next = builder.ToImmutable();
        if (AreEqual(_threadCounts, next))
            return;
        _threadCounts = next;
        ThreadUnreadVersion++;
    }

    /// <summary>Takes a main-timeline receipt of the user, unless it points before the one they have.</summary>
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

    /// <summary>Takes a threaded receipt of the user for a single thread.</summary>
    public void SetThreadReceipt(string threadRootId, string eventId)
    {
        if (_threadReceipts.TryGetValue(threadRootId, out var current) && IsBefore(eventId, current))
            return;
        _threadReceipts[threadRootId] = eventId;
    }

    public string? GetThreadReceipt(string threadRootId) => _threadReceipts.GetValueOrDefault(threadRootId);

    /// <summary>
    /// Whether the main timeline has unread messages from others or server-counted main-timeline notifications.
    /// </summary>
    public bool HasMainUnread
    {
        get
        {
            if (MainNotificationCount > 0)
                return true;
            for (var i = ReadUpToIndex + 1; i < _events.Count; i++)
            {
                if (_events[i] is { IsMessage: true, IsOwn: false, IsThreadReply: false })
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Whether someone else wrote a message after the user's read receipt and after the user's own newest event,
    /// or the server counts notifications in the main timeline or any thread.
    /// </summary>
    public bool HasUnread => HasMainUnread || _threadCounts.Count > 0;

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

    /// <summary>The newest main-timeline event of any type from someone else. Main read receipts point there.</summary>
    public string? NewestFromOthers => _events.FindLast(e => !e.IsOwn && !e.IsThreadReply).EventId;

    /// <summary>The newest main-timeline event from someone else at or before the given one, or null if none is known.</summary>
    public string? FromOthersUpTo(string eventId)
    {
        var index = IndexOf(eventId);
        var found = index < 0 ? -1 : _events.FindLastIndex(index, index + 1, e => !e.IsOwn && !e.IsThreadReply);
        return found < 0 ? null : _events[found].EventId;
    }

    /// <summary>
    /// Whether <paramref name="eventId"/> comes before <paramref name="other"/>. An unknown event is older than all
    /// known ones; two unknown events aren't ordered.
    /// </summary>
    public bool IsBefore(string eventId, string? other) => other != null && IndexOf(eventId) < IndexOf(other);

    /// <summary>Records a main-timeline receipt the server accepted. Returns whether the room's unread state changed.</summary>
    public bool MarkAsRead(string eventId, bool isNewest = false)
    {
        var before = (MainNotificationCount, MainMentionCount, HasUnread);
        SetReceipt(eventId);
        if (eventId == NewestFromOthers || (isNewest && NewestFromOthers == null))
        {
            MainNotificationCount = 0;
            MainMentionCount = 0;
        }
        return before != (MainNotificationCount, MainMentionCount, HasUnread);
    }

    /// <summary>Records a threaded receipt the server accepted. Returns whether the room's unread state changed.</summary>
    public bool MarkThreadAsRead(string threadRootId, string eventId)
    {
        SetThreadReceipt(threadRootId, eventId);
        if (!_threadCounts.ContainsKey(threadRootId))
            return false;
        _threadCounts = _threadCounts.Remove(threadRootId);
        ThreadUnreadVersion++;
        return true;
    }

    private int ReadUpToIndex => Math.Max(IndexOf(ReceiptEventId), _events.FindLastIndex(e => e.IsOwn && !e.IsThreadReply));

    private int IndexOf(string? eventId) => eventId == null ? -1 : _events.FindIndex(e => e.EventId == eventId);

    private static bool AreEqual(ImmutableDictionary<string, UnreadCount> a, ImmutableDictionary<string, UnreadCount> b)
    {
        if (a.Count != b.Count)
            return false;
        foreach (var (key, value) in a)
        {
            if (!b.TryGetValue(key, out var other) || other != value)
                return false;
        }
        return true;
    }
}
