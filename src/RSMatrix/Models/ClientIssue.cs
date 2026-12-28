namespace RSMatrix.Models;

public enum ClientIssueKind
{
    /// <summary>An encrypted event could not be decrypted, so it is not delivered.</summary>
    DecryptionFailed,

    /// <summary>A device in the room did not receive the key for our encrypted messages and cannot read them.</summary>
    RoomKeyNotShared,

    /// <summary>The client skipped an event it couldn't read. Messages or room information may be missing.</summary>
    MalformedEvent,

    /// <summary>The client couldn't read a sync response. After three unsuccessful retries, sync stops.</summary>
    MalformedResponse
}

/// <summary>A problem encountered while processing Matrix data.</summary>
public sealed class ClientIssue
{
    public ClientIssueKind Kind { get; }

    /// <summary>A readable description of what went wrong. <see cref="Room"/> tells where.</summary>
    public string Message { get; }

    public Room? Room { get; }

    /// <summary>The user involved, like the sender of an undecryptable event.</summary>
    public RoomUser? User { get; }

    /// <summary>The ID of the user involved, even when the issue concerns no single room.</summary>
    public MatrixId? UserId { get; }

    public string? EventId { get; }

    public Exception? Exception { get; }

    /// <summary>
    /// Diagnostic text, such as an event or a server response excerpt. It may be reconstructed or truncated.
    /// Treat it as sensitive: it can include private messages. Review before sharing and keep it out of logs.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Details { get; }

    internal ClientIssue(ClientIssueKind kind, string message, Room? room, RoomUser? user, MatrixId? userId,
        string? eventId, Exception? exception, string? details = null)
    {
        Kind = kind;
        Message = message;
        Room = room;
        User = user;
        UserId = userId;
        EventId = eventId;
        Exception = exception;
        Details = details;
    }

    public override string ToString() => Room == null ? $"{Kind}: {Message}" : $"{Kind} in {Room.RoomId.Full}: {Message}";
}
