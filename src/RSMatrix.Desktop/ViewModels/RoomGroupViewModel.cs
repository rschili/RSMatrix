using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

public enum RoomGroupKind
{
    DirectMessages,
    Space,
    RoomsWithoutSpace,
}

/// <summary>An entry in the space bar. Selecting it shows its rooms and subspaces in the room list.</summary>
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManageChildren), nameof(CanInvite))]
    public partial ChatRoomPermissions Permissions { get; private set; } = ChatRoomPermissions.All;

    public bool CanManageChildren => IsSpace && Permissions.ManageSpaceChildren;
    public bool CanInvite => IsSpace && Permissions.Invite;

    public string EmptyText => Kind switch
    {
        RoomGroupKind.DirectMessages => "Direct messages show up here.",
        RoomGroupKind.Space => "You haven't joined any rooms of this space yet.",
        _ => "Rooms show up here once they have messages.",
    };

    /// <summary>For a space, its full latest metadata.</summary>
    internal ChatSpaceInfo? SpaceInfo { get; private set; }

    /// <summary>For a space, its directly joined chat rooms in the space's order.</summary>
    internal IReadOnlyList<string> RoomIds { get; private set; } = [];

    /// <summary>For a space, its directly joined subspaces in the space's order.</summary>
    internal IReadOnlyList<string> SubspaceIds { get; private set; } = [];

    /// <summary>The conversation to show again when the user comes back to this group.</summary>
    internal ConversationViewModel? LastSelected { get; set; }

    internal void Update(ChatSpaceInfo space)
    {
        SpaceInfo = space;
        Name = space.Name;
        AvatarUrl = space.AvatarUrl;
        RoomIds = space.RoomIds;
        SubspaceIds = space.Subspaces;
        Permissions = space.Permissions;
    }
}

/// <summary>A collapsible subspace header inside a space's room list, grouping its child rooms like a category.</summary>
public sealed partial class SubspaceHeaderViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;

    public SubspaceHeaderViewModel(ChatViewModel chat, string spaceId, string parentSpaceId, int depth)
    {
        _chat = chat;
        SpaceId = spaceId;
        ParentSpaceId = parentSpaceId;
        Depth = depth;
    }

    public string SpaceId { get; }
    public string ParentSpaceId { get; }
    public int Depth { get; }

    public Thickness IndentMargin => new(Depth * 14, 0, 0, 0);

    [ObservableProperty]
    public partial string Name { get; internal set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedUnreadDot))]
    public partial bool IsCollapsed { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedUnreadDot))]
    public partial bool HasUnread { get; internal set; }

    public bool ShowCollapsedUnreadDot => IsCollapsed && HasUnread;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManageChildren), nameof(CanInvite))]
    public partial ChatRoomPermissions Permissions { get; internal set; } = ChatRoomPermissions.All;

    [ObservableProperty]
    public partial bool CanRemoveFromParent { get; internal set; }

    public bool CanManageChildren => Permissions.ManageSpaceChildren;
    public bool CanInvite => Permissions.Invite;

    [RelayCommand]
    private void ToggleCollapse() => _chat.ToggleSubspaceCollapsed(SpaceId);

    [RelayCommand]
    private void CreateRoom() => _chat.AskToCreateRoomInSpace(SpaceId);

    [RelayCommand]
    private void CreateSubspace() => _chat.AskToCreateSpace(ParentSpaceIdOverride: SpaceId);

    [RelayCommand]
    private void BrowseRooms() => _chat.OpenSpaceDirectory(SpaceId);

    [RelayCommand]
    private void Invite() => _chat.AskToInviteToSpace(SpaceId);

    [RelayCommand]
    private void OpenSettings() => _chat.OpenSpaceSettings(SpaceId);

    [RelayCommand]
    private void RemoveFromParent() => _chat.AskToRemoveFromSpace(ParentSpaceId, SpaceId, Name, isSubspace: true);

    [RelayCommand]
    private void Leave() => _chat.OpenLeaveSpace(SpaceId);
}
