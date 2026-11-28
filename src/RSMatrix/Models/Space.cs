namespace RSMatrix.Models;

/// <summary>
/// A space the current user is in: a room that groups other rooms, like a community. Spaces have no messages.
/// </summary>
public sealed class Space
{
    internal Space(Room room)
    {
        Room = room;
    }

    /// <summary>The room behind the space, which holds its state.</summary>
    internal Room Room { get; }

    public MatrixId RoomId => Room.RoomId;
    /// <summary>The name set for the space, or null. <see cref="DisplayName"/> also covers spaces without one.</summary>
    public string? Name => Room.Name;
    public string DisplayName => Room.DisplayName;
    public string? Topic => Room.Topic;
    /// <summary>The space's avatar as an mxc:// URI.</summary>
    public string? AvatarUrl => Room.AvatarUrl;
    public MatrixId? CanonicalAlias => Room.CanonicalAlias;
    public int JoinedMemberCount => Room.JoinedMemberCount;

    /// <summary>Whether the current user is in the space. False after leaving, being kicked or banned.</summary>
    public bool IsJoined => Room.IsJoined;

    /// <summary>
    /// The joined rooms the space lists, in the order the space sets. Rooms the user isn't in and spaces inside the
    /// space aren't included. Changes come as <see cref="SpaceChange.Rooms"/>.
    /// </summary>
    public IReadOnlyList<Room> Rooms { get; internal set; } = [];

    public override string ToString() => DisplayName;
}
