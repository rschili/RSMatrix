namespace RSMatrix.Models;

public enum ClientIssueKind
{
    /// <summary>An encrypted event could not be decrypted, so it is not delivered.</summary>
    DecryptionFailed,

    /// <summary>A device in the room did not receive the key for our encrypted messages and cannot read them.</summary>
    RoomKeyNotShared,

    /// <summary>
    /// Another user's encryption keys changed, usually because they reset their encryption. Only devices signed by the
    /// new keys are trusted. Changes to our own account come as <see cref="EncryptionChanged"/>.
    /// </summary>
    IdentityChanged
}

/// <summary>Something went wrong that callers may want to know about. The client keeps running.</summary>
public sealed class ClientIssue
{
    public ClientIssueKind Kind { get; }

    /// <summary>A readable description, the same text that goes to the log.</summary>
    public string Message { get; }

    public Room? Room { get; }

    /// <summary>The user involved, like the sender of an undecryptable event.</summary>
    public RoomUser? User { get; }

    /// <summary>The ID of the user involved, even when the issue concerns no single room.</summary>
    public MatrixId? UserId { get; }

    public string? EventId { get; }

    public Exception? Exception { get; }

    internal ClientIssue(ClientIssueKind kind, string message, Room? room, RoomUser? user, MatrixId? userId,
        string? eventId, Exception? exception)
    {
        Kind = kind;
        Message = message;
        Room = room;
        User = user;
        UserId = userId;
        EventId = eventId;
        Exception = exception;
    }

    public override string ToString() => $"{Kind}: {Message}";
}
