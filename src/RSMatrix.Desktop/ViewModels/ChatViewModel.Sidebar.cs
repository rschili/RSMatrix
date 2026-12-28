using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ChatViewModel
{
    private const int ThreadsShownPerRoom = 3;
    private Dictionary<string, RoomGroupViewModel> _spaceGroups = [];
    private IReadOnlyList<RoomGroupViewModel> _rootGroups = [];
    private (RoomViewModel Room, RoomGroupViewModel? Parent)? _selectedOccurrence;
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

    public RoomGroupViewModel AllRoomsGroup { get; }
    public RoomGroupViewModel RoomsGroup { get; }

    [ObservableProperty]
    public partial bool ShowSpacesAtTopLevel { get; set; }

    partial void OnShowSpacesAtTopLevelChanged(bool value) => RefreshSidebar();

    [ObservableProperty]
    public partial IReadOnlyList<SidebarEntry> SidebarEntries { get; private set; } = [];

    internal void SelectEntry(SidebarEntry entry, ThreadViewModel? thread = null)
    {
        ConversationViewModel? conversation = entry.Item is MoreThreadsViewModel more && thread?.Room == more.Room
            ? thread : entry.Item as ConversationViewModel;
        if (conversation == null || !SidebarEntries.Contains(entry))
            return;
        _selectedOccurrence = (conversation.Room, entry.Parent);
        if (SelectedConversation == conversation)
            UpdateSelection(SidebarEntries);
        else
            SelectedConversation = conversation;
    }

    private void UpdateSelection(IReadOnlyList<SidebarEntry> entries)
    {
        // Collapsing a branch hides its highlight. Only losing that occurrence moves it to another branch.
        if (_selectedOccurrence is { } occurrence && (occurrence.Room != SelectedConversation?.Room || !StillListed(occurrence.Room, occurrence.Parent)))
            _selectedOccurrence = null;
        var selected = entries.FirstOrDefault(e => e.Item == SelectedConversation &&
            (_selectedOccurrence == null || e.Parent == _selectedOccurrence.Value.Parent));
        if (selected != null)
            _selectedOccurrence = (SelectedConversation!.Room, selected.Parent);
        if (_selectedEntry != selected)
        {
            _selectedEntry?.IsSelected = false;
            _selectedEntry = selected;
            _selectedEntry?.IsSelected = _isSelected;
        }
    }

    private bool StillListed(RoomViewModel room, RoomGroupViewModel? parent) => parent == null ? room.IsFavourite
        : parent == RoomsGroup ? IsOutsideSpacesOrDirect(room)
        : _spaceGroups.ContainsKey(parent.Key) && parent.Space!.RoomIds.Contains(room.RoomId);

    private bool IsOutsideSpacesOrDirect(RoomViewModel room) => room.IsDirect || !_roomIdsInSpaces.Contains(room.RoomId);

    internal IEnumerable<RoomViewModel> RoomsOf(RoomGroupViewModel group) => group == AllRoomsGroup ? Rooms
        : group == RoomsGroup ? Rooms.Where(IsOutsideSpacesOrDirect)
        : group.SubtreeRoomIds.Select(FindRoom).OfType<RoomViewModel>();

    private void UpdateSpaceGroups()
    {
        var previous = _spaceGroups;
        _spaceGroups = [];
        var path = new HashSet<string>(StringComparer.Ordinal);
        var visited = new Dictionary<string, RoomGroupViewModel>(StringComparer.Ordinal);
        RoomGroupViewModel Visit(ChatSpaceInfo space, RoomGroupViewModel? parent)
        {
            // Room IDs have no spaces. Keep independent expansion state for each path.
            var key = parent == null ? space.SpaceId : $"{parent.Key} {space.SpaceId}";
            // A space can have several parents. Open the first path per root by default;
            // otherwise a chain of shared subspaces would generate exponentially many rows.
            var repeated = visited.TryGetValue(space.SpaceId, out var first);
            var group = previous.GetValueOrDefault(key) ?? new RoomGroupViewModel(this, key, space.Name, space.SpaceId, repeated);
            _spaceGroups.Add(key, group);
            if (repeated && group.IsCollapsed && group.Children.Count == 0)
            {
                group.UpdateSpace(space, [], first!.SubtreeRoomIds);
                return group;
            }
            visited.TryAdd(space.SpaceId, group);
            path.Add(space.SpaceId);
            var children = space.Subspaces.Where(id => !path.Contains(id)).Select(FindSpace).OfType<ChatSpaceInfo>()
                .Select(child => Visit(child, group)).ToList();
            path.Remove(space.SpaceId);
            group.UpdateSpace(space, children);
            return group;
        }
        var roots = new List<RoomGroupViewModel>();
        foreach (var root in RootSpaces)
        {
            visited.Clear();
            roots.Add(Visit(root, null));
        }
        _rootGroups = roots;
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
        AllRoomsGroup.RefreshUnread();
        RoomsGroup.RefreshUnread();
        foreach (var group in _spaceGroups.Values)
            group.RefreshUnread();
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
        foreach (var room in Rooms.Where(room => room.IsFavourite))
            AppendRoom(room, null, 0);
        var showAll = !ShowSpacesAtTopLevel && entries.Count > 0;
        if (showAll)
            Append(AllRoomsGroup, null, 0);
        if (!showAll || !AllRoomsGroup.IsCollapsed)
        {
            if (ShowSpacesAtTopLevel)
                AppendRooms();
            foreach (var space in _rootGroups)
                AppendSpace(space, null, showAll ? 1 : 0);
            if (!ShowSpacesAtTopLevel)
                AppendRooms();
        }
        UpdateSelection(entries);
        if (!SidebarEntries.SequenceEqual(entries))
            SidebarEntries = entries;

        void Append(object item, RoomGroupViewModel? parent, int depth)
        {
            var entry = previous.GetValueOrDefault((item, parent)) ?? new SidebarEntry(this, item, parent);
            entry.Depth = depth;
            entry.CanRemoveFromParent = item is RoomViewModel or RoomGroupViewModel && parent?.Space?.Permissions.ManageSpaceChildren == true;
            entry.ShowFavouriteStar = item is RoomViewModel { IsFavourite: true } && !entry.IsFavouriteShortcut;
            entries.Add(entry);
        }

        void AppendRooms()
        {
            if (ShowSpacesAtTopLevel)
            {
                if (!Rooms.Any(IsOutsideSpacesOrDirect))
                    return;
                Append(RoomsGroup, null, 0);
                if (RoomsGroup.IsCollapsed)
                    return;
            }
            foreach (var room in RoomsOf(RoomsGroup))
                AppendRoom(room, RoomsGroup, showAll || ShowSpacesAtTopLevel ? 1 : 0);
        }

        void AppendSpace(RoomGroupViewModel group, RoomGroupViewModel? parent, int depth)
        {
            Append(group, parent, depth);
            if (group.IsCollapsed)
                return;
            foreach (var id in group.Space!.RoomIds)
                if (FindRoom(id) is { } room)
                    AppendRoom(room, group, depth + 1);
            foreach (var child in group.Children)
                AppendSpace(child, group, depth + 1);
        }

        void AppendRoom(RoomViewModel room, RoomGroupViewModel? parent, int depth)
        {
            Append(room, parent, depth);
            if (!room.HasThreads)
                return;
            var active = room.ActiveThreads.ToList();
            var shown = active.Take(ThreadsShownPerRoom).ToList();
            if (SelectedConversation is ThreadViewModel selected && selected.Room == room && !shown.Contains(selected))
                shown.Add(selected);
            if (shown.Count == 0 && room.MoreThreads.Threads.Count == 0)
                return;
            foreach (var thread in shown)
                Append(thread, parent, depth);
            var more = active.Except(shown).ToList();
            if (!room.MoreThreads.Threads.SequenceEqual(more))
                room.MoreThreads.Threads = more;
            if (more.Count > 0)
                Append(room.MoreThreads, parent, depth);
        }
    }
}
