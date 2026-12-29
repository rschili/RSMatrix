using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ChatViewModel
{
    private Dictionary<string, RoomGroupViewModel> _spaceGroups = [];
    private IReadOnlyList<RoomGroupViewModel> _rootGroups = [];
    private readonly List<RoomViewModel> _openRooms = [];
    private readonly List<RoomViewModel> _visitedRooms = [];
    private SidebarEntry? _selectedEntry;
    private bool _applyingUpdates;
    private bool _sidebarChanged;
    private bool _unreadChanged;

    internal bool HasSelectedRow => _selectedEntry != null;
    internal IReadOnlyDictionary<string, bool>? CollapsedGroups { get; private set; }

    internal void OnGroupToggled(RoomGroupViewModel group)
    {
        Dictionary<string, bool> saved = CollapsedGroups == null ? [] : new(CollapsedGroups);
        saved[group.Key] = group.IsCollapsed;
        CollapsedGroups = saved;
        OnPropertyChanged(nameof(CollapsedGroups));
        if (!group.IsCollapsed && group.Children.Count == 0 && group.Space?.Subspaces.Count > 0)
            UpdateSpaceGroups();
        RefreshSidebar();
    }

    public RoomGroupViewModel OpenRoomsGroup { get; }
    public RoomGroupViewModel PendingGroup { get; }
    public RoomGroupViewModel JoinedRoomsGroup { get; }

    [ObservableProperty]
    public partial IReadOnlyList<SidebarEntry> SidebarEntries { get; private set; } = [];

    internal void SelectEntry(SidebarEntry entry)
    {
        if (entry.Item is not ConversationViewModel conversation || !SidebarEntries.Contains(entry))
            return;
        if (OpenRoomsGroup.IsCollapsed)
            OpenRoomsGroup.ToggleCollapseCommand.Execute(null);
        SelectedConversation = conversation;
    }

    private void OpenRoom(RoomViewModel room)
    {
        if (!_openRooms.Contains(room))
            _openRooms.Add(room);
    }

    private void VisitRoom(RoomViewModel room)
    {
        OpenRoom(room);
        _visitedRooms.Remove(room);
        _visitedRooms.Add(room);
    }

    internal void CloseRoom(RoomViewModel room)
    {
        _openRooms.Remove(room);
        _visitedRooms.Remove(room);
        // Never mark a background arrival read just because its neighbour was closed.
        if (SelectedConversation?.Room == room)
            SelectedConversation = _visitedRooms.LastOrDefault();
        else
            RefreshSidebar();
    }

    private void UpdateSelection(IReadOnlyList<SidebarEntry> entries)
    {
        var selected = entries.FirstOrDefault(e => e.Parent == OpenRoomsGroup && e.Item == SelectedConversation);
        if (_selectedEntry != selected)
        {
            _selectedEntry?.IsSelected = false;
            _selectedEntry = selected;
            _selectedEntry?.IsSelected = IsSelected;
        }
    }

    private bool IsOutsideSpacesOrDirect(RoomViewModel room) => room.IsDirect || !_roomIdsInSpaces.Contains(room.RoomId);

    internal IEnumerable<RoomViewModel> RoomsOf(RoomGroupViewModel group) => group == JoinedRoomsGroup ? Rooms
        : group == OpenRoomsGroup ? _openRooms
        : group.SubtreeRoomIds.Select(FindRoom).OfType<RoomViewModel>();

    private void UpdateSpaceGroups()
    {
        var previous = _spaceGroups;
        _spaceGroups = [];
        var path = new HashSet<string>();
        var visited = new HashSet<string>();
        _rootGroups = RootSpaces.Select(root =>
        {
            visited.Clear();
            return Visit(root, root.SpaceId);
        }).ToList();

        RoomGroupViewModel Visit(ChatSpaceInfo space, string key)
        {
            var group = previous.GetValueOrDefault(key) ?? new RoomGroupViewModel(this, key, space.Name, space.SpaceId);
            _spaceGroups.Add(key, group);
            var repeated = !visited.Add(space.SpaceId);
            var collapsed = CollapsedGroups?.GetValueOrDefault(key, repeated) ?? repeated;
            path.Add(space.SpaceId);
            // Keep the first path per root. Build other copies on demand to bound large, interconnected trees.
            List<RoomGroupViewModel> children = [];
            if (!repeated || !collapsed)
            {
                foreach (var id in space.Subspaces)
                    if (!path.Contains(id) && FindSpace(id) is { } child)
                        children.Add(Visit(child, $"{key} {id}"));
            }
            group.UpdateSpace(space, collapsed, children, path);
            path.Remove(space.SpaceId);
            return group;
        }
    }

    private void RefreshSidebarUnread()
    {
        if (_applyingUpdates)
        {
            _unreadChanged = true;
            return;
        }
        _unreadChanged = false;
        foreach (var room in Rooms)
            room.RefreshCanMarkAsRead();
        var open = _openRooms.ToHashSet();
        OpenRoomsGroup.RefreshUnread(open);
        JoinedRoomsGroup.RefreshUnread(open);
        foreach (var group in _spaceGroups.Values)
            group.RefreshUnread(open);
    }

    internal void RefreshSidebar()
    {
        if (_applyingUpdates)
        {
            _sidebarChanged = true;
            return;
        }
        _sidebarChanged = false;
        RefreshSidebarUnread();
        var previous = SidebarEntries.ToDictionary(e => (e.Item, e.Parent));
        var entries = new List<SidebarEntry>();
        if (_openRooms.Count > 0 && AppendGroup(OpenRoomsGroup))
        {
            foreach (var room in _openRooms.OrderByDescending(room => room.IsFavourite))
            {
                Append(room, OpenRoomsGroup, 0);
                foreach (var thread in room.SidebarThreads)
                    Append(thread, OpenRoomsGroup, 0);
            }
        }
        if ((_pendingInvites.Count > 0 || _sentRequests.Count > 0) && AppendGroup(PendingGroup))
        {
            foreach (var pending in _pendingInvites.Concat(_sentRequests))
                Append(pending, PendingGroup, 0);
        }
        if (AppendGroup(JoinedRoomsGroup))
        {
            foreach (var space in _rootGroups)
                AppendSpace(space, JoinedRoomsGroup, 1);
            foreach (var room in Rooms.Where(IsOutsideSpacesOrDirect).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
                Append(room, JoinedRoomsGroup, 1);
        }
        UpdateSelection(entries);
        if (SidebarEntries.LastOrDefault() is { } last && last != entries[^1])
            last.IsLastInAccount = false;
        entries[^1].IsLastInAccount = true;
        if (!SidebarEntries.SequenceEqual(entries))
            SidebarEntries = entries;

        void Append(object item, RoomGroupViewModel? parent, int depth)
        {
            var entry = previous.GetValueOrDefault((item, parent)) ?? new SidebarEntry(this, item, parent);
            entry.Depth = depth;
            entry.CanRemoveFromParent = item is RoomViewModel or RoomGroupViewModel && parent?.CanManageChildren == true;
            entry.CanCloseRoom = entry.IsOpenRoom && item is RoomViewModel { IsFavourite: false };
            entries.Add(entry);
        }

        bool AppendGroup(RoomGroupViewModel group, RoomGroupViewModel? parent = null, int depth = 0)
        {
            Append(group, parent, depth);
            return !group.IsCollapsed;
        }

        void AppendSpace(RoomGroupViewModel group, RoomGroupViewModel parent, int depth)
        {
            if (!AppendGroup(group, parent, depth))
                return;
            foreach (var id in group.Space!.RoomIds)
                if (FindRoom(id) is { } room)
                    Append(room, group, depth + 1);
            foreach (var child in group.Children)
                AppendSpace(child, group, depth + 1);
        }
    }
}
