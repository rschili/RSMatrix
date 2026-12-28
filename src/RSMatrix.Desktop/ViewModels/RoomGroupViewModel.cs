using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>A collapsible heading for all rooms, DMs and ungrouped rooms, or one occurrence of a space.</summary>
public sealed partial class RoomGroupViewModel : ObservableObject
{
    internal RoomGroupViewModel(ChatViewModel chat, string key, string name, string? spaceId = null, bool collapsed = false)
    {
        Chat = chat;
        Key = key;
        Name = name;
        SpaceId = spaceId;
        IsCollapsed = chat.CollapsedGroups?.GetValueOrDefault(key, collapsed) ?? collapsed;
    }

    public ChatViewModel Chat { get; }
    internal string Key { get; }
    public string? SpaceId { get; }
    public bool IsSpace => SpaceId != null;
    public string MarkAsReadLabel => this == Chat.RoomsGroup ? "Mark DMs and rooms outside spaces as read" : "Mark as read";

    [ObservableProperty]
    public partial string Name { get; private set; }

    [ObservableProperty]
    public partial bool CanInvite { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedUnreadDot))]
    public partial bool IsCollapsed { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    public partial int UnreadRoomCount { get; private set; }

    public bool HasUnread => UnreadRoomCount > 0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedUnreadDot))]
    private partial bool HasHiddenUnread { get; set; }

    [ObservableProperty]
    public partial bool HasHiddenMention { get; private set; }

    public bool ShowCollapsedUnreadDot => IsCollapsed && HasHiddenUnread;

    /// <summary>Includes muted rooms and threads, which don't light up the dot.</summary>
    [ObservableProperty]
    public partial bool CanMarkAsRead { get; private set; }

    internal ChatSpaceInfo? Space { get; private set; }
    internal IReadOnlyList<RoomGroupViewModel> Children { get; private set; } = [];
    internal HashSet<string> SubtreeRoomIds { get; } = new(StringComparer.Ordinal);

    internal void UpdateSpace(ChatSpaceInfo space, IReadOnlyList<RoomGroupViewModel> children, HashSet<string>? sharedRooms = null)
    {
        Space = space;
        Name = space.Name;
        CanInvite = space.Permissions.Invite;
        Children = children;
        SubtreeRoomIds.Clear();
        SubtreeRoomIds.UnionWith(sharedRooms is null ? space.RoomIds : sharedRooms);
        foreach (var child in children)
            SubtreeRoomIds.UnionWith(child.SubtreeRoomIds);
    }

    internal void RefreshUnread()
    {
        var unread = 0;
        var canMark = false;
        var hiddenUnread = false;
        var hiddenMention = false;
        foreach (var room in Chat.RoomsOf(this))
        {
            if (!room.CanMarkAsRead)
                continue;
            canMark = true;
            if (room.IsMuted)
                continue;
            unread++;
            if (room.IsFavourite)
                continue;
            hiddenUnread = true;
            hiddenMention |= room.HasMention || room.ThreadUnreadCounts.Values.Any(count => count.MentionCount > 0);
        }
        UnreadRoomCount = unread;
        CanMarkAsRead = canMark;
        HasHiddenUnread = hiddenUnread;
        HasHiddenMention = hiddenMention;
    }

    [RelayCommand]
    private void ToggleCollapse()
    {
        IsCollapsed = !IsCollapsed;
        Chat.OnGroupToggled(this);
    }

    [RelayCommand]
    private Task MarkAsReadAsync() => Chat.MarkRoomsAsReadAsync(Chat.RoomsOf(this).Where(room => room.CanMarkAsRead));

    [RelayCommand]
    private void Invite()
    {
        if (SpaceId != null)
            Chat.AskToInviteToSpace(SpaceId);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (SpaceId != null)
            Chat.OpenSpaceSettings(SpaceId);
    }

    [RelayCommand]
    private void Leave()
    {
        if (SpaceId != null)
            Chat.OpenLeaveSpace(SpaceId);
    }
}

/// <summary>A row in one branch. Repeated rows share the underlying conversation.</summary>
public sealed partial class SidebarEntry : ObservableObject
{
    internal SidebarEntry(ChatViewModel chat, object item, RoomGroupViewModel? parent)
    {
        Chat = chat;
        Item = item;
        Parent = parent;
    }

    public ChatViewModel Chat { get; }
    public object Item { get; }
    internal RoomGroupViewModel? Parent { get; }
    public string? ParentSpaceId => Parent?.SpaceId;
    public bool IsFavouriteShortcut => Parent == null && Item is ConversationViewModel or MoreThreadsViewModel;
    public bool ShowPreview => Item is RoomViewModel && ParentSpaceId == null;

    [ObservableProperty]
    public partial bool ShowFavouriteStar { get; internal set; }

    [ObservableProperty]
    public partial int Depth { get; internal set; }

    [ObservableProperty]
    public partial bool CanRemoveFromParent { get; internal set; }

    [ObservableProperty]
    public partial bool IsSelected { get; internal set; }

    [RelayCommand]
    private void RemoveFromParent()
    {
        if (!CanRemoveFromParent || ParentSpaceId == null)
            return;
        if (Item is RoomViewModel room)
            Chat.AskToRemoveFromSpace(ParentSpaceId, room.RoomId, room.Name, isSubspace: false);
        else if (Item is RoomGroupViewModel { SpaceId: { } id } space)
            Chat.AskToRemoveFromSpace(ParentSpaceId, id, space.Name, isSubspace: true);
    }
}
