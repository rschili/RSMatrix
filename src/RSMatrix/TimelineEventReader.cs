using System.Text.Json;
using Microsoft.Extensions.Logging;
using RSMatrix.Models;

namespace RSMatrix;

/// <summary>
/// Reads room events from the sync and from history into timeline entries: messages, edits, reactions and deletions,
/// decrypted where needed.
/// </summary>
internal sealed class TimelineEventReader(MatrixClient client)
{
    private MatrixDiagnostics Diagnostics => client.HttpClientParameters.Diagnostics;

    /// <summary>Reads a page of history, newest event first, and returns the entries for a cache in the same order.</summary>
    internal List<TimelineEntry> ReadHistoryEntries(Room room, List<RoomEvent> events)
    {
        List<TimelineEntry> entries = [];
        foreach (var e in events)
        {
            try
            {
                if (e.StateKey == null && ReadEntry(room, e, live: false) is { } entry)
                    entries.Add(entry);
            }
            catch (Exception ex) when (MatrixClient.IsEventError(ex))
            {
                ReportInvalidEntry(room, e, ex);
            }
        }
        return entries;
    }

    internal void ReportInvalidEntry(Room room, RoomEvent envelope, Exception ex)
    {
        var reason = ex switch
        {
            ArgumentOutOfRangeException { ParamName: "milliseconds" } => "Timeline event has an out-of-range origin_server_ts.",
            JsonException when envelope.Type == "m.room.encrypted" => "Could not read the decrypted timeline event content.",
            JsonException => "Could not read the timeline event content.",
            _ => "Could not apply the timeline event."
        };
        client.ReportMalformedEvent(reason, IssueDetails.FromEvent(envelope), room, envelope.EventId, ex);
    }

    /// <summary>
    /// Reads a room event that isn't state, decrypting it if needed. Returns null for events the cache doesn't keep.
    /// <paramref name="live"/> is true for events from the sync and false for history.
    /// </summary>
    internal TimelineEntry? ReadEntry(Room room, RoomEvent e, bool live, List<(Room Room, RoomEvent Event)>? verificationEvents = null)
    {
        if (string.IsNullOrEmpty(e.EventId))
        {
            client.ReportMalformedEvent("Timeline event needs a non-empty event_id.", IssueDetails.FromEvent(e), room);
            return null;
        }
        // The server stops sending events of ignored users, but a sync or page may have started before.
        if (client.IsIgnored(e.Sender))
            return null;
        var envelope = e;
        var isEncrypted = e.Type == "m.room.encrypted";
        if (e.Unsigned?.RedactedBecause != null)
        {
            if (isEncrypted || e.Type is "m.room.message" or "m.sticker")
                return CreateTombstone(room, e, isEncrypted);
            client.Logger.LogDebug("Skipping event {EventId} in room {RoomId}: it was deleted.", e.EventId, room.RoomId.Full);
            return null;
        }

        if (isEncrypted)
        {
            if (DecryptRoomEvent(room, e) is not { } decrypted)
                return null;
            e = decrypted;
        }

        if (e.Content is not { ValueKind: JsonValueKind.Object } content)
        {
            client.ReportMalformedEvent("Timeline event needs a content object.", IssueDetails.FromEvent(envelope), room, e.EventId);
            return null;
        }

        // Federated history can contain stripped events without unsigned.redacted_because.
        if (e.Type is "m.room.message" or "m.reaction" or "m.sticker" && content.GetPropertyCount() == 0)
            return null;

        switch (e.Type)
        {
            case "m.room.message":
                if (content.TryGetProperty("msgtype", out var msgType) && msgType.ValueKind == JsonValueKind.String &&
                    msgType.GetString() == "m.key.verification.request")
                {
                    if (live)
                        verificationEvents?.Add((room, e));
                    return null;
                }
                // Decrypted content stays out of the logs.
                var messageContent = client.ParseContent<RoomMessageContent>(content, withExamples: !isEncrypted);
                if (messageContent == null)
                    return null;
                return messageContent.RelatesTo?.RelType == "m.replace"
                    ? ReadEdit(room, envelope, messageContent, e.EncryptionSource)
                    : ReadMessage(room, e, messageContent, isEncrypted);
            case "m.sticker":
                var stickerContent = client.ParseContent<StickerContent>(content, withExamples: !isEncrypted);
                return stickerContent == null ? null : ReadSticker(room, e, stickerContent, isEncrypted);
            case "m.reaction":
                return ReadReaction(room, e, client.ParseContent<ReactionContent>(content, withExamples: !isEncrypted));
            case "m.room.redaction" when !isEncrypted:
                return ReadRedaction(room, e, client.ParseContent<RedactionContent>(content));
            default:
                if (e.Type?.StartsWith("m.key.verification.", StringComparison.Ordinal) == true)
                {
                    if (live)
                        verificationEvents?.Add((room, e));
                    return null;
                }
                if (live)
                    Diagnostics.ReportUnhandled(client.Logger, UnhandledKind.TimelineEvent, e.Type, isEncrypted ? null : e);
                return null;
        }
    }

    private MessageEntry? ReadMessage(Room room, RoomEvent e, RoomMessageContent content, bool isEncrypted)
    {
        if (content.MsgType == "m.server_notice" && !room.IsServerNoticeRoom)
        {
            client.Logger.LogDebug("Ignoring server notice {EventId} outside the server notices room {RoomId}.", e.EventId, room.RoomId.Full);
            return null;
        }
        if (GetRoomUser(room, e.Sender) is not { } sender)
            return null;
        var kind = ToMessageKind(content.MsgType);
        if (kind == MessageKind.Unknown)
            Diagnostics.ReportUnhandled(client.Logger, UnhandledKind.MsgType, content.MsgType, isEncrypted ? null : e);
        ReportUnhandledRelation(content.RelatesTo, isEncrypted ? null : e);

        var relatesTo = content.RelatesTo;
        var threadRootId = relatesTo?.RelType == "m.thread" ? relatesTo.EventId : null;
        // A thread message carries a reply to the previous thread message as a fallback for clients without threads.
        var replyToId = threadRootId != null && relatesTo!.IsFallingBack == true ? null : relatesTo?.InReplyTo?.EventId;

        var message = new MessageEntry(e.EventId, sender, DateTimeOffset.FromUnixTimeMilliseconds(e.OriginServerTs),
            sender.User.UserId.Equals(client.CurrentUser.UserId), e.EncryptionSource, replyToId, threadRootId,
            ToMessageContent(room, e, content),
            IsDeleted: false, BundledEdit: null, BundledThread: null, TransactionId: e.Unsigned?.TransactionId);

        if (e.Unsigned?.Relations?.Replace is { } bundledEdit && ReadBundledEdit(room, bundledEdit) is { } edit && edit.TargetId == message.EventId
            && TimelineCache.IsValidEdit(message, edit))
        {
            message = message with { BundledEdit = edit.Edit };
        }
        if (e.Unsigned?.Relations?.Thread is { } thread)
        {
            var latestReply = thread.LatestEvent is { } latest ? ReadEntry(room, latest, live: false) as MessageEntry : null;
            message = message with { BundledThread = new BundledThreadSummary(thread.Count, latestReply, thread.CurrentUserParticipated) };
        }
        return message;
    }

    private MessageEntry? ReadSticker(Room room, RoomEvent e, StickerContent content, bool isEncrypted)
    {
        if (GetRoomUser(room, e.Sender) is not { } sender)
            return null;
        ReportUnhandledRelation(content.RelatesTo, isEncrypted ? null : e);

        var relatesTo = content.RelatesTo;
        var threadRootId = relatesTo?.RelType == "m.thread" ? relatesTo.EventId : null;
        var replyToId = threadRootId != null && relatesTo!.IsFallingBack == true ? null : relatesTo?.InReplyTo?.EventId;

        var attachment = Attachment.FromSticker(client, content);
        if (attachment == null)
            client.Logger.LogWarning("Sticker {EventId} in room {RoomId} has no usable image.", e.EventId, room.RoomId.Full);
        var mentionedUsers = content.Mentions?.UserIds?
            .Select(id => GetRoomUser(room, id))
            .Where(user => user != null).Select(user => user!).Distinct().ToList() ?? [];

        var message = new MessageEntry(e.EventId, sender, DateTimeOffset.FromUnixTimeMilliseconds(e.OriginServerTs),
            sender.User.UserId.Equals(client.CurrentUser.UserId), e.EncryptionSource, replyToId, threadRootId,
            new MessageContent(MessageKind.Sticker, content.Body ?? "", null, mentionedUsers, attachment),
            IsDeleted: false, BundledEdit: null, BundledThread: null, TransactionId: e.Unsigned?.TransactionId);

        if (e.Unsigned?.Relations?.Thread is { } thread)
        {
            var latestReply = thread.LatestEvent is { } latest ? ReadEntry(room, latest, live: false) as MessageEntry : null;
            message = message with { BundledThread = new BundledThreadSummary(thread.Count, latestReply, thread.CurrentUserParticipated) };
        }
        return message;
    }

    /// <summary>A deleted message in history. Its content and relations are gone.</summary>
    private MessageEntry? CreateTombstone(Room room, RoomEvent e, bool isEncrypted)
    {
        if (GetRoomUser(room, e.Sender) is not { } sender)
            return null;
        return new MessageEntry(e.EventId, sender, DateTimeOffset.FromUnixTimeMilliseconds(e.OriginServerTs),
            sender.User.UserId.Equals(client.CurrentUser.UserId), isEncrypted ? MessageEncryptionSource.Redacted : MessageEncryptionSource.Unencrypted,
            null, null, MessageContent.Deleted,
            IsDeleted: true, BundledEdit: null, BundledThread: null);
    }

    private EditEntry? ReadBundledEdit(Room room, RoomEvent edit)
    {
        var envelope = edit;
        var isEncrypted = edit.Type == "m.room.encrypted";
        if (isEncrypted)
        {
            if (DecryptRoomEvent(room, edit) is not { } decrypted)
                return null;
            edit = decrypted;
        }
        if (edit.Type != "m.room.message" || edit.Content is not { ValueKind: JsonValueKind.Object } content ||
            client.ParseContent<RoomMessageContent>(content, withExamples: !isEncrypted) is not { RelatesTo.RelType: "m.replace" } editContent)
        {
            return null;
        }
        return ReadEdit(room, envelope, editContent, edit.EncryptionSource);
    }

    private EditEntry? ReadEdit(Room room, RoomEvent e, RoomMessageContent content, MessageEncryptionSource encryptionSource)
    {
        if (content.RelatesTo?.EventId is not { } targetId || content.NewContent is not { } newContent)
        {
            var reason = content.RelatesTo?.EventId == null ? "Edit is missing m.relates_to.event_id." : "Edit is missing m.new_content.";
            client.ReportMalformedEvent(reason, IssueDetails.FromEvent(e), room, e.EventId);
            return null;
        }
        return new EditEntry(e.EventId, targetId, e.Sender, new MessageEdit(e.EventId, DateTimeOffset.FromUnixTimeMilliseconds(e.OriginServerTs),
            ToMessageContent(room, e, newContent), encryptionSource));
    }

    private ReactionEntry? ReadReaction(Room room, RoomEvent e, ReactionContent? content)
    {
        if (content?.RelatesTo is not { RelType: "m.annotation" } relation)
        {
            Diagnostics.ReportUnhandled(client.Logger, UnhandledKind.Relation, content?.RelatesTo.RelType ?? "m.reaction without relation", e);
            return null;
        }
        return GetRoomUser(room, e.Sender) is { } user ? new ReactionEntry(e.EventId, relation.EventId, relation.Key, user) : null;
    }

    private RedactionEntry? ReadRedaction(Room room, RoomEvent e, RedactionContent? content)
    {
        if ((content?.Redacts ?? e.Redacts) is not { } redactedId)
        {
            client.ReportMalformedEvent("Redaction is missing the redacts event ID.", IssueDetails.FromEvent(e), room, e.EventId);
            return null;
        }
        return GetRoomUser(room, e.Sender) is { } redactedBy ? new RedactionEntry(e.EventId, redactedId, redactedBy) : null;
    }

    /// <param name="e">The message or edit event the content belongs to, for logging.</param>
    private MessageContent ToMessageContent(Room room, RoomEvent e, MessageBodyContent content)
    {
        var kind = ToMessageKind(content.MsgType);
        // Required by the spec, but an explicit null passes deserialization.
        var body = content.Body ?? "";
        var html = content.Format == "org.matrix.custom.html" ? content.FormattedBody : null;
        if (content is RoomMessageContent { RelatesTo.InReplyTo: not null })
        {
            body = ReplyFallback.StripFromBody(body);
            html = html == null ? null : ReplyFallback.StripFromHtml(html);
        }
        Attachment? attachment = null;
        if (kind is MessageKind.Image or MessageKind.File or MessageKind.Audio or MessageKind.Video)
        {
            attachment = Attachment.FromContent(client, kind, content);
            if (attachment == null)
            {
                client.Logger.LogWarning("Message {EventId} in room {RoomId} is a {MsgType} without a usable file.", e.EventId, room.RoomId.Full, content.MsgType);
            }
            else if (string.IsNullOrEmpty(content.FileName) || content.FileName == body)
            {
                // Without a separate file name, the body holds the file name and there is no caption.
                body = "";
                html = null;
            }
        }
        var mentionedUsers = content.Mentions?.UserIds?
            .Select(id => GetRoomUser(room, id))
            .OfType<RoomUser>()
            .ToList() ?? [];
        var serverNotice = kind == MessageKind.ServerNotice && content is RoomMessageContent notice
            ? new ServerNotice(notice.ServerNoticeType, notice.LimitType, notice.AdminContact)
            : null;
        return new MessageContent(kind, body, html, mentionedUsers, attachment, serverNotice);
    }

    private static MessageKind ToMessageKind(string msgType) => msgType switch
    {
        "m.text" => MessageKind.Text,
        "m.notice" => MessageKind.Notice,
        "m.server_notice" => MessageKind.ServerNotice,
        "m.emote" => MessageKind.Emote,
        "m.image" => MessageKind.Image,
        "m.file" => MessageKind.File,
        "m.audio" => MessageKind.Audio,
        "m.video" => MessageKind.Video,
        _ => MessageKind.Unknown,
    };

    private RoomUser? GetRoomUser(Room room, string? userId)
    {
        if (!UserId.TryParse(userId, out var parsed) || parsed == null)
        {
            client.Logger.LogWarning("Received an event with invalid user ID {UserId} in room {RoomId}.", userId, room.RoomId.Full);
            return null;
        }
        return client.GetOrAddUser(client.GetOrAddUser(parsed), room);
    }

    /// <summary>Decrypts an m.room.encrypted event, or reports why it can't and returns null.</summary>
    private RoomEvent? DecryptRoomEvent(Room room, RoomEvent e)
    {
        string failure;
        if (client.Encryption == null)
        {
            client.Logger.LogDebug("Ignoring encrypted event {EventId} in room {RoomId}: encryption is not enabled.", e.EventId, room.RoomId.Full);
            failure = "encryption is not enabled for this client";
        }
        else if (client.Encryption.DecryptRoomEvent(room.RoomId.Full, e, out var engineFailure) is { } decrypted)
        {
            return decrypted;
        }
        else
        {
            failure = engineFailure ?? "unknown error";
        }

        // A reaction we can't decrypt isn't worth an issue.
        if (client.ReportsMessages && !IsAnnotation(e))
        {
            client.ReportIssue(ClientIssueKind.DecryptionFailed,
                $"Could not decrypt event {e.EventId} from {e.Sender}: {failure}.",
                room, e.Sender, e.EventId);
        }
        return null;
    }

    private static bool IsAnnotation(RoomEvent e)
        => e.Content is { ValueKind: JsonValueKind.Object } content &&
           content.TryGetProperty("m.relates_to", out var relatesTo) && relatesTo.ValueKind == JsonValueKind.Object &&
           relatesTo.TryGetProperty("rel_type", out var relType) && relType.ValueKind == JsonValueKind.String &&
           relType.GetString() == "m.annotation";

    // Edits, reactions, threads and replies are handled; other relation types of messages are not.
    internal void ReportUnhandledRelation(RelatesTo? relatesTo, RoomEvent? example)
    {
        if (relatesTo?.RelType is { } relType && relType != "m.thread")
            Diagnostics.ReportUnhandled(client.Logger, UnhandledKind.Relation, relType, example);
    }
}
