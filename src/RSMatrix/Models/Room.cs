using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using RSMatrix.Crypto;
using RSMatrix.Http;

namespace RSMatrix.Models;

/// <summary>
/// A live room. Sync updates the same instance. You can read individual properties and enumerate returned
/// collections while sync runs. Separate reads may see different updates. Members in the collections stay live.
/// </summary>
/// <remarks>Messages, notices, edits and reactions are encrypted automatically in encrypted rooms
/// when the client was logged in with a store directory. Without one, they throw
/// <see cref="NotSupportedException"/> once encryption has been observed.</remarks>
public sealed class Room
{
    internal MatrixClient Client { get; }
    internal Room(MatrixId roomId, MatrixClient client)
    {
        RoomId = roomId ?? throw new ArgumentNullException(nameof(roomId));
        Client = client ?? throw new ArgumentNullException(nameof(client));
        Cache = new TimelineCache(this, holdsNewest: true);
    }

    public MatrixId RoomId { get; }

    // Sync publishes finished collections and never edits them in place. The rooms and members in them stay live.
    internal volatile ImmutableDictionary<(string Type, string StateKey), RoomStateEvent> StateEventsMap
        = ImmutableDictionary<(string Type, string StateKey), RoomStateEvent>.Empty;

    /// <summary>
    /// Latest observed state events, keyed by (type, state_key), including custom
    /// events such as uk.half-shot.matrix-hookshot.feed and m.space.parent.
    /// This is a filtered, lazily populated snapshot, not the room's complete state
    /// or an event history. Empty content replaces previous content, it is not merged.
    /// Space parent declarations are not verified hierarchy/permission relationships.
    /// </summary>
    public IReadOnlyDictionary<(string Type, string StateKey), RoomStateEvent> StateEvents => StateEventsMap;

    internal volatile ImmutableDictionary<MatrixId, RoomUser> UsersMap = ImmutableDictionary<MatrixId, RoomUser>.Empty;

    /// <summary>
    /// All users encountered in this room, including former members and senders known only from history.
    /// Use <see cref="KnownMembers"/> for current joined and invited members.
    /// </summary>
    public IReadOnlyDictionary<MatrixId, RoomUser> Users => UsersMap;

    /// <summary>The name set for the room, or null. <see cref="DisplayName"/> also covers rooms without one.</summary>
    public string? Name { get; internal set; }
    public string? Topic { get; internal set; }
    /// <summary>The room's avatar as an mxc:// URI.</summary>
    public string? AvatarUrl { get; internal set; }
    public MatrixId? CanonicalAlias { get; internal set; }
    public IReadOnlyList<MatrixId> AltAliases
    {
        get => Volatile.Read(ref field);
        internal set => Volatile.Write(ref field, value);
    } = [];

    // Sync can omit either count. An explicit zero invites is useful for deciding whether the list is complete.
    internal volatile int ReportedJoinedCount = -1;
    internal volatile int ReportedInvitedCount = -1;
    public int JoinedMemberCount { get => Math.Max(0, ReportedJoinedCount); internal set => ReportedJoinedCount = value; }
    public int InvitedMemberCount { get => Math.Max(0, ReportedInvitedCount); internal set => ReportedInvitedCount = value; }

    /// <summary>User IDs the server picked to name a room without a name, never the current user.</summary>
    internal volatile IReadOnlyList<string> Heroes = [];

    /// <summary>Whether the current user is in the room. False after leaving, being kicked or banned.</summary>
    public bool IsJoined { get; internal set; }

    /// <summary>
    /// The room that continues this one after an upgrade, or null. Upgraded rooms usually allow no more messages;
    /// <see cref="JoinReplacementRoomAsync"/> joins the new room. Changes come as <see cref="RoomChange.Replaced"/>.
    /// </summary>
    public MatrixId? ReplacementRoomId { get; internal set; }

    /// <summary>
    /// Whether the room was upgraded and the user joined the new room. <see cref="MatrixClient.Rooms"/> leaves such rooms
    /// out. Changes come as <see cref="RoomChange.Replaced"/>.
    /// </summary>
    public bool IsReplaced { get; internal set; }

    /// <summary>
    /// The room's newest message the client holds, for room lists. Thread replies count, deleted messages too
    /// (<see cref="Message.IsDeleted"/>). Null if the sync brought no message for the room yet. Doesn't ask the server.
    /// </summary>
    public Message? LatestMessage
    {
        get
        {
            lock (TimelineLock)
                return Cache.TakeOlder(null, 1).FirstOrDefault();
        }
    }

    private readonly SemaphoreSlim _memberLoad = new(1, 1);
    private volatile bool _allMembersLoaded;

    internal TimelineCache Cache { get; }

    internal ReadState ReadState { get; } = new();

    /// <summary>
    /// Messages since the user's read receipt that notify under the user's push rules, counted by the server. In a room
    /// set to mentions only, other messages don't count; <see cref="HasUnread"/> covers them.
    /// </summary>
    public int NotificationCount
    {
        get
        {
            lock (TimelineLock)
                return ReadState.NotificationCount;
        }
    }

    /// <summary>
    /// Messages since the user's read receipt that mention the user, the whole room or one of the user's keywords,
    /// counted by the server. In encrypted rooms the server can't see mentions.
    /// </summary>
    public int MentionCount
    {
        get
        {
            lock (TimelineLock)
                return ReadState.MentionCount;
        }
    }

    /// <summary>
    /// Whether someone else wrote since the user's read receipt or the user's own last event, also in rooms that don't
    /// notify, or any thread has unread notifications. Room lists show such rooms in bold.
    /// </summary>
    public bool HasUnread
    {
        get
        {
            lock (TimelineLock)
                return ReadState.HasUnread;
        }
    }

    /// <summary>
    /// Server-counted unread notifications per thread, keyed by thread root event ID (only threads with non-zero counts).
    /// Populated from <c>/sync</c> without extra requests. Changes come as <see cref="RoomChange.Unread"/>.
    /// </summary>
    public IReadOnlyDictionary<string, UnreadCount> ThreadUnreadCounts
    {
        get
        {
            lock (TimelineLock)
                return ReadState.ThreadUnreadCounts;
        }
    }

    /// <summary>Returns the unread notification and mention counts for one thread, or <see cref="UnreadCount.Zero"/>.</summary>
    public UnreadCount GetThreadUnreadCount(string threadRootId)
    {
        ArgumentException.ThrowIfNullOrEmpty(threadRootId);
        lock (TimelineLock)
            return ReadState.ThreadUnreadCounts.GetValueOrDefault(threadRootId) ?? UnreadCount.Zero;
    }

    internal int ThreadUnreadVersion
    {
        get
        {
            lock (TimelineLock)
                return ReadState.ThreadUnreadVersion;
        }
    }

    /// <summary>Serialises the sync with history walks and guards <see cref="Cache"/>.</summary>
    internal Lock TimelineLock { get; } = new();

    public RoomEncryption? Encryption { get; internal set; }
    internal bool HasEncryptionState { get; set; }

    /// <summary>
    /// Whether encryption has been observed, even if its algorithm is unknown or
    /// its state was cleared. False does not establish safety before room state is synced.
    /// </summary>
    public bool IsEncrypted => HasEncryptionState || Encryption != null;

    /// <summary>
    /// Whether the current user's m.direct account data lists this room as a direct chat. Changes come as
    /// <see cref="RoomChange.Direct"/>.
    /// </summary>
    public bool IsDirect { get; internal set; }

    /// <summary>
    /// The user our m.direct data associates with this room, or null if there is no unique user.
    /// This account data doesn't establish who is currently in the room.
    /// </summary>
    public MatrixId? DirectUserId { get; internal set; }

    /// <summary>
    /// Whether this room is a space (<c>m.space</c>): a room that groups other rooms and subspaces and has no messages.
    /// Spaces appear in <see cref="MatrixClient.Spaces"/> instead of <see cref="MatrixClient.Rooms"/>.
    /// </summary>
    public bool IsSpace { get; internal set; }

    /// <summary>
    /// The joined spaces that list this room or subspace, in the order of <see cref="MatrixClient.Spaces"/>. Empty for
    /// rooms in no space and for root spaces. Only the space's own list counts; a room naming a parent space is not enough.
    /// Changes come as <see cref="RoomChange.Spaces"/>.
    /// </summary>
    public IReadOnlyList<Room> Spaces
    {
        get => Volatile.Read(ref field);
        internal set => Volatile.Write(ref field, value);
    } = [];

    /// <summary>
    /// For a space, the joined chat rooms it directly lists, in the order the space sets. Empty on ordinary rooms and for
    /// rooms the user hasn't joined yet; use <see cref="BrowseSpaceAsync"/> to discover unjoined rooms. Changes come as
    /// <see cref="RoomChange.Children"/>.
    /// </summary>
    public IReadOnlyList<Room> ChildRooms
    {
        get => Volatile.Read(ref field);
        internal set => Volatile.Write(ref field, value);
    } = [];

    /// <summary>
    /// For a space, the joined subspaces it directly lists, in the order the space sets. Empty on ordinary rooms. Changes
    /// come as <see cref="RoomChange.Children"/>.
    /// </summary>
    public IReadOnlyList<Room> Subspaces
    {
        get => Volatile.Read(ref field);
        internal set => Volatile.Write(ref field, value);
    } = [];

    /// <summary>
    /// Whether the user marked the room as favourite or low priority, from the m.favourite and m.lowpriority tags in its
    /// m.tag room account data. A room with both tags counts as favourite. Changes come as <see cref="RoomChange.Priority"/>.
    /// </summary>
    public RoomPriority Priority => HasFavouriteTag ? RoomPriority.Favourite : HasLowPriorityTag ? RoomPriority.Low : RoomPriority.Normal;

    /// <summary>
    /// Which messages of the room notify the user, as set in any Matrix app. Changes come as
    /// <see cref="NotificationSettingsChanged"/>.
    /// </summary>
    public RoomNotificationMode NotificationMode => Client.PushRules.GetRoomMode(RoomId.Full);

    /// <summary>
    /// What <see cref="RoomNotificationMode.Default"/> means here, <see cref="RoomNotificationMode.AllMessages"/> or
    /// <see cref="RoomNotificationMode.MentionsOnly"/>. The account has one default for rooms with two members and one
    /// for larger rooms. By default all messages notify in both; with a sound only in rooms with two members.
    /// </summary>
    public RoomNotificationMode DefaultNotificationMode => Client.PushRules.GetDefaultMode(IsEncrypted, JoinedMemberCount == 2);

    internal bool HasFavouriteTag { get; set; }
    internal bool HasLowPriorityTag { get; set; }
    /// <summary>
    /// Whether the server tagged this room with <c>m.server_notice</c> as the user's server notices room.
    /// Pinned <see cref="MessageKind.ServerNotice"/> messages here are active notices from the server.
    /// </summary>
    public bool IsServerNoticeRoom { get; internal set; }

    /// <summary>Where the user sorted this space in their space list, from m.space_order room account data. Null if unset or invalid.</summary>
    internal string? SpaceOrder { get; set; }

    /// <summary>
    /// The room's power levels. Changes come as <see cref="RoomChange.PowerLevels"/>, also for <see cref="Permissions"/>
    /// and <see cref="RoomUser.Role"/>.
    /// </summary>
    public RoomPowerLevels PowerLevels
    {
        get
        {
            var state = StateEvents;
            var source = state.GetValueOrDefault(("m.room.power_levels", ""));
            var create = state.GetValueOrDefault(("m.room.create", ""));
            if (_powerLevels is { } cached && cached.Source == source && cached.Create == create)
                return cached.Value;
            var powerLevels = RoomPowerLevels.Read(source, create);
            _powerLevels = new(source, create, powerLevels);
            return powerLevels;
        }
    }

    private volatile PowerLevelsCache? _powerLevels;
    private sealed record PowerLevelsCache(RoomStateEvent? Source, RoomStateEvent? Create, RoomPowerLevels Value);

    /// <summary>
    /// Which messages new members can read. Rooms without a setting, or with one RSMatrix doesn't know, count as
    /// <see cref="HistoryVisibility.Shared"/>, as the server treats them. Changes come as <see cref="RoomChange.HistoryVisibility"/>.
    /// </summary>
    public HistoryVisibility HistoryVisibility
        => StateEvents.GetValueOrDefault(("m.room.history_visibility", "")) is { } e &&
            e.Content.ValueKind == JsonValueKind.Object &&
            e.Content.TryGetProperty("history_visibility", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() switch
            {
                "invited" => HistoryVisibility.Invited,
                "joined" => HistoryVisibility.Joined,
                "world_readable" => HistoryVisibility.WorldReadable,
                _ => HistoryVisibility.Shared,
            }
            : HistoryVisibility.Shared;

    /// <summary>The room's version from <c>m.room.create</c>, defaulting to <c>"1"</c> when omitted.</summary>
    public string RoomVersion
        => StateEvents.GetValueOrDefault(("m.room.create", "")) is { } e &&
            e.Content.ValueKind == JsonValueKind.Object &&
            e.Content.TryGetProperty("room_version", out var value) && value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrEmpty(value.GetString())
            ? value.GetString()!
            : "1";

    /// <summary>Who can join the room, from m.room.join_rules. Changes come as <see cref="RoomChange.JoinRule"/>.</summary>
    public JoinRule JoinRule
        => StateEvents.GetValueOrDefault(("m.room.join_rules", "")) is { } e &&
            e.Content.ValueKind == JsonValueKind.Object &&
            e.Content.TryGetProperty("join_rule", out var value) && value.ValueKind == JsonValueKind.String
            ? JoinRuleHelper.Parse(value.GetString())
            : JoinRule.Invite;

    /// <summary>
    /// For <see cref="JoinRule.Restricted"/> and <see cref="JoinRule.KnockRestricted"/> rooms, the rooms or spaces whose
    /// members may join directly. Empty otherwise. Changes come as <see cref="RoomChange.JoinRule"/>.
    /// </summary>
    public IReadOnlyList<MatrixId> AllowedRoomIds => ReadAllowedRoomIds(StateEvents.GetValueOrDefault(("m.room.join_rules", "")));

    private static IReadOnlyList<MatrixId> ReadAllowedRoomIds(RoomStateEvent? stateEvent)
    {
        if (stateEvent?.Content is not { ValueKind: JsonValueKind.Object } content ||
            !content.TryGetProperty("allow", out var allow) || allow.ValueKind != JsonValueKind.Array)
            return [];
        var ids = new List<MatrixId>();
        foreach (var entry in allow.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() == "m.room_membership"
                && entry.TryGetProperty("room_id", out var roomIdValue) && roomIdValue.ValueKind == JsonValueKind.String
                && Models.RoomId.TryParse(roomIdValue.GetString(), out var id) && id != null
                && !ids.Contains(id))
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// Event IDs pinned in this room, in the order of <c>m.room.pinned_events</c> (oldest pinned first, newest last).
    /// Load the messages with <see cref="GetMessageAsync"/>. Changes come as <see cref="RoomChange.PinnedMessages"/>.
    /// </summary>
    public IReadOnlyList<string> PinnedMessageIds
    {
        get
        {
            var source = StateEvents.GetValueOrDefault(("m.room.pinned_events", ""));
            if (_pinnedMessages is { } cached && cached.Source == source)
                return cached.Ids;
            var ids = ReadPinnedMessageIds(source);
            _pinnedMessages = new(source, ids);
            return ids;
        }
    }

    private volatile PinnedMessagesCache? _pinnedMessages;
    private sealed record PinnedMessagesCache(RoomStateEvent? Source, ImmutableArray<string> Ids);

    private static ImmutableArray<string> ReadPinnedMessageIds(RoomStateEvent? stateEvent)
    {
        if (stateEvent?.Content is not { ValueKind: JsonValueKind.Object } content ||
            !content.TryGetProperty("pinned", out var pinned) || pinned.ValueKind != JsonValueKind.Array)
            return [];
        var builder = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in pinned.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } id && seen.Add(id))
                builder.Add(id);
        }
        return builder.ToImmutable();
    }

    /// <summary>What the current user may do in the room under its <see cref="PowerLevels"/>.</summary>
    public RoomPermissions Permissions => PowerLevels.GetPermissions(Client.CurrentUser.UserId, IsEncrypted);

    /// <summary>Other members who are typing right now, as the server reported last. Empty without <see cref="OptionalUpdates.Typing"/>.</summary>
    public IReadOnlyList<RoomUser> TypingUsers
    {
        get => Volatile.Read(ref field);
        internal set => Volatile.Write(ref field, value);
    } = [];

    /// <summary>
    /// Other members' read receipts in the main timeline, the newest one per user. Empty without
    /// <see cref="OptionalUpdates.Receipts"/>.
    /// </summary>
    public IReadOnlyList<ReadReceipt> ReadReceipts
    {
        get => Volatile.Read(ref field);
        internal set => Volatile.Write(ref field, value);
    } = [];

    internal volatile ImmutableDictionary<string, IReadOnlyList<ReadReceipt>> ThreadReadReceiptsByThread
        = ImmutableDictionary<string, IReadOnlyList<ReadReceipt>>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>
    /// Other members' read receipts per thread, keyed by thread root event ID. Empty without
    /// <see cref="OptionalUpdates.Receipts"/>. Changes come as <see cref="RoomChange.Receipts"/>.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ReadReceipt>> ThreadReadReceipts => ThreadReadReceiptsByThread;

    /// <summary>
    /// Other members' read receipts inside a thread, the newest one per user. Empty without
    /// <see cref="OptionalUpdates.Receipts"/>. Changes come as <see cref="RoomChange.Receipts"/>.
    /// </summary>
    public IReadOnlyList<ReadReceipt> GetThreadReadReceipts(string threadRootId)
    {
        ArgumentException.ThrowIfNullOrEmpty(threadRootId);
        return ThreadReadReceiptsByThread.GetValueOrDefault(threadRootId) ?? [];
    }

    private static readonly TimeSpan TypingTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TypingResendInterval = TimeSpan.FromSeconds(3);
    private long? _typingSentAt;

    internal TimeProvider Time { get; set; } = TimeProvider.System;

    private void EnsureNotSpace()
    {
        if (IsSpace)
            throw new NotSupportedException("Spaces don't have messages.");
    }

    private void EnsureSpace()
    {
        if (!IsSpace)
            throw new NotSupportedException("This room is not a space.");
    }

    /// <summary>
    /// Tells the room whether the user is typing. Call it on every change of the input: typing ends by itself four
    /// seconds after the last call with true, and calls that change nothing for the server send no request. Stop it
    /// after sending the message or when the input is cleared.
    /// </summary>
    public Task SetTypingAsync(bool isTyping, CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        var now = Time.GetTimestamp();
        var sentAt = _typingSentAt;
        if (isTyping)
        {
            if (sentAt is { } started && Time.GetElapsedTime(started, now) < TypingResendInterval)
                return Task.CompletedTask;
            _typingSentAt = now;
        }
        else
        {
            _typingSentAt = null;
            if (sentAt is not { } started || Time.GetElapsedTime(started, now) >= TypingTimeout)
                return Task.CompletedTask;
        }
        return MatrixHelper.PutTypingAsync(Client.HttpClientParameters, RoomId, Client.CurrentUser.UserId, isTyping,
            TypingTimeout, cancellationToken);
    }

    /// <summary>
    /// Sends a message to the room.
    /// </summary>
    /// <param name="body">The plain text, also shown by clients that don't render <paramref name="html"/>.</param>
    /// <param name="html">An HTML version of the body.</param>
    /// <param name="notice">Sends an m.notice, which the spec recommends for bots: other bots don't answer notices.</param>
    /// <param name="replyToId">The message this one replies to, shown as a quote.</param>
    /// <param name="threadRootId">The first message of the thread to send to, or null for the main timeline.</param>
    /// <param name="mentions">Users to notify.</param>
    /// <param name="transactionId">
    /// An ID the server reports back as <see cref="Message.TransactionId"/>, so the app recognizes its message when the sync
    /// delivers it before this call returns. Unique per device, like <c>Guid.NewGuid().ToString("N")</c>; a reused ID
    /// makes the server answer with the earlier message instead of sending. The client makes one when null.
    /// </param>
    /// <returns>The event ID of the sent message</returns>
    /// <remarks>
    /// New messages of a room reach the server in the order of the calls; each waits until the earlier ones finished.
    /// A failed send throws and doesn't hold back the ones after it.
    /// </remarks>
    public Task<string> SendMessageAsync(string body, string? html = null, bool notice = false, string? replyToId = null,
        string? threadRootId = null, IReadOnlyList<MatrixId>? mentions = null, string? transactionId = null,
        CancellationToken cancellationToken = default)
        => SendMessageInternalAsync(notice ? "m.notice" : "m.text", body, html, replyToId, mentions, threadRootId,
            FindThreadFallbackId(threadRootId), cancellationToken, transactionId);

    internal async Task<string> SendMessageInternalAsync(string msgType, string body, string? html,
        string? replyToId, IReadOnlyList<MatrixId>? mentions, string? threadRootId, string? threadFallbackId, CancellationToken cancellationToken,
        string? transactionId = null)
    {
        EnsureNotSpace();
        ArgumentException.ThrowIfNullOrEmpty(body);
        MatrixId.RequireKind(mentions, IdKind.User);
        var content = new RoomMessageContent
        {
            MsgType = msgType,
            Body = body,
            Mentions = ToMentions(mentions),
            RelatesTo = CreateRelatesTo(replyToId, threadRootId, threadFallbackId),
        };
        if (html != null)
        {
            content.Format = HtmlFormat;
            content.FormattedBody = html;
        }
        using var turn = _sendQueue.Enter();
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await SendRoomEventAsync("m.room.message", content, cancellationToken, transactionId).ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads an image and sends it. The SDK doesn't change images: scale them down before, if needed.
    /// In encrypted rooms, the image and its thumbnail are encrypted before they leave the client.
    /// </summary>
    /// <param name="content">The image, read from its current position. The stream stays open.</param>
    /// <param name="mimeType">The image's type, like image/jpeg.</param>
    /// <param name="fileName">The name others see and save it as.</param>
    /// <param name="width">The width in pixels, so others can make room for the image before it loads.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="thumbnail">
    /// A smaller version, about 800×600. Servers make their own for unencrypted rooms; in encrypted rooms it's the only
    /// preview others get.
    /// </param>
    /// <param name="caption">Plain text shown with the image.</param>
    /// <param name="replyToId">The message this one replies to.</param>
    /// <param name="threadRootId">The first message of the thread to send to, or null for the main timeline.</param>
    /// <param name="transactionId">See <see cref="SendMessageAsync"/>.</param>
    /// <returns>The event ID of the sent message</returns>
    /// <exception cref="MatrixResponseException">M_TOO_LARGE: the image is over <see cref="MatrixClient.MaxUploadSize"/>.</exception>
    public Task<string> SendImageAsync(Stream content, string mimeType, string fileName, int? width = null, int? height = null,
        ThumbnailUpload? thumbnail = null, string? caption = null, string? replyToId = null, string? threadRootId = null,
        string? transactionId = null, CancellationToken cancellationToken = default)
        => SendAttachmentAsync("m.image", content, mimeType, fileName, width, height, thumbnail, caption, replyToId, threadRootId,
            transactionId, cancellationToken);

    /// <summary>
    /// Uploads a file and sends it. Use <see cref="SendImageAsync"/> for images, so others see them in the timeline.
    /// In encrypted rooms, the file is encrypted before it leaves the client.
    /// </summary>
    /// <param name="content">The file, read from its current position. The stream stays open.</param>
    /// <param name="mimeType">The file's type, like application/pdf, or application/octet-stream if unknown.</param>
    /// <param name="fileName">The name others see and save it as.</param>
    /// <param name="caption">Plain text shown with the file.</param>
    /// <param name="replyToId">The message this one replies to.</param>
    /// <param name="threadRootId">The first message of the thread to send to, or null for the main timeline.</param>
    /// <param name="transactionId">See <see cref="SendMessageAsync"/>.</param>
    /// <returns>The event ID of the sent message</returns>
    /// <exception cref="MatrixResponseException">M_TOO_LARGE: the file is over <see cref="MatrixClient.MaxUploadSize"/>.</exception>
    public Task<string> SendFileAsync(Stream content, string mimeType, string fileName, string? caption = null,
        string? replyToId = null, string? threadRootId = null, string? transactionId = null, CancellationToken cancellationToken = default)
        => SendAttachmentAsync("m.file", content, mimeType, fileName, null, null, null, caption, replyToId, threadRootId, transactionId,
            cancellationToken);

    private async Task<string> SendAttachmentAsync(string msgType, Stream content, string mimeType, string fileName, int? width, int? height,
        ThumbnailUpload? thumbnail, string? caption, string? replyToId, string? threadRootId, string? transactionId,
        CancellationToken cancellationToken)
    {
        EnsureNotSpace();
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrEmpty(mimeType);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        if (width is <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive.");
        if (height is <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), "Height must be positive.");
        if (thumbnail != null)
        {
            if (thumbnail.Content == null)
                throw new ArgumentException("Thumbnail content is required.", nameof(thumbnail));
            if (string.IsNullOrEmpty(thumbnail.MimeType))
                throw new ArgumentException("Thumbnail MIME type is required.", nameof(thumbnail));
            if (thumbnail.Width <= 0)
                throw new ArgumentOutOfRangeException(nameof(thumbnail), "Thumbnail width must be positive.");
            if (thumbnail.Height <= 0)
                throw new ArgumentOutOfRangeException(nameof(thumbnail), "Thumbnail height must be positive.");
        }
        var encrypt = FindRoomForEncryption() != null;
        // The upload starts right away; only the message waits for the earlier ones.
        using var turn = _sendQueue.Enter();
        var http = Client.HttpClientParameters;
        var (file, size) = await MediaHelper.UploadAsync(http, content, mimeType, fileName, encrypt, Client.MaxUploadSize, cancellationToken)
            .ConfigureAwait(false);
        var info = new MediaInfoContent { MimeType = mimeType, Size = size, Width = width, Height = height };
        if (thumbnail != null)
        {
            using var thumbnailContent = new MemoryStream(thumbnail.Content, writable: false);
            var (thumbnailFile, thumbnailSize) = await MediaHelper.UploadAsync(http, thumbnailContent, thumbnail.MimeType, null, encrypt,
                Client.MaxUploadSize, cancellationToken).ConfigureAwait(false);
            if (encrypt)
                info.ThumbnailFile = thumbnailFile.ToEncryptedFileContent();
            else
                info.ThumbnailUrl = thumbnailFile.Uri.ToString();
            info.ThumbnailInfo = new ThumbnailInfoContent
            {
                MimeType = thumbnail.MimeType, Size = thumbnailSize, Width = thumbnail.Width, Height = thumbnail.Height,
            };
        }

        // The body is the caption; without one, it's the file name, which clients show as a message without a caption.
        var messageContent = new RoomMessageContent
        {
            MsgType = msgType,
            Body = string.IsNullOrEmpty(caption) ? fileName : caption,
            FileName = fileName,
            Info = info,
            Mentions = ToMentions(null),
            RelatesTo = CreateRelatesTo(replyToId, threadRootId, FindThreadFallbackId(threadRootId)),
        };
        if (encrypt)
            messageContent.File = file.ToEncryptedFileContent();
        else
            messageContent.Url = file.Uri.ToString();
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await SendRoomEventAsync("m.room.message", messageContent, cancellationToken, transactionId).ConfigureAwait(false);
    }

    /// <summary>Clients without threads show a thread message as a reply to the thread's latest message.</summary>
    private string? FindThreadFallbackId(string? threadRootId)
    {
        if (threadRootId == null)
            return null;
        lock (TimelineLock)
            return Cache.FindLatestInThread(threadRootId)?.EventId ?? threadRootId;
    }

    private static RelatesTo? CreateRelatesTo(string? replyToId, string? threadRootId, string? threadFallbackId)
    {
        RelatesTo? relatesTo = null;
        if (threadRootId != null)
            relatesTo = new RelatesTo { RelType = "m.thread", EventId = threadRootId, IsFallingBack = replyToId == null };

        var inReplyTo = replyToId ?? (threadRootId != null ? threadFallbackId : null);
        if (inReplyTo != null)
        {
            relatesTo ??= new RelatesTo();
            relatesTo.InReplyTo = new InReplyTo { EventId = inReplyTo };
        }
        return relatesTo;
    }

    /// <summary>
    /// Edits a message we sent before. Clients without edit support show the new text with a "* " in front.
    /// A notice or emote stays one when the client has the message in memory.
    /// </summary>
    /// <returns>The event ID of the edit event</returns>
    public Task<string> EditMessageAsync(string originalEventId, string newBody, string? newHtml = null, IReadOnlyList<MatrixId>? mentions = null,
        CancellationToken cancellationToken = default)
    {
        Message? original;
        lock (TimelineLock)
            original = Cache.FindMessage(originalEventId) is { } entry ? Cache.Build(entry) : null;
        return original?.EditAsync(newBody, newHtml, mentions, cancellationToken)
            ?? EditMessageAsync(originalEventId, MessageKind.Text, newBody, newHtml, mentions, cancellationToken: cancellationToken);
    }

    /// <summary>Edits a message whose kind and mentions the caller knows, even before sync delivers it.</summary>
    /// <param name="mentions">All users mentioned in the new version.</param>
    /// <param name="previousMentions">Users mentioned in the previous version. Only newly mentioned users are notified. Null notifies everyone mentioned.</param>
    /// <returns>The event ID of the edit event</returns>
    public async Task<string> EditMessageAsync(string originalEventId, MessageKind kind, string newBody, string? newHtml = null,
        IReadOnlyList<MatrixId>? mentions = null, IReadOnlyList<MatrixId>? previousMentions = null, CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        ArgumentException.ThrowIfNullOrEmpty(originalEventId);
        ArgumentException.ThrowIfNullOrEmpty(newBody);
        MatrixId.RequireKind(mentions, IdKind.User);
        MatrixId.RequireKind(previousMentions, IdKind.User);
        if (kind == MessageKind.Sticker)
            throw new NotSupportedException("Stickers can't be edited.");
        if (kind is MessageKind.Image or MessageKind.File or MessageKind.Audio or MessageKind.Video)
            throw new NotSupportedException("Editing the caption of an attachment isn't supported yet.");
        var msgType = kind switch { MessageKind.Notice => "m.notice", MessageKind.Emote => "m.emote", _ => "m.text" };
        var newContent = new NewMessageContent { MsgType = msgType, Body = newBody, Mentions = ToMentions(mentions) };
        var content = new RoomMessageContent
        {
            MsgType = msgType,
            Body = $"* {newBody}",
            Mentions = ToMentions(previousMentions == null ? mentions : mentions?.Except(previousMentions).ToList()),
            NewContent = newContent,
            RelatesTo = new RelatesTo { RelType = "m.replace", EventId = originalEventId }
        };
        if (newHtml != null)
        {
            newContent.Format = content.Format = HtmlFormat;
            newContent.FormattedBody = newHtml;
            content.FormattedBody = $"* {newHtml}";
        }
        return await SendRoomEventAsync("m.room.message", content, cancellationToken).ConfigureAwait(false);
    }

    private const string HtmlFormat = "org.matrix.custom.html";

    /// <summary>
    /// The spec recommends m.mentions on every message, empty without mentions, so servers don't fall back to finding
    /// names in the body. Our own ID is left out, since a message can't notify its sender.
    /// </summary>
    private Mentions ToMentions(IReadOnlyList<MatrixId>? mentions)
    {
        var userIds = mentions?.Select(id => id.Full).Where(id => id != Client.CurrentUser.UserId.Full).Distinct(StringComparer.Ordinal).ToList();
        return new Mentions { UserIds = userIds is { Count: > 0 } ? userIds : null };
    }

    /// <summary>
    /// Sends a reaction (annotation) to the specified event.
    /// Per the Matrix spec (v1.7+), the key can be any string, though emoji are the typical use case.
    /// The server will reject duplicate reactions (same event type + key) from the same user
    /// with M_DUPLICATE_ANNOTATION. To change a reaction, redact the original and send a new one.
    /// </summary>
    /// <param name="eventId">The event ID to react to</param>
    /// <param name="key">The reaction key — any string, typically an emoji like 👍</param>
    /// <returns>The event ID of the sent reaction</returns>
    public async Task<string> SendReactionAsync(string eventId, string key, CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        ArgumentException.ThrowIfNullOrEmpty(eventId, nameof(eventId));
        ArgumentException.ThrowIfNullOrEmpty(key, nameof(key));
        var reaction = new ReactionContent
        {
            RelatesTo = new ReactionRelatesTo { RelType = "m.annotation", EventId = eventId, Key = key }
        };
        return await SendRoomEventAsync("m.reaction", reaction, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Invites a user to the room. The new member comes as <see cref="RoomChange.Members"/>.</summary>
    /// <param name="reason">Shown to the invited user.</param>
    public Task InviteAsync(MatrixId userId, string? reason = null, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        return MatrixHelper.PostMembershipActionAsync(Client.HttpClientParameters, RoomId, "invite", userId, reason, cancellationToken);
    }

    /// <summary>
    /// Removes a member from the room, or withdraws their invite. They can join again unless the room needs an invite.
    /// See <see cref="RoomPermissions.CanKick"/>. The change comes as <see cref="RoomChange.Members"/>.
    /// </summary>
    /// <param name="reason">Shown to the removed user.</param>
    public Task KickAsync(MatrixId userId, string? reason = null, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        return MatrixHelper.PostMembershipActionAsync(Client.HttpClientParameters, RoomId, "kick", userId, reason, cancellationToken);
    }

    /// <summary>
    /// Removes a user from the room and keeps them out until <see cref="UnbanAsync"/>. Works for people outside the
    /// room too. See <see cref="RoomPermissions.CanBan"/>. The change comes as <see cref="RoomChange.Members"/>.
    /// </summary>
    /// <param name="reason">Shown to the banned user and in <see cref="RoomBan.Reason"/>.</param>
    public Task BanAsync(MatrixId userId, string? reason = null, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        return MatrixHelper.PostMembershipActionAsync(Client.HttpClientParameters, RoomId, "ban", userId, reason, cancellationToken);
    }

    /// <summary>Lifts a ban, so the user can be invited or join again. See <see cref="RoomPermissions.CanUnban"/>.</summary>
    public Task UnbanAsync(MatrixId userId, string? reason = null, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        return MatrixHelper.PostMembershipActionAsync(Client.HttpClientParameters, RoomId, "unban", userId, reason, cancellationToken);
    }

    /// <summary>
    /// Set when someone else removed or banned the current user, so <see cref="IsJoined"/> became false. Null while
    /// joined and after leaving by themselves.
    /// </summary>
    public RoomRemoval? Removal { get; internal set; }

    /// <summary>
    /// Leaves and forgets the room, and returns once the sync has delivered the leave, so <see cref="IsJoined"/> is false
    /// by then. The room comes as <see cref="RoomChanged"/> like any other leave. Forgetting lets the server delete the
    /// room once every member forgot it; the user can't read its history any more, but can join again if allowed.
    /// </summary>
    public async Task LeaveAsync(CancellationToken cancellationToken = default)
    {
        await MatrixHelper.PostLeaveRoomAsync(Client.HttpClientParameters, RoomId, cancellationToken: cancellationToken).ConfigureAwait(false);
        // Forgetting can remove the room from sync before we see the leave.
        await Client.WaitForSyncAsync(() => !IsJoined, cancellationToken).ConfigureAwait(false);
        try
        {
            await MatrixHelper.PostForgetRoomAsync(Client.HttpClientParameters, RoomId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The leave went through, which is what the caller asked for.
            Client.Logger.LogWarning(ex, "Couldn't forget room {RoomId} after leaving it.", RoomId.Full);
        }
    }

    /// <summary>
    /// Joins the room that continues this one after an upgrade (<see cref="ReplacementRoomId"/>) and returns it once the
    /// sync has delivered it. This room then is <see cref="IsReplaced"/> and leaves <see cref="MatrixClient.Rooms"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The room wasn't upgraded.</exception>
    public Task<Room> JoinReplacementRoomAsync(CancellationToken cancellationToken = default)
    {
        var tombstone = StateEvents.GetValueOrDefault(("m.room.tombstone", ""));
        if (ReplacementRoomId is not { } replacementRoomId || tombstone == null)
            throw new InvalidOperationException($"Room {RoomId.Full} wasn't upgraded.");
        // The server of whoever upgraded the room is in the new room.
        IReadOnlyList<string> via = UserId.TryParse(tombstone.Sender, out var sender) ? [sender!.Domain.ToString()] : [];
        return Client.JoinAndWaitAsync(replacementRoomId, via, cancellationToken);
    }

    /// <summary>
    /// Marks the room as favourite or low priority, or neither, and returns once the sync has the change, so
    /// <see cref="Priority"/> holds the new value by then. Setting one removes the other, as other clients do.
    /// </summary>
    public async Task SetPriorityAsync(RoomPriority priority, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(priority))
            throw new ArgumentOutOfRangeException(nameof(priority));
        var (favourite, lowPriority) = (priority == RoomPriority.Favourite, priority == RoomPriority.Low);
        await SetTagAsync("m.favourite", favourite, HasFavouriteTag, cancellationToken).ConfigureAwait(false);
        await SetTagAsync("m.lowpriority", lowPriority, HasLowPriorityTag, cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => HasFavouriteTag == favourite && HasLowPriorityTag == lowPriority, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sets which messages of the room notify the user, for all their apps and devices. Returns once the sync has the change.
    /// </summary>
    public async Task SetNotificationModeAsync(RoomNotificationMode mode, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (NotificationMode == mode)
            return;
        await PushRules.SetRoomModeAsync(Client, RoomId.Full, mode, cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => NotificationMode == mode, cancellationToken).ConfigureAwait(false);
    }

    private Task SetTagAsync(string tag, bool isWanted, bool isSet, CancellationToken cancellationToken)
    {
        if (isWanted == isSet)
            return Task.CompletedTask;
        var userId = Client.CurrentUser.UserId;
        return isWanted
            ? MatrixHelper.PutRoomTagAsync(Client.HttpClientParameters, userId, RoomId, tag, cancellationToken)
            : MatrixHelper.DeleteRoomTagAsync(Client.HttpClientParameters, userId, RoomId, tag, cancellationToken);
    }

    /// <summary>
    /// Sets the room's name (<c>m.room.name</c>), or clears it when <paramref name="name"/> is null or blank.
    /// Needs <see cref="RoomPermissions.ChangeName"/>. Returns once the sync has the change.
    /// </summary>
    public async Task SetNameAsync(string? name, CancellationToken cancellationToken = default)
    {
        var expected = string.IsNullOrWhiteSpace(name) ? null : name;
        if (Name == expected)
            return;
        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.name", "",
            new JsonObject { ["name"] = expected ?? "" }, cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => Name == expected, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the room's topic (<c>m.room.topic</c>), or clears it when <paramref name="topic"/> is null or blank.
    /// Needs <see cref="RoomPermissions.ChangeTopic"/>. Returns once the sync has the change.
    /// </summary>
    public async Task SetTopicAsync(string? topic, CancellationToken cancellationToken = default)
    {
        var expected = string.IsNullOrWhiteSpace(topic) ? null : topic;
        if (Topic == expected)
            return;
        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.topic", "",
            new JsonObject { ["topic"] = expected ?? "" }, cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => Topic == expected, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads a picture and sets it as the room's avatar (<c>m.room.avatar</c>). The SDK doesn't resize images.
    /// Needs <see cref="RoomPermissions.ChangeAvatar"/>. Returns once the sync has the change.
    /// </summary>
    /// <exception cref="MatrixResponseException">M_TOO_LARGE: the picture is over <see cref="MatrixClient.MaxUploadSize"/>.</exception>
    public async Task SetAvatarAsync(Stream content, string mimeType, string? fileName = null, CancellationToken cancellationToken = default)
    {
        var (file, _) = await MediaHelper.UploadAsync(Client.HttpClientParameters, content, mimeType, fileName, encrypt: false,
            Client.MaxUploadSize, cancellationToken).ConfigureAwait(false);
        var url = file.Uri.ToString();
        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.avatar", "",
            new JsonObject { ["url"] = url }, cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => AvatarUrl == url, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the room's avatar (<c>m.room.avatar</c>). Needs <see cref="RoomPermissions.ChangeAvatar"/>.
    /// Returns once the sync has the change.
    /// </summary>
    public async Task RemoveAvatarAsync(CancellationToken cancellationToken = default)
    {
        if (AvatarUrl == null)
            return;
        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.avatar", "",
            new JsonObject(), cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => AvatarUrl == null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the room addresses maintained by the current user's homeserver for this room.</summary>
    public async Task<IReadOnlyList<MatrixId>> GetLocalAliasesAsync(CancellationToken cancellationToken = default)
    {
        var response = await MatrixHelper.GetLocalAliasesAsync(Client.HttpClientParameters, RoomId, cancellationToken).ConfigureAwait(false);
        return response.Aliases?
            .Select(a => RoomAlias.TryParse(a, out var id) ? id : null)
            .Where(id => id != null)
            .Select(id => id!)
            .ToList() ?? [];
    }

    /// <summary>
    /// Creates a new local room address on the current user's homeserver pointing at this room, and returns it.
    /// </summary>
    /// <param name="localpart">The address without # and server, like "design" for #design:example.org.</param>
    public async Task<MatrixId> AddAliasAsync(string localpart, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(localpart) || localpart.IndexOfAny(['#', ':']) >= 0)
            throw new ArgumentException("Pass the address without # and server, like \"design\".", nameof(localpart));
        if (!RoomAlias.TryParse($"#{localpart}:{Client.CurrentUser.UserId.Domain}", out var alias) || alias == null)
            throw new ArgumentException("The address isn't a valid Matrix room alias.", nameof(localpart));
        await MatrixHelper.PutRoomAliasAsync(Client.HttpClientParameters, alias, RoomId, cancellationToken).ConfigureAwait(false);
        return alias;
    }

    /// <summary>Removes a room address from the directory on the current user's homeserver.</summary>
    public Task RemoveAliasAsync(MatrixId alias, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alias);
        if (alias.Kind != IdKind.RoomAlias)
            throw new ArgumentException("Expected a room alias starting with #.", nameof(alias));
        return MatrixHelper.DeleteRoomAliasAsync(Client.HttpClientParameters, alias, cancellationToken);
    }

    /// <summary>
    /// Sets the room's canonical address and optional alternative addresses (<c>m.room.canonical_alias</c>).
    /// Pass null for <paramref name="alias"/> to clear the canonical address; omitted or empty <paramref name="altAliases"/>
    /// clears alternative addresses. Needs <see cref="RoomPermissions.ChangeCanonicalAlias"/>. Returns once the sync has the change.
    /// </summary>
    public async Task SetCanonicalAliasAsync(MatrixId? alias, IReadOnlyList<MatrixId>? altAliases = null,
        CancellationToken cancellationToken = default)
    {
        if (alias != null && alias.Kind != IdKind.RoomAlias)
            throw new ArgumentException("Expected a room alias starting with #.", nameof(alias));
        List<MatrixId> expectedAlt = [];
        if (altAliases != null)
        {
            foreach (var alt in altAliases)
            {
                ArgumentNullException.ThrowIfNull(alt, nameof(altAliases));
                if (alt.Kind != IdKind.RoomAlias)
                    throw new ArgumentException("Expected room aliases starting with #.", nameof(altAliases));
                if (!expectedAlt.Contains(alt))
                    expectedAlt.Add(alt);
            }
        }
        if (Equals(CanonicalAlias, alias) && AltAliases.SequenceEqual(expectedAlt))
            return;

        JsonObject content = [];
        if (alias != null)
            content["alias"] = alias.Full;
        if (expectedAlt.Count > 0)
            content["alt_aliases"] = new JsonArray([.. expectedAlt.Select(a => (JsonNode)a.Full)]);
        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.canonical_alias", "", content, cancellationToken)
            .ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => Equals(CanonicalAlias, alias) && AltAliases.SequenceEqual(expectedAlt), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Returns whether this room is listed in the current user's homeserver's public room directory.</summary>
    public async Task<bool> IsListedInDirectoryAsync(CancellationToken cancellationToken = default)
    {
        var response = await MatrixHelper.GetDirectoryVisibilityAsync(Client.HttpClientParameters, RoomId, cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(response.Visibility, "public", StringComparison.Ordinal);
    }

    /// <summary>Publishes or removes this room from the current user's homeserver's public room directory.</summary>
    public Task SetListedInDirectoryAsync(bool listed, CancellationToken cancellationToken = default)
        => MatrixHelper.PutDirectoryVisibilityAsync(Client.HttpClientParameters, RoomId, listed, cancellationToken);

    /// <summary>
    /// Upgrades the room to a new room version and returns the replacement room once the sync has delivered it and
    /// marked this room as <see cref="IsReplaced"/>. Needs <see cref="RoomPermissions.Upgrade"/>.
    /// </summary>
    public async Task<Room> UpgradeAsync(string newVersion, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newVersion);
        var response = await MatrixHelper.PostUpgradeRoomAsync(Client.HttpClientParameters, RoomId, newVersion, cancellationToken)
            .ConfigureAwait(false);
        if (!Models.RoomId.TryParse(response.ReplacementRoom, out var replacementId) || replacementId == null)
            throw new InvalidOperationException($"The server upgraded the room to an invalid room ID: {response.ReplacementRoom}");
        await Client.WaitForSyncAsync(
            () => Client.KnownRooms.TryGetValue(replacementId.Full, out var replacement) && replacement.IsJoined && IsReplaced,
            cancellationToken).ConfigureAwait(false);
        return Client.KnownRooms[replacementId.Full];
    }

    /// <summary>
    /// Turns on end-to-end encryption for this room by sending <c>m.room.encryption</c>. Encryption can never be turned
    /// off afterwards. Needs <see cref="RoomPermissions.EnableEncryption"/>. Returns once the sync has the change; does
    /// nothing when the room is already encrypted.
    /// </summary>
    /// <exception cref="NotSupportedException">This room is a space, or this client has encryption off.</exception>
    /// <exception cref="InvalidOperationException">This device isn't verified yet.</exception>
    public async Task EnableEncryptionAsync(CancellationToken cancellationToken = default)
    {
        if (IsSpace)
            throw new NotSupportedException("Spaces can't be encrypted.");
        if (Client.Encryption == null)
            throw new NotSupportedException("This client has encryption off, so it can't enable encryption.");
        if (Client.EncryptionState != EncryptionState.Operational)
            throw new InvalidOperationException("This device isn't verified yet, so it can't enable encryption.");
        if (IsEncrypted)
            return;
        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.encryption", "",
            new JsonObject { ["algorithm"] = EncryptionEngine.MegolmAlgorithm }, cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => IsEncrypted, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets which messages new members can read; older messages keep the setting they were sent with. Needs
    /// <see cref="RoomPermissions.ChangeHistoryVisibility"/>. Returns once the sync has the change.
    /// </summary>
    public async Task SetHistoryVisibilityAsync(HistoryVisibility visibility, CancellationToken cancellationToken = default)
    {
        var value = visibility switch
        {
            HistoryVisibility.Shared => "shared",
            HistoryVisibility.Invited => "invited",
            HistoryVisibility.Joined => "joined",
            HistoryVisibility.WorldReadable => "world_readable",
            _ => throw new ArgumentOutOfRangeException(nameof(visibility)),
        };
        if (HistoryVisibility == visibility)
            return;
        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.history_visibility", "",
            new JsonObject { ["history_visibility"] = value }, cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => HistoryVisibility == visibility, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets who can join the room (<see cref="JoinRule.Public"/>, <see cref="JoinRule.Invite"/> or <see cref="JoinRule.Knock"/>).
    /// For restricted rules, use <see cref="SetJoinRuleAsync(JoinRule, IReadOnlyList{MatrixId}, CancellationToken)"/>.
    /// Needs <see cref="RoomPermissions.ChangeJoinRules"/>. Returns once the sync has the change.
    /// </summary>
    public Task SetJoinRuleAsync(JoinRule joinRule, CancellationToken cancellationToken = default)
        => SetJoinRuleCoreAsync(joinRule, allowedRoomIds: null, cancellationToken);

    /// <summary>
    /// Sets who can join the room, with the rooms or spaces whose members may join directly for
    /// <see cref="JoinRule.Restricted"/> and <see cref="JoinRule.KnockRestricted"/>.
    /// Needs <see cref="RoomPermissions.ChangeJoinRules"/>. Returns once the sync has the change.
    /// </summary>
    public Task SetJoinRuleAsync(JoinRule joinRule, IReadOnlyList<MatrixId> allowedRoomIds,
        CancellationToken cancellationToken = default)
        => SetJoinRuleCoreAsync(joinRule, allowedRoomIds, cancellationToken);

    private async Task SetJoinRuleCoreAsync(JoinRule joinRule, IReadOnlyList<MatrixId>? allowedRoomIds,
        CancellationToken cancellationToken)
    {
        var allowed = ValidateJoinRule(joinRule, allowedRoomIds);
        if (JoinRule == joinRule && AllowedRoomIds.SequenceEqual(allowed))
            return;
        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.join_rules", "",
            BuildJoinRuleContent(joinRule, allowed), cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => JoinRule == joinRule && AllowedRoomIds.SequenceEqual(allowed),
            cancellationToken).ConfigureAwait(false);
    }

    internal static List<MatrixId> ValidateJoinRule(JoinRule joinRule, IReadOnlyList<MatrixId>? allowedRoomIds)
    {
        if (!Enum.IsDefined(joinRule))
            throw new ArgumentOutOfRangeException(nameof(joinRule));
        if (joinRule is not (JoinRule.Restricted or JoinRule.KnockRestricted))
            return [];
        if (allowedRoomIds is not { Count: > 0 })
            throw new ArgumentException("Restricted join rules require at least one allowed room or space ID.", nameof(allowedRoomIds));
        var list = new List<MatrixId>(allowedRoomIds.Count);
        foreach (var id in allowedRoomIds)
        {
            if (id == null || id.Kind != IdKind.Room)
                throw new ArgumentException("Allowed entries must be room IDs starting with '!'.", nameof(allowedRoomIds));
            if (!list.Contains(id))
                list.Add(id);
        }
        return list;
    }

    internal static JsonObject BuildJoinRuleContent(JoinRule joinRule, IReadOnlyList<MatrixId> allowedRoomIds)
    {
        var content = new JsonObject { ["join_rule"] = JoinRuleHelper.ToProtocolValue(joinRule) };
        if (allowedRoomIds.Count > 0)
        {
            var allow = new JsonArray();
            foreach (var id in allowedRoomIds)
                allow.Add(new JsonObject { ["type"] = "m.room_membership", ["room_id"] = id.Full });
            content["allow"] = allow;
        }
        return content;
    }

    /// <summary>
    /// Adds a room or subspace to this space by writing <c>m.space.child</c> (and <c>m.space.parent</c> in the child when
    /// joined and allowed). Needs <see cref="RoomPermissions.ManageSpaceChildren"/>. Returns once the sync has the change.
    /// </summary>
    /// <param name="childRoomId">The room ID of the room or subspace to add.</param>
    /// <param name="suggested">Marks the child as suggested when users browse or join the space.</param>
    /// <param name="order">Optional sort key: up to 50 printable ASCII characters (<c>0x20</c>–<c>0x7E</c>).</param>
    public async Task AddChildAsync(MatrixId childRoomId, bool suggested = false, string? order = null,
        CancellationToken cancellationToken = default)
    {
        EnsureSpace();
        ArgumentNullException.ThrowIfNull(childRoomId);
        if (childRoomId.Kind != IdKind.Room)
            throw new ArgumentException("Pass a room ID starting with '!'.", nameof(childRoomId));
        if (childRoomId.Equals(RoomId))
            throw new ArgumentException("A space can't be a child of itself.", nameof(childRoomId));
        if (order != null && (order.Length > 50 || order.Any(c => c is < '\x20' or > '\x7E')))
            throw new ArgumentException("Order must be at most 50 printable ASCII characters.", nameof(order));

        var via = CollectViaServers(childRoomId);
        var content = new JsonObject { ["via"] = new JsonArray([.. via.Select(server => (JsonNode)server)]) };
        if (suggested)
            content["suggested"] = true;
        if (order != null)
            content["order"] = order;

        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.space.child", childRoomId.Full,
            content, cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => MatchesChildState(childRoomId.Full, suggested, order), cancellationToken)
            .ConfigureAwait(false);

        if (Client.KnownRooms.TryGetValue(childRoomId.Full, out var childRoom) && childRoom.IsJoined
            && childRoom.PowerLevels.CanSendState(Client.CurrentUser.UserId, "m.space.parent"))
        {
            var parentContent = new JsonObject
            {
                ["via"] = new JsonArray([.. CollectViaServers(RoomId).Select(server => (JsonNode)server)]),
            };
            try
            {
                await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, childRoomId, "m.space.parent", RoomId.Full,
                    parentContent, cancellationToken).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex)
            {
                Client.Logger.LogWarning(ex, "Couldn't write m.space.parent in {ChildRoomId} for space {SpaceId}.",
                    childRoomId.Full, RoomId.Full);
            }
        }
    }

    /// <summary>
    /// Removes a room or subspace from this space by clearing <c>m.space.child</c> (and <c>m.space.parent</c> in the child
    /// when joined and allowed). Needs <see cref="RoomPermissions.ManageSpaceChildren"/>. Returns once the sync has the change.
    /// </summary>
    public async Task RemoveChildAsync(MatrixId childRoomId, CancellationToken cancellationToken = default)
    {
        EnsureSpace();
        ArgumentNullException.ThrowIfNull(childRoomId);
        if (childRoomId.Kind != IdKind.Room)
            throw new ArgumentException("Pass a room ID starting with '!'.", nameof(childRoomId));

        await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.space.child", childRoomId.Full,
            new JsonObject(), cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => !HasActiveChild(childRoomId.Full), cancellationToken).ConfigureAwait(false);

        if (Client.KnownRooms.TryGetValue(childRoomId.Full, out var childRoom) && childRoom.IsJoined
            && childRoom.StateEvents.TryGetValue(("m.space.parent", RoomId.Full), out var parentEvent)
            && SpaceDirectoryPage.ReadVia(parentEvent.Content).Count > 0
            && childRoom.PowerLevels.CanSendState(Client.CurrentUser.UserId, "m.space.parent"))
        {
            try
            {
                await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, childRoomId, "m.space.parent", RoomId.Full,
                    new JsonObject(), cancellationToken).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex)
            {
                Client.Logger.LogWarning(ex, "Couldn't clear m.space.parent in {ChildRoomId} for space {SpaceId}.",
                    childRoomId.Full, RoomId.Full);
            }
        }
    }

    /// <summary>
    /// Queries the server for rooms and subspaces listed in this space, including ones the user hasn't joined yet.
    /// To list only rooms you're already in without a server call, use <see cref="ChildRooms"/> and <see cref="Subspaces"/>.
    /// </summary>
    public Task<SpaceDirectoryPage> BrowseSpaceAsync(int? maxDepth = null, bool suggestedOnly = false, int limit = 20,
        CancellationToken cancellationToken = default)
    {
        EnsureSpace();
        return Client.BrowseSpaceAsync(RoomId, maxDepth, suggestedOnly, limit, cancellationToken);
    }

    private List<string> CollectViaServers(MatrixId targetRoomId)
    {
        var servers = new List<string>();
        void Add(ReadOnlySpan<char> server)
        {
            if (server.IsEmpty || servers.Count >= 3)
                return;
            var text = server.ToString();
            if (!servers.Contains(text, StringComparer.Ordinal))
                servers.Add(text);
        }

        Add(Client.CurrentUser.UserId.Domain);
        if (Client.KnownRooms.TryGetValue(targetRoomId.Full, out var target))
        {
            foreach (var member in target.Users.Values)
            {
                if (member.Membership == Membership.Join)
                    Add(member.User.UserId.Domain);
            }
        }
        Add(targetRoomId.Domain);
        return servers;
    }

    private bool HasActiveChild(string childRoomId)
        => StateEvents.TryGetValue(("m.space.child", childRoomId), out var ev)
            && SpaceDirectoryPage.ReadVia(ev.Content).Count > 0;

    private bool MatchesChildState(string childRoomId, bool suggested, string? order)
    {
        if (!StateEvents.TryGetValue(("m.space.child", childRoomId), out var ev)
            || SpaceDirectoryPage.ReadVia(ev.Content).Count == 0)
            return false;
        var evSuggested = ev.Content.TryGetProperty("suggested", out var suggestedVal) && suggestedVal.ValueKind == JsonValueKind.True;
        var evOrder = ev.Content.TryGetProperty("order", out var orderVal) && orderVal.ValueKind == JsonValueKind.String
            ? orderVal.GetString()
            : null;
        return evSuggested == suggested && evOrder == order;
    }

    /// <summary>
    /// Saves the room's power levels, usually an edited copy of <see cref="PowerLevels"/>. The server refuses changes the
    /// user may not make with M_FORBIDDEN, see <see cref="RoomPermissions.ChangePowerLevels"/>. Returns once the sync
    /// has the change.
    /// </summary>
    public async Task SetPowerLevelsAsync(RoomPowerLevels powerLevels, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(powerLevels);
        var sent = await MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.power_levels", "",
            powerLevels.ToContent(), cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(sent.EventId))
        {
            await Client.WaitForSyncAsync(() =>
                    StateEvents.TryGetValue(("m.room.power_levels", ""), out var ev) && ev.EventId == sent.EventId,
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Pins a message in the room by appending its event ID to <c>m.room.pinned_events</c>. Does nothing if it is already
    /// pinned. Needs <see cref="RoomPermissions.PinMessages"/>. Returns once the sync has the change.
    /// </summary>
    public async Task PinMessageAsync(string eventId, CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        ArgumentException.ThrowIfNullOrEmpty(eventId);
        var current = PinnedMessageIds;
        if (current.Contains(eventId, StringComparer.Ordinal))
            return;
        await WritePinnedMessagesAsync([.. current, eventId], cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => PinnedMessageIds.Contains(eventId, StringComparer.Ordinal), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Removes a message from the room's <c>m.room.pinned_events</c>. Does nothing if it is not pinned. Needs
    /// <see cref="RoomPermissions.PinMessages"/>. Returns once the sync has the change.
    /// </summary>
    public async Task UnpinMessageAsync(string eventId, CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        ArgumentException.ThrowIfNullOrEmpty(eventId);
        var current = PinnedMessageIds;
        if (!current.Contains(eventId, StringComparer.Ordinal))
            return;
        await WritePinnedMessagesAsync(current.Where(id => id != eventId), cancellationToken).ConfigureAwait(false);
        await Client.WaitForSyncAsync(() => !PinnedMessageIds.Contains(eventId, StringComparer.Ordinal), cancellationToken)
            .ConfigureAwait(false);
    }

    private Task WritePinnedMessagesAsync(IEnumerable<string> eventIds, CancellationToken cancellationToken)
    {
        var pinned = new JsonArray();
        foreach (var id in eventIds)
            pinned.Add(id);
        return MatrixHelper.PutStateEventAsync(Client.HttpClientParameters, RoomId, "m.room.pinned_events", "",
            new JsonObject { ["pinned"] = pinned }, cancellationToken);
    }

    /// <summary>
    /// Redacts (deletes) an event in the room.
    /// Redaction is irreversible. The server may remove the event content from storage.
    /// </summary>
    /// <param name="eventId">The event ID to redact</param>
    /// <param name="reason">Optional reason for the redaction</param>
    /// <returns>The event ID of the redaction event</returns>
    public async Task<string> RedactEventAsync(string eventId, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventId);
        var response = await MatrixHelper.PutRedactionAsync(Client.HttpClientParameters, RoomId, eventId, reason, cancellationToken)
            .ConfigureAwait(false);
        return string.IsNullOrEmpty(response.EventId)
            ? throw new InvalidOperationException("The server didn't return an event ID.")
            : response.EventId;
    }

    // Brings the member events of the page's senders, so their names and pictures are known.
    private const string HistoryFilter = """{"lazy_load_members":true}""";

    /// <summary>
    /// Returns messages of the room, oldest first. Without <paramref name="before"/>, the newest ones; to continue,
    /// pass the first message of the previous result. Fewer than <paramref name="limit"/> messages means the start
    /// of the visible history. Thread replies are included, each with <see cref="Message.ThreadRoot"/>.
    /// Recent messages come from memory; the client asks the server for the rest and keeps them for a while.
    /// </summary>
    public Task<IReadOnlyList<Message>> GetMessagesAsync(int limit, Message? before = null, CancellationToken cancellationToken = default)
    {
        if (before != null && !before.Room.RoomId.Equals(RoomId))
            throw new ArgumentException("The message is from another room.", nameof(before));
        return GetMessagesCoreAsync(limit, before?.Id, before?.HistoryToken, cancellationToken);
    }

    /// <summary>
    /// Returns the messages before the message with this ID, oldest first. Works for any message of the room,
    /// also ones the client hasn't loaded. See <see cref="GetMessagesAsync(int, Message?, CancellationToken)"/>.
    /// </summary>
    public Task<IReadOnlyList<Message>> GetMessagesAsync(int limit, string beforeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(beforeId);
        return GetMessagesCoreAsync(limit, beforeId, null, cancellationToken);
    }

    private async Task<IReadOnlyList<Message>> GetMessagesCoreAsync(int limit, string? beforeId, string? beforeToken, CancellationToken cancellationToken)
    {
        EnsureNotSpace();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        List<Message> messages; // newest first, like the pages
        TimelineCache cache;
        int generation;
        string? cacheOldestId;
        string? token;
        string? startId;
        lock (TimelineLock)
        {
            Cache.MarkRead();
            if (beforeId == null || Cache.Contains(beforeId))
            {
                messages = Cache.TakeOlder(beforeId, limit);
                if (messages.Count == limit || Cache.ReachedStart)
                    return Chronological(messages);
                cache = Cache;
                token = Cache.OlderToken;
                startId = Cache.OldestEventId;
            }
            else
            {
                // Without the events after the starting point, messages may miss reactions.
                messages = [];
                cache = new TimelineCache(this, holdsNewest: false);
                token = beforeToken;
                startId = beforeId;
            }
            generation = cache.Generation;
            cacheOldestId = cache.OldestEventId;
        }

        // Without a token, the server tells us the position before the event. Without an event, /messages starts at the newest one.
        if (token == null && startId != null)
        {
            var context = await MatrixHelper.GetEventContextAsync(Client.HttpClientParameters, RoomId, startId, limit: 0, cancellationToken).ConfigureAwait(false);
            if (context.Start is not { } start)
                return Chronological(messages);
            token = start;
        }

        // Pages also hold reactions, edits and state, so a page can have fewer messages than asked for.
        while (messages.Count < limit)
        {
            var response = await MatrixHelper.GetMessagesAsync(Client.HttpClientParameters, RoomId,
                new MessagesParameters { Dir = "b", From = token, Limit = limit - messages.Count, Filter = HistoryFilter }, cancellationToken).ConfigureAwait(false);
            Client.SyncHandler.AddLoadedMembers(this, response.State ?? [], isCurrentState: false);
            // An empty page doesn't mean the start: the server may have hidden events and still gives a token to go on.
            var reachedStart = response.End == null || response.End == token;
            lock (TimelineLock)
            {
                // The sync may have cut the room's cache meanwhile, or another walk extended it.
                if (cache.Generation != generation || cache.OldestEventId != cacheOldestId)
                    cache = new TimelineCache(this, holdsNewest: false);
                var entries = Client.EventReader.ReadHistoryEntries(this, response.Chunk);
                cache.Prepend(entries, response.End, reachedStart);
                generation = cache.Generation;
                cacheOldestId = cache.OldestEventId;
                var page = entries.OfType<MessageEntry>().Select(cache.Build).ToList();
                if (page.Count > 0 && !reachedStart)
                    page[^1].HistoryToken = response.End;
                messages.AddRange(page);
            }
            if (reachedStart)
                break;
            token = response.End;
        }
        return Chronological(messages);
    }

    /// <summary>
    /// Returns the message with this ID and the messages around it, about half before and half after, oldest first.
    /// For jumping to a message far back, like a search result. Continue with <see cref="GetMessagesAsync(int, Message?, CancellationToken)"/>
    /// before the first message and <see cref="GetNewerMessagesAsync(int, Message, CancellationToken)"/> after the last one.
    /// Messages outside the room's recent history may miss reactions, see <see cref="Message.HasAllReactions"/>.
    /// </summary>
    public async Task<IReadOnlyList<Message>> GetMessagesAroundAsync(string eventId, int limit, CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        ArgumentException.ThrowIfNullOrEmpty(eventId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var olderCount = (limit - 1) / 2;
        lock (TimelineLock)
        {
            Cache.MarkRead();
            if (Cache.FindMessage(eventId) != null)
            {
                var older = Chronological(Cache.TakeOlder(eventId, olderCount));
                return [.. older, .. Cache.TakeNewer(eventId, limit - older.Count, inclusive: true)];
            }
        }

        var context = await MatrixHelper.GetEventContextAsync(Client.HttpClientParameters, RoomId, eventId, limit, cancellationToken, HistoryFilter)
            .ConfigureAwait(false);
        Client.SyncHandler.AddLoadedMembers(this, context.State ?? [], isCurrentState: false);
        // Newest first, like history pages: the events after come oldest first, the events before newest first.
        List<RoomEvent> newestFirst = [.. Enumerable.Reverse(context.EventsAfter ?? [])];
        if (context.Event != null)
            newestFirst.Add(context.Event);
        newestFirst.AddRange(context.EventsBefore ?? []);
        lock (TimelineLock)
        {
            var cache = new TimelineCache(this, holdsNewest: false);
            var entries = Client.EventReader.ReadHistoryEntries(this, newestFirst);
            cache.Prepend(entries, context.Start, reachedStart: false);
            var messages = Chronological(entries.OfType<MessageEntry>().Select(cache.Build).ToList());
            if (messages.Count > 0)
            {
                messages[0].HistoryToken = context.Start;
                messages[^1].NewerToken = context.End;
            }
            return messages;
        }
    }

    /// <summary>
    /// Returns messages after this one, oldest first. Fewer than <paramref name="limit"/> messages means the newest
    /// message is among them; later ones come through <see cref="MatrixClient.Updates"/>. Thread replies are included, each
    /// with <see cref="Message.ThreadRoot"/>. Once the messages reach the room's recent history, they come from memory.
    /// </summary>
    public Task<IReadOnlyList<Message>> GetNewerMessagesAsync(int limit, Message after, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (!after.Room.RoomId.Equals(RoomId))
            throw new ArgumentException("The message is from another room.", nameof(after));
        return GetNewerMessagesCoreAsync(limit, after.Id, after.NewerToken, cancellationToken);
    }

    /// <summary>
    /// Returns the messages after the message with this ID, oldest first. Works for any message of the room, also ones
    /// the client hasn't loaded. See <see cref="GetNewerMessagesAsync(int, Message, CancellationToken)"/>.
    /// </summary>
    public Task<IReadOnlyList<Message>> GetNewerMessagesAsync(int limit, string afterId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(afterId);
        return GetNewerMessagesCoreAsync(limit, afterId, null, cancellationToken);
    }

    private async Task<IReadOnlyList<Message>> GetNewerMessagesCoreAsync(int limit, string afterId, string? token, CancellationToken cancellationToken)
    {
        EnsureNotSpace();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        lock (TimelineLock)
        {
            Cache.MarkRead();
            if (Cache.Contains(afterId))
                return Cache.TakeNewer(afterId, limit);
        }

        if (token == null)
        {
            var context = await MatrixHelper.GetEventContextAsync(Client.HttpClientParameters, RoomId, afterId, limit: 0, cancellationToken).ConfigureAwait(false);
            if (context.End is not { } end)
                return [];
            token = end;
        }

        List<Message> messages = [];
        while (messages.Count < limit)
        {
            var response = await MatrixHelper.GetMessagesAsync(Client.HttpClientParameters, RoomId,
                new MessagesParameters { Dir = "f", From = token, Limit = limit - messages.Count, Filter = HistoryFilter }, cancellationToken).ConfigureAwait(false);
            Client.SyncHandler.AddLoadedMembers(this, response.State ?? [], isCurrentState: false);
            // A page can be empty after skipping malformed events. Follow the token while it advances.
            var reachedNewest = response.End == null || response.End == token;
            lock (TimelineLock)
            {
                // The room's cache holds everything from its oldest event on, so the rest comes from there.
                var joinIndex = response.Chunk.FindIndex(e => Cache.Contains(e.EventId));
                var events = joinIndex < 0 ? response.Chunk : response.Chunk.GetRange(0, joinIndex);
                var cache = new TimelineCache(this, holdsNewest: false);
                var entries = Client.EventReader.ReadHistoryEntries(this, events);
                foreach (var entry in entries)
                    cache.Append(entry);
                var page = entries.OfType<MessageEntry>().Select(cache.Build).ToList();
                messages.AddRange(page);
                if (joinIndex >= 0)
                {
                    messages.AddRange(Cache.TakeNewer(response.Chunk[joinIndex].EventId, limit - messages.Count, inclusive: true));
                    return messages;
                }
                if (page.Count > 0 && !reachedNewest)
                    page[^1].NewerToken = response.End;
            }
            if (reachedNewest)
                break;
            token = response.End;
        }
        return messages;
    }

    /// <summary>
    /// Searches the messages of this room on the server, newest first by default. The server can't search encrypted
    /// rooms and returns nothing for them. See <see cref="MatrixClient.SearchMessagesAsync"/>.
    /// </summary>
    public Task<MessageSearchPage> SearchMessagesAsync(string searchTerm, SearchOrder order = SearchOrder.Newest, int limit = 20,
        CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        return Client.SearchMessagesAsync(searchTerm, [this], order, limit, cancellationToken);
    }

    /// <summary>
    /// Returns the message with this ID, from memory or from the server. A message from the server may miss
    /// reactions, see <see cref="Message.HasAllReactions"/>. Null if the server doesn't know the event,
    /// we may not see it, or it isn't a message.
    /// </summary>
    public async Task<Message?> GetMessageAsync(string eventId, CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        ArgumentException.ThrowIfNullOrEmpty(eventId);
        lock (TimelineLock)
        {
            Cache.MarkRead();
            if (Cache.FindMessage(eventId) is { } known)
                return Cache.IsIgnored(known) ? null : Cache.Build(known);
        }

        RoomEvent e;
        try
        {
            e = await MatrixHelper.GetRoomEventAsync(Client.HttpClientParameters, RoomId, eventId, cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.IsNotFound || ex.ErrorCode == "M_FORBIDDEN")
        {
            return null;
        }
        lock (TimelineLock)
        {
            var cache = new TimelineCache(this, holdsNewest: false);
            var entries = Client.EventReader.ReadHistoryEntries(this, [e]);
            cache.Prepend(entries, null, false);
            return entries.OfType<MessageEntry>().Select(cache.Build).SingleOrDefault();
        }
    }

    /// <summary>
    /// Returns replies of a thread, oldest first, without the thread's first message. Paging works like
    /// <see cref="GetMessagesAsync(int, Message?, CancellationToken)"/>: pass the first reply of the previous result
    /// to continue.
    /// </summary>
    public async Task<IReadOnlyList<Message>> GetThreadMessagesAsync(string threadRootId, int limit, Message? before = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        ArgumentException.ThrowIfNullOrEmpty(threadRootId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (before != null && !before.Room.RoomId.Equals(RoomId))
            throw new ArgumentException("The message is from another room.", nameof(before));
        // Replies are newer than their thread's first message, so the cache holds all of them if it holds that one.
        lock (TimelineLock)
        {
            Cache.MarkRead();
            if (Cache.FindMessage(threadRootId) != null)
                return Chronological(Cache.TakeOlderInThread(threadRootId, before?.Id, limit));
        }

        List<Message> messages = []; // newest first, like the pages
        var cache = new TimelineCache(this, holdsNewest: false);
        var token = before?.ThreadHistoryToken;
        // Without a token, walk from the newest reply and skip everything up to the one to continue from.
        var skipUntilId = token == null ? before?.Id : null;
        while (messages.Count < limit)
        {
            var response = await MatrixHelper.GetRelationsAsync(Client.HttpClientParameters, RoomId, threadRootId, "m.thread", token,
                limit - messages.Count, cancellationToken).ConfigureAwait(false);
            lock (TimelineLock)
            {
                var entries = Client.EventReader.ReadHistoryEntries(this, response.Chunk);
                cache.Prepend(entries, null, false);
                var page = entries.OfType<MessageEntry>().Select(cache.Build).ToList();
                if (skipUntilId != null)
                {
                    var skipped = page.FindIndex(m => m.Id == skipUntilId) + 1;
                    page.RemoveRange(0, skipped > 0 ? skipped : page.Count);
                    if (skipped > 0)
                        skipUntilId = null;
                }
                if (page.Count > 0 && response.NextBatch != null)
                    page[^1].ThreadHistoryToken = response.NextBatch;
                messages.AddRange(page);
            }
            if (response.NextBatch == null || response.NextBatch == token)
                break;
            token = response.NextBatch;
        }
        return Chronological(messages);
    }

    /// <summary>
    /// Lists the threads in this room from the server, ordered by newest reply first, page by page.
    /// Each returned message is the thread's first message with <see cref="Message.Thread"/> populated.
    /// </summary>
    /// <param name="participatedOnly">When true, returns only threads the current user started or replied to.</param>
    public Task<ThreadsPage> GetThreadsAsync(bool participatedOnly = false, int limit = 20,
        CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return FetchThreadsPageAsync(participatedOnly, limit, from: null, cancellationToken);
    }

    internal async Task<ThreadsPage> FetchThreadsPageAsync(bool participatedOnly, int limit, string? from,
        CancellationToken cancellationToken)
    {
        var response = await MatrixHelper.GetThreadsAsync(Client.HttpClientParameters, RoomId, participatedOnly, limit,
            from, cancellationToken).ConfigureAwait(false);
        List<Message> threads;
        lock (TimelineLock)
        {
            var cache = new TimelineCache(this, holdsNewest: false);
            var entries = Client.EventReader.ReadHistoryEntries(this, response.Chunk ?? []);
            cache.Prepend(entries, null, false);
            threads = entries.OfType<MessageEntry>()
                .Where(e => !cache.IsIgnored(e))
                .Select(cache.Build)
                .ToList();
        }
        var next = response.NextBatch != from && !string.IsNullOrEmpty(response.NextBatch) ? response.NextBatch : null;
        return new ThreadsPage(this, participatedOnly, limit, next, threads);
    }

    internal async Task<IReadOnlyList<Reaction>> GetReactionsAsync(string messageId, CancellationToken cancellationToken)
        => Message.ToReactions(await GetReactionEventsAsync(messageId, cancellationToken).ConfigureAwait(false));

    /// <summary>All reaction events of a message, oldest first, from the cache or else from the server.</summary>
    internal async Task<IReadOnlyList<ReactionEvent>> GetReactionEventsAsync(string messageId, CancellationToken cancellationToken)
    {
        lock (TimelineLock)
        {
            if (Cache.FindMessage(messageId) is { } cached)
                return Cache.Build(cached).ReactionEvents;
        }

        List<ReactionEvent> reactions = []; // newest first, like the pages
        await Client.ReactionRequests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? token = null;
            do
            {
                var response = await MatrixHelper.GetRelationsAsync(Client.HttpClientParameters, RoomId, messageId, "m.annotation", token,
                    limit: 100, cancellationToken).ConfigureAwait(false);
                lock (TimelineLock)
                {
                    reactions.AddRange(Client.EventReader.ReadHistoryEntries(this, response.Chunk).OfType<ReactionEntry>()
                        .Where(r => r.TargetId == messageId).Select(r => new ReactionEvent(r.EventId, r.Key, r.User)));
                }
                token = response.NextBatch == token ? null : response.NextBatch;
            }
            while (token != null);
        }
        finally
        {
            Client.ReactionRequests.Release();
        }
        reactions.Reverse();
        return reactions;
    }

    private static readonly JsonSerializerOptions SourceOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal async Task<string> GetEventSourceAsync(string eventId, CancellationToken cancellationToken)
    {
        var json = await MatrixHelper.GetRoomEventAsync<JsonElement>(Client.HttpClientParameters, RoomId, eventId, cancellationToken).ConfigureAwait(false);
        var raw = json.GetRawText();
        if (JsonNode.Parse(raw) is not JsonObject source)
            return raw;
        if (Client.Encryption is { } encryption && source["type"]?.GetValue<string>() == "m.room.encrypted" &&
            json.Deserialize<RoomEvent>() is { } encrypted && encryption.DecryptRoomEvent(RoomId.Full, encrypted, out _) is { } decrypted)
        {
            source["type"] = decrypted.Type;
            source["content"] = decrypted.Content is { } content ? JsonNode.Parse(content.GetRawText()) : null;
        }
        return source.ToJsonString(SourceOptions);
    }

    private static List<Message> Chronological(List<Message> newestFirst)
    {
        newestFirst.Reverse();
        return newestFirst;
    }

    /// <summary>
    /// Returns the first message from someone else in the main timeline after the user's read position: the later of
    /// their read receipt and their own newest event. Null when nothing is unread. Apps draw a "New" line above it.
    /// Usually answered from memory; when the receipt is further back than the recent events the client keeps, the
    /// client asks the server. A message from the server may miss reactions, see <see cref="Message.HasAllReactions"/>.
    /// </summary>
    public async Task<Message?> GetFirstUnreadMessageAsync(CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        bool isKnown;
        string? firstUnreadId;
        string? receiptId;
        lock (TimelineLock)
        {
            isKnown = ReadState.TryFindFirstUnread(out firstUnreadId);
            receiptId = ReadState.ReceiptEventId;
        }
        if (!isKnown)
            return await FindFirstUnreadAfterAsync(receiptId!, cancellationToken).ConfigureAwait(false);
        return firstUnreadId == null ? null : await GetMessageAsync(firstUnreadId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Walks forward from the receipt to the first message from someone else in the main timeline.</summary>
    private async Task<Message?> FindFirstUnreadAfterAsync(string receiptId, CancellationToken cancellationToken)
    {
        var context = await MatrixHelper.GetEventContextAsync(Client.HttpClientParameters, RoomId, receiptId, limit: 0, cancellationToken).ConfigureAwait(false);
        var token = context.End;
        while (token != null)
        {
            var response = await MatrixHelper.GetMessagesAsync(Client.HttpClientParameters, RoomId,
                new MessagesParameters { Dir = "f", From = token, Limit = 50, Filter = HistoryFilter }, cancellationToken).ConfigureAwait(false);
            Client.SyncHandler.AddLoadedMembers(this, response.State ?? [], isCurrentState: false);
            lock (TimelineLock)
            {
                // Our own events count as read up to there. Only those on the same page are seen, which covers the usual case.
                MessageEntry? firstUnread = null;
                foreach (var e in response.Chunk)
                {
                    if (e.Sender == Client.CurrentUser.UserId.Full)
                        firstUnread = null;
                    else if (firstUnread == null && Client.EventReader.ReadHistoryEntries(this, [e]) is [MessageEntry { IsDeleted: false, ThreadRootId: null } entry])
                        firstUnread = entry;
                }
                if (firstUnread != null)
                {
                    var cache = new TimelineCache(this, holdsNewest: false);
                    cache.Prepend([firstUnread], null, false);
                    return cache.Build(firstUnread);
                }
            }
            token = response.End == token ? null : response.End;
        }
        return null;
    }

    private readonly SemaphoreSlim _readMarkerRequest = new(1, 1);
    // The newest event waiting to be marked as read, guarded by TimelineLock.
    private string? _readMarkerTarget;

    /// <summary>
    /// Marks the room's main timeline as read: puts a main-timeline read receipt and the read marker on the newest
    /// main-timeline event from someone else, of any type, so the main timeline's counts drop to zero without clearing
    /// unread threads. Call it when the user sees the newest message, for example for each new message while the room
    /// is open and the window has focus. Calls are combined while a request runs.
    /// </summary>
    public async Task MarkAsReadAsync(CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        string? target;
        bool hasMainUnread;
        lock (TimelineLock)
        {
            target = ReadState.NewestFromOthers;
            hasMainUnread = ReadState.HasMainUnread;
        }
        if (target == null)
        {
            // After a resumed sync with no new timeline events, look up the newest main-timeline event from someone else.
            if (!hasMainUnread)
                return;
            target = await FindNewestEventFromOthersAsync(cancellationToken).ConfigureAwait(false);
            if (target == null)
                return;
        }
        await SendReadMarkersAsync(target, isNewest: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks a thread as read up to its newest reply from someone else by sending a threaded read receipt, clearing
    /// that thread's unread count in <see cref="ThreadUnreadCounts"/>.
    /// </summary>
    public async Task MarkThreadAsReadAsync(string threadRootId, CancellationToken cancellationToken = default)
    {
        EnsureNotSpace();
        ArgumentException.ThrowIfNullOrEmpty(threadRootId);
        string? target;
        bool hasThreadUnread;
        lock (TimelineLock)
        {
            target = Cache.FindLatestReplyFromOthers(threadRootId)?.EventId;
            hasThreadUnread = ReadState.ThreadUnreadCounts.ContainsKey(threadRootId);
        }
        if (target == null)
        {
            if (!hasThreadUnread)
                return;
            target = await FindNewestThreadEventFromOthersAsync(threadRootId, cancellationToken).ConfigureAwait(false);
            if (target == null)
                return;
        }
        await SendThreadReceiptAsync(threadRootId, target, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> FindNewestEventFromOthersAsync(CancellationToken cancellationToken)
    {
        var ownId = Client.CurrentUser.UserId.Full;
        string? token = null;
        for (var page = 0; page < 5; page++)
        {
            var response = await MatrixHelper.GetMessagesAsync(Client.HttpClientParameters, RoomId,
                new MessagesParameters { Dir = "b", From = token, Limit = 20, Filter = HistoryFilter }, cancellationToken).ConfigureAwait(false);
            foreach (var e in response.Chunk)
            {
                if (e != null && !string.IsNullOrEmpty(e.EventId) && e.Sender != ownId && !IsThreadReplyEvent(e))
                    return e.EventId;
            }
            if (response.End == null || response.End == token)
                return null;
            token = response.End;
        }
        return null;
    }

    private async Task<string?> FindNewestThreadEventFromOthersAsync(string threadRootId, CancellationToken cancellationToken)
    {
        var ownId = Client.CurrentUser.UserId.Full;
        string? token = null;
        for (var page = 0; page < 5; page++)
        {
            var response = await MatrixHelper.GetRelationsAsync(Client.HttpClientParameters, RoomId, threadRootId,
                "m.thread", token, 20, cancellationToken).ConfigureAwait(false);
            foreach (var e in response.Chunk)
            {
                if (e != null && !string.IsNullOrEmpty(e.EventId) && e.Sender != ownId)
                    return e.EventId;
            }
            if (response.NextBatch == null || response.NextBatch == token)
                return null;
            token = response.NextBatch;
        }
        return null;
    }

    private static bool IsThreadReplyEvent(RoomEvent e)
        => e.Content is { ValueKind: JsonValueKind.Object } content
            && content.TryGetProperty("m.relates_to", out var relates) && relates.ValueKind == JsonValueKind.Object
            && relates.TryGetProperty("rel_type", out var relType) && relType.ValueKind == JsonValueKind.String
            && relType.GetString() == "m.thread";

    internal Task MarkAsReadUpToAsync(Message message, CancellationToken cancellationToken)
    {
        EnsureNotSpace();
        if (message.ThreadRoot?.Id is { } threadRootId)
        {
            string? threadTarget;
            lock (TimelineLock)
                threadTarget = message.IsOwn ? Cache.FindLatestReplyFromOthers(threadRootId, message.Id)?.EventId : message.Id;
            return threadTarget == null ? Task.CompletedTask : SendThreadReceiptAsync(threadRootId, threadTarget, cancellationToken);
        }
        string? target;
        // The spec says not to send read receipts for our own events, so ours point at the newest one before it.
        lock (TimelineLock)
            target = message.IsOwn ? ReadState.FromOthersUpTo(message.Id) : message.Id;
        return target == null ? Task.CompletedTask : SendReadMarkersAsync(target, isNewest: false, cancellationToken);
    }

    private async Task SendThreadReceiptAsync(string threadRootId, string eventId, CancellationToken cancellationToken)
    {
        lock (TimelineLock)
        {
            var existing = ReadState.GetThreadReceipt(threadRootId);
            if (!ReadState.ThreadUnreadCounts.ContainsKey(threadRootId) && existing == eventId)
                return;
            if (ReadState.IsBefore(eventId, existing))
                return;
        }
        await MatrixHelper.PostReceiptAsync(Client.HttpClientParameters, RoomId, eventId, threadRootId, cancellationToken)
            .ConfigureAwait(false);
        bool changed;
        lock (TimelineLock)
            changed = ReadState.MarkThreadAsRead(threadRootId, eventId);
        if (changed)
            Client.ReportRoomChange(this, RoomChange.Unread);
    }

    private async Task SendReadMarkersAsync(string eventId, bool isNewest, CancellationToken cancellationToken)
    {
        lock (TimelineLock)
        {
            // Receipts only move forward, past the one the user has and the one waiting to be sent.
            if (ReadState.IsBefore(eventId, ReadState.ReceiptEventId) || ReadState.IsBefore(eventId, _readMarkerTarget))
                return;
            _readMarkerTarget = eventId;
        }

        await _readMarkerRequest.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? target;
            lock (TimelineLock)
            {
                target = _readMarkerTarget;
                _readMarkerTarget = null;
                // The request before this one may have moved the receipt past it.
                if (target == null || (!ReadState.HasMainUnread && target == ReadState.ReceiptEventId) || ReadState.IsBefore(target, ReadState.ReceiptEventId))
                    return;
            }
            await MatrixHelper.PostReceiptAsync(Client.HttpClientParameters, RoomId, target, "main", cancellationToken).ConfigureAwait(false);
            await MatrixHelper.PostReadMarkersAsync(Client.HttpClientParameters, RoomId, target, cancellationToken, includeRead: false).ConfigureAwait(false);
            bool changed;
            lock (TimelineLock)
                changed = ReadState.MarkAsRead(target, isNewest);
            if (changed)
                Client.ReportRoomChange(this, RoomChange.Unread);
        }
        finally
        {
            _readMarkerRequest.Release();
        }
    }

    private readonly SendQueue _sendQueue = new();

    private Task<string> SendRoomEventAsync(string eventType, object content, CancellationToken cancellationToken,
        string? transactionId = null)
        => SendJsonEventAsync(eventType, JsonSerializer.SerializeToNode(content, HttpClientHelper.IgnoreNullsJsonOptions)!.AsObject(),
            cancellationToken, transactionId);

    internal async Task<string> SendJsonEventAsync(string eventType, JsonObject content, CancellationToken cancellationToken = default,
        string? transactionId = null)
    {
        if (FindRoomForEncryption() is { } room)
        {
            content = await Client.Encryption!.EncryptRoomEventAsync(room, eventType, content).ConfigureAwait(false);
            eventType = "m.room.encrypted";
        }
        var response = await MatrixHelper.PutRoomEventAsync(Client.HttpClientParameters, RoomId, eventType, content, transactionId, cancellationToken)
            .ConfigureAwait(false);
        return string.IsNullOrEmpty(response.EventId)
            ? throw new InvalidOperationException("The server didn't return an event ID.")
            : response.EventId;
    }

    /// <summary>The room to encrypt for, or null if this room isn't encrypted.</summary>
    /// <exception cref="NotSupportedException">The room is encrypted, but the client has no encryption.</exception>
    private Room? FindRoomForEncryption()
    {
        // A caller can construct another Room wrapper; use the client's canonical room
        // so that observed encryption state cannot be bypassed.
        var room = Client.IsRoomEncrypted(RoomId) ? Client.GetOrAddRoom(RoomId) : this;
        if (!IsEncrypted && !room.IsEncrypted)
            return null;
        if (Client.Encryption == null)
            throw new NotSupportedException($"Cannot send plaintext messages to encrypted room {RoomId.Full}: " +
                "log in with a store directory to enable end-to-end encryption.");
        return room;
    }

    /// <summary>
    /// The joined and invited members known locally. Sync can add members as they appear in the timeline.
    /// </summary>
    public IReadOnlyList<RoomUser> KnownMembers => Users.Values.Where(u => u.Membership is Membership.Join or Membership.Invite).ToList();

    /// <summary>Whether <see cref="KnownMembers"/> covers all joined and invited members.</summary>
    public bool HasAllMembers
    {
        get
        {
            if (_allMembersLoaded)
                return true;
            if (ReportedJoinedCount <= 0 || ReportedInvitedCount < 0 || Users.Count < (long)JoinedMemberCount + InvitedMemberCount)
                return false;
            var joined = 0;
            var invited = 0;
            foreach (var user in Users.Values)
            {
                switch (user.Membership)
                {
                    case Membership.Join: joined++; break;
                    case Membership.Invite: invited++; break;
                }
            }
            return joined == JoinedMemberCount && invited == InvitedMemberCount;
        }
    }

    /// <summary>The joined and invited members. Loads the full list from the server if needed. Sync keeps it up to date.</summary>
    public async Task<IReadOnlyList<RoomUser>> GetMembersAsync(CancellationToken cancellationToken = default)
    {
        if (!HasAllMembers)
            await LoadAllMembersAsync(cancellationToken).ConfigureAwait(false);
        return KnownMembers;
    }

    /// <summary>The users banned from the room, with who banned them and why. Loads the member list like <see cref="GetMembersAsync"/>.</summary>
    public async Task<IReadOnlyList<RoomBan>> GetBannedUsersAsync(CancellationToken cancellationToken = default)
    {
        await LoadAllMembersAsync(cancellationToken).ConfigureAwait(false);
        var stateEvents = StateEvents;
        List<RoomBan> bans = [];
        foreach (var user in Users.Values.Where(u => u.Membership == Membership.Ban))
        {
            var memberEvent = stateEvents.GetValueOrDefault(("m.room.member", user.User.UserId.Full));
            var bannedBy = memberEvent != null && UserId.TryParse(memberEvent.Sender, out var senderId) && senderId != null
                ? Client.GetOrAddUser(Client.GetOrAddUser(senderId), this) : null;
            bans.Add(new RoomBan(user, bannedBy, memberEvent == null ? null : ReadReason(memberEvent.Content)));
        }
        return bans;
    }

    /// <summary>
    /// All pending requests to join this room, including those the current user can't act on.
    /// Shares the member list with <see cref="GetMembersAsync"/> and <see cref="GetBannedUsersAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<JoinRequest>> GetJoinRequestsAsync(CancellationToken cancellationToken = default)
    {
        await LoadAllMembersAsync(cancellationToken).ConfigureAwait(false);
        var stateEvents = StateEvents;
        List<JoinRequest> requests = [];
        foreach (var member in Users.Values.Where(u => u.Membership == Membership.Knock))
        {
            var memberEvent = stateEvents.GetValueOrDefault(("m.room.member", member.User.UserId.Full));
            requests.Add(new JoinRequest(this, member, memberEvent == null ? null : ReadReason(memberEvent.Content)));
        }
        return requests;
    }

    internal static string? ReadReason(JsonElement memberContent)
        => memberContent.ValueKind == JsonValueKind.Object && memberContent.TryGetProperty("reason", out var reason)
            && reason.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(reason.GetString()) ? reason.GetString() : null;

    private async Task LoadAllMembersAsync(CancellationToken cancellationToken)
    {
        await _memberLoad.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_allMembersLoaded)
                return;
            var response = await MatrixHelper.GetMembersAsync(Client.HttpClientParameters, RoomId, cancellationToken).ConfigureAwait(false);
            var wasIncomplete = !HasAllMembers;
            var added = Client.SyncHandler.AddLoadedMembers(this, response.Chunk ?? []);
            _allMembersLoaded = true;
            if (IsJoined && (added || wasIncomplete))
                Client.ReportRoomChange(this, RoomChange.Members);
        }
        finally
        {
            _memberLoad.Release();
        }
    }

    /// <summary>
    /// The name to show for the room, following the spec: its name, its alias, or the names of a few members.
    /// Composed names are in English, like "Alice, Bob and 3 others".
    /// </summary>
    public string DisplayName => ComposeDisplayName();

    private string ComposeDisplayName()
    {
        var name = Name;
        if (!string.IsNullOrWhiteSpace(name))
            return name;
        if (CanonicalAlias is { } alias)
            return alias.Full;

        var users = Users;
        var names = Heroes.Select(id => UserId.TryParse(id, out var userId) && userId != null && users.TryGetValue(userId, out var user)
            ? user.DisplayName : id).ToList();
        var memberCount = JoinedMemberCount + InvitedMemberCount;
        if (memberCount <= 1)
            return names.Count == 0 ? "Empty room" : $"Empty room (was {JoinNames(names, 0)})";
        if (names.Count == 0)
            return RoomId.Full;
        return JoinNames(names, memberCount - 1 - names.Count);
    }

    private int _memberNamesVersion;
    private volatile MemberNameCounts? _memberNameCounts;

    private sealed record MemberNameCounts(int Version, Dictionary<string, int> Counts);

    internal void InvalidateMemberNames() => Interlocked.Increment(ref _memberNamesVersion);

    /// <summary>Whether another joined or invited member goes by the same name, ignoring case and invisible characters.</summary>
    internal bool IsMemberNameShared(RoomUser member, string name)
    {
        var version = Volatile.Read(ref _memberNamesVersion);
        var index = _memberNameCounts;
        if (index == null || index.Version != version)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var user in Users.Values)
            {
                if (user.Membership is Membership.Join or Membership.Invite)
                {
                    var key = ToComparableName(user.UndisambiguatedName);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
            index = new MemberNameCounts(version, counts);
            _memberNameCounts = index;
        }
        var others = index.Counts.GetValueOrDefault(ToComparableName(name));
        if (member.Membership is Membership.Join or Membership.Invite)
            others--;
        return others > 0;
    }

    private static string ToComparableName(string name)
    {
        var visible = new StringBuilder(name.Length);
        foreach (var c in name.Normalize(NormalizationForm.FormKC))
        {
            if (char.GetUnicodeCategory(c) != UnicodeCategory.Format)
                visible.Append(c);
        }
        return visible.ToString().Trim();
    }

    private static string JoinNames(List<string> names, int others)
    {
        if (others > 0)
            return $"{string.Join(", ", names)} and {others} {(others == 1 ? "other" : "others")}";
        return names.Count == 1 ? names[0] : $"{string.Join(", ", names[..^1])} and {names[^1]}";
    }

    public override string ToString() => DisplayName;
}

public sealed class RoomUser
{
    /// <param name="room">The room whose members are checked for the same name. Null for an inviter outside a joined room.</param>
    internal RoomUser(User user, Room? room = null)
    {
        User = user;
        _room = room;
    }

    private readonly Room? _room;
    private volatile string? _roomName;
    // A nullable enum can tear when sync fills in a previously unknown membership.
    private const Membership UnknownMembership = (Membership)(-1);
    private volatile Membership _membership = UnknownMembership;

    public User User { get; }

    /// <summary>The name the user set for this room, or null.</summary>
    public string? RoomName
    {
        get => _roomName;
        internal set { _roomName = value; _room?.InvalidateMemberNames(); }
    }

    /// <summary>
    /// The name to show: the name in this room, else the user ID without the server. When another joined or invited
    /// member goes by the same name, the user ID follows in brackets, like "Bob (@bob:example.org)", so nobody can pose
    /// as someone else.
    /// </summary>
    public string DisplayName
    {
        get
        {
            var name = UndisambiguatedName;
            return _room != null && _room.IsMemberNameShared(this, name) ? $"{name} ({User.UserId.Full})" : name;
        }
    }

    internal string UndisambiguatedName
    {
        get
        {
            var name = RoomName;
            return string.IsNullOrWhiteSpace(name) ? User.UserId.Localpart.ToString() : name;
        }
    }

    /// <summary>The user's avatar in this room as an mxc:// URI.</summary>
    public string? AvatarUrl { get; internal set; }

    /// <summary>The user's role under the room's <see cref="Room.PowerLevels"/>.</summary>
    public RoomRole Role => _room?.PowerLevels.GetRole(User.UserId) ?? RoomRole.User;

    public Membership? Membership
    {
        get
        {
            var membership = _membership;
            return membership == UnknownMembership ? null : membership;
        }
        internal set { _membership = value ?? UnknownMembership; _room?.InvalidateMemberNames(); }
    }

    public override string ToString() => DisplayName;
}

public sealed class RoomEncryption
{
    public string Algorithm { get; }
    internal RoomEncryption(string algorithm)
    {
        Algorithm = algorithm ?? throw new ArgumentNullException(nameof(algorithm));
    }
}

/// <summary>A user banned from a room.</summary>
/// <param name="BannedBy">Null if the client doesn't know the ban's event.</param>
public sealed record RoomBan(RoomUser User, RoomUser? BannedBy, string? Reason);

/// <summary>How someone else removed the current user from a room.</summary>
/// <param name="IsBanned">Banned, so the user can't join again until someone lifts the ban.</param>
public sealed record RoomRemoval(RoomUser RemovedBy, string? Reason, bool IsBanned);

/// <summary>Where the user wants a room in their room list. Apps usually show favourites first and low priority rooms last.</summary>
public enum RoomPriority
{
    Normal,
    Favourite,
    Low,
}

/// <summary>Which messages of a room new members can read, from m.room.history_visibility.</summary>
/// <remarks>
/// The server applies the setting each message was sent with; changing it doesn't affect older messages. In encrypted
/// rooms, reading also needs the message keys, which members get only from apps that share them.
/// </remarks>
public enum HistoryVisibility
{
    /// <summary>All members read all messages, also the ones from before they joined. The default when a room has no setting.</summary>
    Shared,
    /// <summary>Members read the messages from the time they were invited on.</summary>
    Invited,
    /// <summary>Members read the messages from the time they joined on.</summary>
    Joined,
    /// <summary>Anyone can read the messages, without joining.</summary>
    WorldReadable,
}
