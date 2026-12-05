using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

public enum RoomGroupKind
{
    DirectMessages,
    Space,
    RoomsWithoutSpace,
}

/// <summary>An entry in the space bar. Selecting it shows its rooms in the room list.</summary>
public sealed partial class RoomGroupViewModel : ObservableObject
{
    public RoomGroupViewModel(RoomGroupKind kind, string id, string name)
    {
        Kind = kind;
        Id = id;
        Name = name;
    }

    public RoomGroupKind Kind { get; }

    /// <summary>The space ID, or a fixed key for the other groups.</summary>
    public string Id { get; }

    public bool IsSpace => Kind == RoomGroupKind.Space;

    public bool IsDirectMessages => Kind == RoomGroupKind.DirectMessages;

    public bool IsRoomsWithoutSpace => Kind == RoomGroupKind.RoomsWithoutSpace;

    [ObservableProperty]
    public partial string Name { get; private set; }

    /// <summary>The space's picture as an mxc:// URI, or null for the letter badge.</summary>
    [ObservableProperty]
    public partial string? AvatarUrl { get; private set; }

    /// <summary>Whether an unmuted room or thread of the group has unread messages. Drives the unread dot.</summary>
    [ObservableProperty]
    public partial bool HasUnread { get; internal set; }

    /// <summary>Whether any room or thread of the group has unread messages, including muted rooms.</summary>
    [ObservableProperty]
    public partial bool CanMarkAsRead { get; internal set; }

    public string EmptyText => Kind switch
    {
        RoomGroupKind.DirectMessages => "Direct messages show up here.",
        RoomGroupKind.Space => "You haven't joined any rooms of this space yet.",
        _ => "Rooms show up here once they have messages.",
    };

    /// <summary>For a space, its joined rooms in the space's order.</summary>
    internal IReadOnlyList<string> RoomIds { get; private set; } = [];

    /// <summary>The conversation to show again when the user comes back to this group.</summary>
    internal ConversationViewModel? LastSelected { get; set; }

    internal void Update(ChatSpaceInfo space)
    {
        Name = space.Name;
        AvatarUrl = space.AvatarUrl;
        RoomIds = space.RoomIds;
    }
}
