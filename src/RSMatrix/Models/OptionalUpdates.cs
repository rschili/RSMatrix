namespace RSMatrix.Models;

/// <summary>
/// Updates the client requests and processes. Bots can leave these out to save traffic on servers that honor sync filters.
/// </summary>
[Flags]
public enum OptionalUpdates
{
    None = 0,
    /// <summary>
    /// Read receipts. Without them, <see cref="Room.HasUnread"/> doesn't see reading done on other devices and
    /// <see cref="Room.ReadReceipts"/> stays empty.
    /// </summary>
    Receipts = 1,
    /// <summary>Who is typing, see <see cref="Room.TypingUsers"/>.</summary>
    Typing = 2,
    /// <summary>Presence and status texts of users, including the current one, see <see cref="PresenceChanged"/>.</summary>
    Presence = 4,
    All = Receipts | Typing | Presence,
}
