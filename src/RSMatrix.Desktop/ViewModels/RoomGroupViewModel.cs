using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The Chats button or a root space in the space bar.</summary>
public sealed partial class RoomGroupViewModel(ChatViewModel chat, string? spaceId = null) : ObservableObject
{
    public ChatViewModel Chat { get; } = chat;
    public string Id { get; } = spaceId ?? chat.CurrentUser.UserId;
    public bool IsSpace { get; } = spaceId != null;

    [ObservableProperty]
    public partial bool IsSelected { get; internal set; }

    public string MarkAsReadLabel => IsSpace ? "Mark as read" : "Mark DMs and rooms outside spaces as read";

    [ObservableProperty]
    public partial string Name { get; private set; } = "Chats";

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
    [NotifyPropertyChangedFor(nameof(CanInvite))]
    public partial RoomPermissions? Permissions { get; private set; }

    public bool CanInvite => Permissions?.Invite == true;

    public string EmptyText => IsSpace
        ? "You haven't joined any rooms of this space yet."
        : "Direct messages and rooms outside spaces show up here.";

    /// <summary>For a space, its full latest metadata.</summary>
    internal ChatSpaceInfo? SpaceInfo { get; private set; }

    /// <summary>The conversation to show again when the user comes back to this group.</summary>
    internal ConversationViewModel? LastSelected { get; set; }

    internal void Update(ChatSpaceInfo space)
    {
        SpaceInfo = space;
        Name = space.Name;
        AvatarUrl = space.AvatarUrl;
        Permissions = space.Permissions;
    }
}

/// <summary>A room can appear in several branches, each with its own indentation and parent permissions.</summary>
public sealed record SidebarEntry(object Item, string? ParentSpaceId, string Branches, bool CanRemoveFromParent);

/// <summary>A collapsible subspace header inside a space's room list, grouping its child rooms like a category.</summary>
public sealed partial class SubspaceHeaderViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;

    public SubspaceHeaderViewModel(ChatViewModel chat, string spaceId, string parentSpaceId)
    {
        _chat = chat;
        SpaceId = spaceId;
        ParentSpaceId = parentSpaceId;
    }

    public string SpaceId { get; }
    public string ParentSpaceId { get; }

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
    [NotifyPropertyChangedFor(nameof(CanInvite))]
    public partial RoomPermissions? Permissions { get; internal set; }

    [ObservableProperty]
    public partial bool CanRemoveFromParent { get; internal set; }

    public bool CanInvite => Permissions?.Invite == true;

    [RelayCommand]
    private void ToggleCollapse() => _chat.ToggleSubspaceCollapsed(SpaceId);

    [RelayCommand]
    private void Invite() => _chat.AskToInviteToSpace(SpaceId);

    [RelayCommand]
    private void OpenSettings() => _chat.OpenSpaceSettings(SpaceId);

    [RelayCommand]
    private void RemoveFromParent() => _chat.AskToRemoveFromSpace(ParentSpaceId, SpaceId, Name, isSubspace: true);

    [RelayCommand]
    private void Leave() => _chat.OpenLeaveSpace(SpaceId);
}
