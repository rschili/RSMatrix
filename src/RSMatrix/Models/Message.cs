namespace RSMatrix.Models;

/// <summary>How this device obtained the key for a message.</summary>
public enum MessageEncryptionSource
{
    /// <summary>The message arrived in plaintext.</summary>
    Unencrypted,
    /// <summary>This device created the session or received it directly from the sender's cross-signed device.</summary>
    SenderDevice,
    /// <summary>The key came from backup and this device couldn't independently confirm the sender.</summary>
    KeyBackup,
    /// <summary>The encrypted event arrived already deleted, without content to decrypt.</summary>
    Redacted
}

public enum MessageKind
{
    Text,
    Notice,
    /// <summary>An official notice from the homeserver, in the server notices room. See <see cref="Message.ServerNotice"/>.</summary>
    ServerNotice,
    Emote,
    /// <summary>An image, see <see cref="Message.Attachment"/>.</summary>
    Image,
    /// <summary>A sticker image, see <see cref="Message.Attachment"/>. <see cref="Message.Body"/> holds its description.</summary>
    Sticker,
    /// <summary>Any file, see <see cref="Message.Attachment"/>.</summary>
    File,
    /// <summary>An audio file, see <see cref="Message.Attachment"/>.</summary>
    Audio,
    /// <summary>A video, see <see cref="Message.Attachment"/>.</summary>
    Video,
    /// <summary>A message type RSMatrix doesn't know. <see cref="Message.Body"/> holds the sender's text fallback.</summary>
    Unknown
}

/// <summary>One reaction key on a message and the users who reacted with it, in the order they did.</summary>
public sealed record Reaction(string Key, IReadOnlyList<RoomUser> Users);

/// <summary>The replies to a message that starts a thread.</summary>
/// <param name="CurrentUserParticipated">The logged-in user started the thread or replied to it.</param>
public sealed record ThreadSummary(int ReplyCount, Message? LatestReply, bool CurrentUserParticipated);

/// <summary>Server-counted unread notifications and mentions for a thread.</summary>
public sealed record UnreadCount(int NotificationCount, int MentionCount)
{
    public static UnreadCount Zero { get; } = new(0, 0);
}

/// <summary>
/// One page of threads in a room, ordered by newest reply first, from <see cref="Room.GetThreadsAsync"/>.
/// Each item is the thread's first message with <see cref="Message.Thread"/> populated.
/// </summary>
public sealed class ThreadsPage
{
    private readonly Room _room;
    private readonly bool _participatedOnly;
    private readonly int _limit;
    private readonly string? _nextBatch;

    internal ThreadsPage(Room room, bool participatedOnly, int limit, string? nextBatch, IReadOnlyList<Message> threads)
    {
        _room = room;
        _participatedOnly = participatedOnly;
        _limit = limit;
        _nextBatch = nextBatch;
        Threads = threads;
    }

    public IReadOnlyList<Message> Threads { get; }

    public bool HasMore => _nextBatch != null;

    /// <summary>Loads the next page of threads. Throws <see cref="InvalidOperationException"/> without <see cref="HasMore"/>.</summary>
    public Task<ThreadsPage> GetNextAsync(CancellationToken cancellationToken = default)
        => _nextBatch == null
            ? throw new InvalidOperationException("There are no more threads.")
            : _room.FetchThreadsPageAsync(_participatedOnly, _limit, _nextBatch, cancellationToken);
}

/// <summary>Where a member has read the room up to.</summary>
/// <param name="MessageId">
/// The newest message at or before the event the receipt points at, since receipts often sit on reactions or joins. The
/// event itself when the client doesn't know what comes before it.
/// </param>
public sealed record ReadReceipt(RoomUser User, string MessageId, DateTimeOffset Timestamp);

/// <summary>Details of an official notice from the homeserver (<see cref="MessageKind.ServerNotice"/>).</summary>
/// <param name="Type">The kind of notice, for example <c>m.server_notice.usage_limit_reached</c>.</param>
/// <param name="LimitType">Which limit the server reached, for example <c>monthly_active_user</c>. Null for other notices.</param>
/// <param name="AdminContact">A URI to reach the server administrator, for example <c>mailto:admin@example.org</c>.</param>
public sealed record ServerNotice(string? Type, string? LimitType, string? AdminContact);

/// <summary>
/// A message in a room as it was when the client built this object: edits applied, deletion, reactions and thread.
/// It doesn't change afterwards. Later changes come out on <see cref="MatrixClient.Updates"/>, each with a new
/// <see cref="Message"/> for the same <see cref="Id"/>.
/// </summary>
public sealed class Message
{
    public string Id { get; }
    public Room Room { get; }
    public RoomUser Sender { get; }
    public DateTimeOffset Timestamp { get; }

    /// <summary>Sent by the logged-in user, from this or another device.</summary>
    public bool IsOwn { get; }

    /// <summary>
    /// The transaction ID this client sent the message with, as the server reports it back. Null for messages of other
    /// users and other devices, and after signing in again. Apps pass their own ID to <see cref="Room.SendMessageAsync"/>
    /// to recognize their message when the sync delivers it before the send returned.
    /// </summary>
    public string? TransactionId { get; }

    /// <summary>
    /// Whether the message arrived end-to-end encrypted. A message that is not encrypted
    /// in a room where <see cref="Room.IsEncrypted"/> is true could be read by the server.
    /// </summary>
    public bool IsEncrypted => EncryptionSource != MessageEncryptionSource.Unencrypted;

    /// <summary>
    /// How this device obtained the message key. For encrypted messages, this is <see cref="MessageEncryptionSource.KeyBackup"/>
    /// if either the original or the displayed edit relies on backup alone. See <see cref="User.IsVerified"/> for
    /// whether you personally verified the sender's identity.
    /// </summary>
    public MessageEncryptionSource EncryptionSource { get; }

    /// <summary>The message this one replies to.</summary>
    public MessageReference? ReplyTo { get; }

    /// <summary>The first message of the thread this message belongs to. Null for messages in the main timeline and thread roots.</summary>
    public MessageReference? ThreadRoot { get; }

    public MessageKind Kind => _content.Kind;

    /// <summary>
    /// The text of the message with the latest edit applied. For attachments, the caption, empty without one.
    /// Empty once deleted. The quote of the original message that older clients put into replies is removed.
    /// </summary>
    public string Body => _content.Body;

    /// <summary>
    /// The HTML version of <see cref="Body"/>, if the sender provided one. It is passed through as the sender wrote it,
    /// apart from the reply quote of older clients (mx-reply); render only the tags the spec allows.
    /// </summary>
    public string? Html => _content.Html;

    /// <summary>
    /// The file of an image, file, audio or video message, following the latest edit. Null for other kinds, and for
    /// attachments without a file the client can use; those keep the sender's text in <see cref="Body"/>.
    /// </summary>
    public Attachment? Attachment => _content.Attachment;

    /// <summary>Details of an <see cref="MessageKind.ServerNotice"/> message. Null for other kinds.</summary>
    public ServerNotice? ServerNotice => _content.ServerNotice;

    public IReadOnlyList<RoomUser> Mentions => _content.Mentions;

    /// <summary>When the edit that <see cref="Body"/> shows was sent. Null if the message wasn't edited.</summary>
    public DateTimeOffset? EditedAt => _currentEdit?.Timestamp;

    public bool IsDeleted { get; }

    public IReadOnlyList<Reaction> Reactions { get; }

    /// <summary>
    /// Whether <see cref="Reactions"/> is complete. True for messages the client reached by reading back from the
    /// newest one. Matrix servers don't send reactions along with a message, so messages loaded on their own, like
    /// reply targets, only have the reactions the client happened to see. <see cref="GetReactionsAsync"/> asks the server.
    /// </summary>
    public bool HasAllReactions { get; }

    /// <summary>
    /// Set on messages that start a thread. A new reply comes out as <see cref="NewMessage"/> with
    /// <see cref="ThreadRoot"/> pointing here.
    /// </summary>
    public ThreadSummary? Thread { get; }

    private readonly MessageContent _content;
    private readonly MessageEdit? _currentEdit;

    internal IReadOnlyList<ReactionEvent> ReactionEvents { get; }

    /// <summary>The edit <see cref="Body"/> shows, to tell whether an edit changed the message.</summary>
    internal string? CurrentEditId => _currentEdit?.EventId;

    /// <summary>A /messages token for the events before this message, if it is the oldest of a page outside the room's cache.</summary>
    internal string? HistoryToken { get; set; }

    /// <summary>A /messages token for the events after this message, if it is the newest of a page outside the room's cache.</summary>
    internal string? NewerToken { get; set; }

    /// <summary>A /relations token for the older replies of this message's thread, if a thread page told us one.</summary>
    internal string? ThreadHistoryToken { get; set; }

    internal Message(string id, Room room, RoomUser sender, DateTimeOffset timestamp, bool isOwn, MessageEncryptionSource encryptionSource,
        string? replyToId, string? threadRootId, MessageContent content, MessageEdit? currentEdit = null,
        IReadOnlyList<ReactionEvent>? reactionEvents = null, ThreadSummary? thread = null, bool isDeleted = false,
        bool hasAllReactions = false, string? transactionId = null)
    {
        Id = id;
        TransactionId = transactionId;
        Room = room;
        Sender = sender;
        Timestamp = timestamp;
        IsOwn = isOwn;
        EncryptionSource = encryptionSource == MessageEncryptionSource.SenderDevice && currentEdit?.EncryptionSource == MessageEncryptionSource.KeyBackup
            ? MessageEncryptionSource.KeyBackup : encryptionSource;
        ReplyTo = replyToId == null ? null : new MessageReference(room, replyToId);
        ThreadRoot = threadRootId == null ? null : new MessageReference(room, threadRootId);
        _content = currentEdit?.Content ?? content;
        _currentEdit = currentEdit;
        ReactionEvents = reactionEvents ?? [];
        Reactions = ToReactions(ReactionEvents);
        Thread = thread;
        IsDeleted = isDeleted;
        HasAllReactions = hasAllReactions;
    }

    /// <summary>Groups reaction events by key. A user's second reaction with the same key counts once.</summary>
    internal static IReadOnlyList<Reaction> ToReactions(IEnumerable<ReactionEvent> reactionEvents)
        => reactionEvents
            .GroupBy(r => r.Key, StringComparer.Ordinal)
            .Select(g => new Reaction(g.Key, g.Select(r => r.User).Distinct().ToList()))
            .ToList();

    internal bool HasReaction(string key, RoomUser user) => ReactionEvents.Any(r => r.Key == key && r.User == user);

    /// <summary>
    /// Answers this message. Inside a thread, the answer stays in the thread.
    /// </summary>
    /// <param name="body">The plain text, also shown by clients that don't render <paramref name="html"/>.</param>
    /// <param name="html">An HTML version of the body.</param>
    /// <param name="notice">Sends an m.notice, which the spec recommends for bots: other bots don't answer notices.</param>
    /// <param name="quote">Shows this message as a quote above the answer. Without it, the answer just continues the thread or the room.</param>
    /// <param name="mentions">Users to notify.</param>
    /// <returns>The event ID of the sent message</returns>
    public Task<string> ReplyAsync(string body, string? html = null, bool notice = false, bool quote = true, IReadOnlyList<MatrixId>? mentions = null,
        CancellationToken cancellationToken = default)
        => Room.SendMessageInternalAsync(notice ? "m.notice" : "m.text", body, html, quote ? Id : null, mentions, ThreadRoot?.Id, Id,
            cancellationToken);

    /// <summary>
    /// Fetches this message's event from the server as indented JSON, for inspecting it. An encrypted message shows its
    /// decrypted type and content if this client can decrypt it. Nothing of it stays in memory.
    /// </summary>
    public Task<string> GetSourceAsync(CancellationToken cancellationToken = default)
        => Room.GetEventSourceAsync(Id, cancellationToken);

    /// <summary>
    /// All reactions to this message. Returns <see cref="Reactions"/> if <see cref="HasAllReactions"/> is true and
    /// asks the server otherwise, which takes one or more requests. The client runs a few of these at a time.
    /// </summary>
    public Task<IReadOnlyList<Reaction>> GetReactionsAsync(CancellationToken cancellationToken = default)
        => HasAllReactions ? Task.FromResult(Reactions) : Room.GetReactionsAsync(Id, cancellationToken);

    /// <summary>
    /// Sends a reaction to this message. The key can be any string, typically an emoji like 👍.
    /// The server rejects a second reaction with the same key from the same user with M_DUPLICATE_ANNOTATION.
    /// </summary>
    /// <returns>The event ID of the sent reaction</returns>
    public Task<string> SendReactionAsync(string key, CancellationToken cancellationToken = default)
        => Room.SendReactionAsync(Id, key, cancellationToken);

    /// <summary>
    /// Removes our reaction with this key, by deleting the reaction event. Without <see cref="HasAllReactions"/>, this
    /// asks the server for the message's reactions first. Does nothing if there is no such reaction from us, for example
    /// when the sync hasn't delivered a reaction we just sent.
    /// </summary>
    public async Task RemoveReactionAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var reactions = HasAllReactions ? ReactionEvents : await Room.GetReactionEventsAsync(Id, cancellationToken).ConfigureAwait(false);
        foreach (var reaction in reactions)
        {
            if (reaction.Key == key && reaction.User.User.UserId.Equals(Room.Client.CurrentUser.UserId))
                await Room.RedactEventAsync(reaction.EventId, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Marks the room as read up to this message, for a user who scrolled up and reads older messages. Like
    /// <see cref="Room.MarkAsReadAsync"/>, it never moves the read receipt backwards, and on our own message it points at
    /// the newest event from someone else before it.
    /// </summary>
    public Task MarkAsReadAsync(CancellationToken cancellationToken = default) => Room.MarkAsReadUpToAsync(this, cancellationToken);

    /// <summary>
    /// Edits this message, which only works for our own messages. Clients without edit support show the new text with a "* " in front.
    /// </summary>
    /// <returns>The event ID of the edit event</returns>
    public Task<string> EditAsync(string newBody, string? newHtml = null, IReadOnlyList<MatrixId>? mentions = null,
        CancellationToken cancellationToken = default)
        => Room.EditMessageAsync(Id, Kind, newBody, newHtml, mentions, Mentions.Select(m => m.User.UserId).ToList(), cancellationToken);

    /// <summary>
    /// Deletes this message. Others still see that a message was there.
    /// </summary>
    /// <param name="reason">Optional reason for the deletion</param>
    /// <returns>The event ID of the redaction event</returns>
    public Task<string> RedactAsync(string? reason = null, CancellationToken cancellationToken = default)
        => Room.RedactEventAsync(Id, reason, cancellationToken);

    /// <summary>
    /// Pins this message in the room. Does nothing if it is already pinned. Needs <see cref="RoomPermissions.PinMessages"/>.
    /// Returns once the sync has the change.
    /// </summary>
    public Task PinAsync(CancellationToken cancellationToken = default)
        => Room.PinMessageAsync(Id, cancellationToken);

    /// <summary>
    /// Removes this message from the room's pinned messages. Does nothing if it is not pinned. Needs
    /// <see cref="RoomPermissions.PinMessages"/>. Returns once the sync has the change.
    /// </summary>
    public Task UnpinAsync(CancellationToken cancellationToken = default)
        => Room.UnpinMessageAsync(Id, cancellationToken);

    public override string ToString() => $"{Sender}: {Body}";
}

internal sealed record MessageContent(MessageKind Kind, string Body, string? Html, IReadOnlyList<RoomUser> Mentions,
    Attachment? Attachment = null, ServerNotice? ServerNotice = null)
{
    public static MessageContent Deleted { get; } = new(MessageKind.Unknown, "", null, []);
}

internal sealed record MessageEdit(string EventId, DateTimeOffset Timestamp, MessageContent Content, MessageEncryptionSource EncryptionSource);

internal sealed record ReactionEvent(string EventId, string Key, RoomUser User);
