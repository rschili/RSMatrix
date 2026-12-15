using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

public enum ManageRoomsPage
{
    MyRooms = 0,
    Invites = 1,
    JoinRooms = 2,
}

/// <summary>
/// Central dialog for organizing joined spaces and rooms, handling pending invites and outgoing join requests,
/// and discovering rooms in your spaces or the public directory.
/// </summary>
public sealed partial class ManageRoomsViewModel : ObservableObject, IDisposable
{
    private const int PublicPageSize = 20;
    private const int SpacePageSize = 30;

    private readonly ChatViewModel _chat;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _lifetimeToken;
    private readonly HashSet<string> _collapsedSpaceIds = new(StringComparer.Ordinal);
    private CancellationTokenSource? _publicSearchLifetime;
    private CancellationTokenSource? _spaceDiscoverLifetime;
    private Func<CancellationToken, Task<ChatRoomDirectoryPage>>? _nextPublicPage;
    private bool _discoverLoaded;
    private bool _disposed;

    public ManageRoomsViewModel(ChatViewModel chat, Action close, ManageRoomsPage initialPage = ManageRoomsPage.MyRooms)
    {
        _chat = chat;
        _close = close;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _lifetimeToken = _lifetime.Token;
        ServerPlaceholder = string.IsNullOrEmpty(chat.ServerName) ? "matrix.org" : chat.ServerName;

        RefreshMyRooms();
        RefreshInvites();
        RefreshSentRequests();

        SelectedPageIndex = (int)initialPage;
        if (initialPage == ManageRoomsPage.JoinRooms)
            EnsureDiscoverLoaded();
    }

    public string ServerPlaceholder { get; }

    [ObservableProperty]
    public partial int SelectedPageIndex { get; set; }

    partial void OnSelectedPageIndexChanged(int value)
    {
        if (value == (int)ManageRoomsPage.JoinRooms)
            EnsureDiscoverLoaded();
    }

    // --- My rooms ---

    public ObservableCollection<ManagedRoomRowViewModel> SpaceTreeEntries { get; } = [];
    public ObservableCollection<ManagedRoomRowViewModel> StandaloneRooms { get; } = [];

    public bool HasSpaces => SpaceTreeEntries.Count > 0;
    public bool HasStandaloneRooms => StandaloneRooms.Count > 0;
    public bool ShowStandaloneHeading => HasSpaces && HasStandaloneRooms;
    public bool HasNoRooms => !HasSpaces && !HasStandaloneRooms;

    [ObservableProperty]
    public partial string? MyRoomsError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAddingToSpace), nameof(AddToSpaceTitle))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmAddToSpaceCommand))]
    public partial string? AddingToSpaceId { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddToSpaceTitle))]
    public partial string? AddingToSpaceName { get; private set; }

    public bool IsAddingToSpace => AddingToSpaceId != null;

    public string AddToSpaceTitle => AddingToSpaceName is { } name ? $"Add an existing room or space to {name}" : "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvailableRoomsToAdd))]
    public partial IReadOnlyList<SpaceCandidateOption> AvailableRoomsToAdd { get; private set; } = [];

    public bool HasAvailableRoomsToAdd => AvailableRoomsToAdd.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmAddToSpaceCommand))]
    public partial SpaceCandidateOption? SelectedRoomToAdd { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmAddToSpaceCommand))]
    public partial bool IsSavingSpaceChild { get; private set; }

    internal void RefreshMyRooms()
    {
        var allSpaces = _chat.GetAllSpaces();
        var spacesById = allSpaces.ToDictionary(s => s.SpaceId, StringComparer.Ordinal);
        var roots = _chat.GetRootSpaces();

        SpaceTreeEntries.Clear();
        var roomsInAnySpace = new HashSet<string>(StringComparer.Ordinal);
        var renderedSpaces = new HashSet<string>(StringComparer.Ordinal);

        void WalkSpace(ChatSpaceInfo space, string? parentSpaceId, bool canRemoveFromParent, int depth, HashSet<string> path)
        {
            if (!path.Add(space.SpaceId))
                return;
            renderedSpaces.Add(space.SpaceId);

            var childRooms = space.RoomIds
                .Select(_chat.FindRoom)
                .Where(r => r != null && !r.IsDirect)
                .Cast<RoomViewModel>()
                .ToList();
            var childSpaces = space.Subspaces
                .Select(id => spacesById.GetValueOrDefault(id))
                .Where(s => s != null && !path.Contains(s.SpaceId))
                .Cast<ChatSpaceInfo>()
                .ToList();

            foreach (var room in childRooms)
                roomsInAnySpace.Add(room.RoomId);

            var hasChildren = childRooms.Count > 0 || childSpaces.Count > 0;
            var isExpanded = !_collapsedSpaceIds.Contains(space.SpaceId);

            SpaceTreeEntries.Add(ManagedRoomRowViewModel.ForSpace(
                this, space, parentSpaceId, canRemoveFromParent, depth, hasChildren, isExpanded));

            if (isExpanded)
            {
                foreach (var room in childRooms)
                {
                    SpaceTreeEntries.Add(ManagedRoomRowViewModel.ForRoom(
                        this, room, space.SpaceId, space.Permissions.ManageSpaceChildren, depth + 1));
                }
                foreach (var sub in childSpaces)
                {
                    WalkSpace(sub, space.SpaceId, space.Permissions.ManageSpaceChildren, depth + 1, path);
                }
            }
            path.Remove(space.SpaceId);
        }

        foreach (var root in roots.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
            WalkSpace(root, parentSpaceId: null, canRemoveFromParent: false, depth: 0, new HashSet<string>(StringComparer.Ordinal));

        // Ensure every space's child rooms count as placed even if that space is collapsed.
        foreach (var space in allSpaces)
        {
            foreach (var roomId in space.RoomIds)
                roomsInAnySpace.Add(roomId);
        }

        StandaloneRooms.Clear();
        foreach (var room in _chat.Rooms
            .Where(r => !r.IsDirect && !roomsInAnySpace.Contains(r.RoomId))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            StandaloneRooms.Add(ManagedRoomRowViewModel.ForRoom(
                this, room, parentSpaceId: null, canRemoveFromParent: false, depth: 0));
        }

        if (AddingToSpaceId is { } addingId)
        {
            if (spacesById.TryGetValue(addingId, out var target) && target.Permissions.ManageSpaceChildren)
                PopulateCandidatesForSpace(target);
            else
                CancelAddToSpace();
        }

        OnPropertyChanged(nameof(HasSpaces));
        OnPropertyChanged(nameof(HasStandaloneRooms));
        OnPropertyChanged(nameof(ShowStandaloneHeading));
        OnPropertyChanged(nameof(HasNoRooms));
    }

    internal void ToggleSpaceExpanded(string spaceId)
    {
        if (!_collapsedSpaceIds.Add(spaceId))
            _collapsedSpaceIds.Remove(spaceId);
        RefreshMyRooms();
    }

    [RelayCommand]
    private void CreateRoom() => _chat.OpenCreateRoomDialog();

    [RelayCommand]
    private void CreateSpace() => _chat.AskToCreateSpace();

    internal void CreateRoomInSpace(string spaceId) => _chat.AskToCreateRoomInSpace(spaceId);

    internal void CreateSubspaceInSpace(string spaceId) => _chat.AskToCreateSpace(ParentSpaceIdOverride: spaceId);

    internal void StartAddingToSpace(string spaceId)
    {
        if (_chat.FindSpace(spaceId) is not { } space || !space.Permissions.ManageSpaceChildren)
            return;
        MyRoomsError = null;
        AddingToSpaceId = space.SpaceId;
        AddingToSpaceName = space.Name;
        PopulateCandidatesForSpace(space);
    }

    private void PopulateCandidatesForSpace(ChatSpaceInfo space)
    {
        var excludedIds = new HashSet<string>(StringComparer.Ordinal) { space.SpaceId };
        foreach (var roomId in space.RoomIds)
            excludedIds.Add(roomId);
        foreach (var subId in space.Subspaces)
            excludedIds.Add(subId);

        // Exclude ancestors so adding a space as a child cannot create a cycle.
        var allSpaces = _chat.GetAllSpaces();
        var spacesById = allSpaces.ToDictionary(s => s.SpaceId, StringComparer.Ordinal);
        var queue = new Queue<string>(space.ParentSpaces);
        while (queue.Count > 0)
        {
            var ancestorId = queue.Dequeue();
            if (!excludedIds.Add(ancestorId))
                continue;
            if (spacesById.TryGetValue(ancestorId, out var ancestor))
            {
                foreach (var parentId in ancestor.ParentSpaces)
                    queue.Enqueue(parentId);
            }
        }

        var candidates = new List<SpaceCandidateOption>();
        foreach (var room in _chat.Rooms
            .Where(r => !r.IsDirect && !excludedIds.Contains(r.RoomId))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            candidates.Add(new SpaceCandidateOption(room.RoomId, room.Name, IsSpace: false));
        }
        foreach (var otherSpace in allSpaces
            .Where(s => !excludedIds.Contains(s.SpaceId))
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            candidates.Add(new SpaceCandidateOption(otherSpace.SpaceId, $"{otherSpace.Name} (Space)", IsSpace: true));
        }
        AvailableRoomsToAdd = candidates;
        if (SelectedRoomToAdd == null || !candidates.Any(c => c.RoomId == SelectedRoomToAdd.RoomId))
            SelectedRoomToAdd = candidates.FirstOrDefault();
    }

    private bool CanConfirmAddToSpace() => !IsSavingSpaceChild && AddingToSpaceId != null && SelectedRoomToAdd != null;

    [RelayCommand(CanExecute = nameof(CanConfirmAddToSpace))]
    private async Task ConfirmAddToSpaceAsync()
    {
        if (AddingToSpaceId is not { } spaceId || SelectedRoomToAdd is not { } candidate)
            return;
        IsSavingSpaceChild = true;
        MyRoomsError = null;
        try
        {
            await _chat.Session.AddSpaceChildAsync(spaceId, candidate.RoomId, suggested: false, _lifetimeToken);
            CancelAddToSpace();
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            MyRoomsError = $"Couldn't add {candidate.DisplayName}: {ex.Message}";
        }
        finally
        {
            IsSavingSpaceChild = false;
        }
    }

    [RelayCommand]
    private void CancelAddToSpace()
    {
        AddingToSpaceId = null;
        AddingToSpaceName = null;
        AvailableRoomsToAdd = [];
        SelectedRoomToAdd = null;
    }

    internal void OpenRoom(string roomId)
    {
        _chat.OpenJoinedRoom(roomId);
        Close();
    }

    internal void OpenSettings(string id, bool isSpace)
    {
        if (isSpace)
            _chat.OpenSpaceSettings(id);
        else if (_chat.FindRoom(id) is { } room)
            _chat.OpenRoomSettings(room);
    }

    internal void Invite(string id, bool isSpace)
    {
        if (isSpace)
            _chat.AskToInviteToSpace(id);
        else if (_chat.FindRoom(id) is { } room)
            _chat.AskToInvite(room);
    }

    internal void RemoveFromParentSpace(string parentSpaceId, string childId, string childName, bool isSubspace)
        => _chat.AskToRemoveFromSpace(parentSpaceId, childId, childName, isSubspace);

    internal void Leave(string id, bool isSpace)
    {
        if (isSpace)
            _chat.OpenLeaveSpace(id);
        else if (_chat.FindRoom(id) is { } room)
            _chat.AskToLeave(room);
    }

    // --- Invites & sent requests ---

    public ObservableCollection<PendingInviteRowViewModel> PendingInvites { get; } = [];
    public ObservableCollection<SentJoinRequestRowViewModel> SentRequests { get; } = [];

    public int PendingInviteCount => PendingInvites.Count;
    public bool HasPendingInvites => PendingInvites.Count > 0;
    public bool HasNoInvites => PendingInvites.Count == 0;
    public bool HasNoSentRequests => SentRequests.Count == 0;

    [ObservableProperty]
    public partial string? InvitesError { get; private set; }

    internal void RefreshInvites()
    {
        PendingInvites.Clear();
        foreach (var invite in _chat.PendingInvites)
            PendingInvites.Add(new PendingInviteRowViewModel(this, invite));
        OnPropertyChanged(nameof(PendingInviteCount));
        OnPropertyChanged(nameof(HasPendingInvites));
        OnPropertyChanged(nameof(HasNoInvites));
    }

    internal void RefreshSentRequests()
    {
        SentRequests.Clear();
        foreach (var knocked in _chat.KnockedRooms)
            SentRequests.Add(new SentJoinRequestRowViewModel(this, knocked));
        OnPropertyChanged(nameof(HasNoSentRequests));

        foreach (var entry in _allSpaceEntries)
            entry.SyncKnocked(_chat.IsRoomKnocked(entry.RoomId));
        foreach (var entry in PublicEntries)
            entry.SyncKnocked(_chat.IsRoomKnocked(entry.Preview.RoomId));
    }

    internal async Task AcceptInviteAsync(PendingInviteRowViewModel row)
    {
        InvitesError = null;
        row.IsBusy = true;
        try
        {
            await _chat.AcceptPendingInviteAsync(row.Invite, openDiscoverForSpace: false);
            if (row.Invite.IsSpace)
            {
                SelectedPageIndex = (int)ManageRoomsPage.JoinRooms;
            }
            else
            {
                Close();
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            InvitesError = $"Joining {row.Name} failed: {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    internal async Task DeclineInviteAsync(PendingInviteRowViewModel row)
    {
        InvitesError = null;
        row.IsBusy = true;
        try
        {
            await _chat.DeclinePendingInviteAsync(row.Invite);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            InvitesError = $"Declining the invite failed: {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    internal async Task CancelSentRequestAsync(SentJoinRequestRowViewModel row)
    {
        InvitesError = null;
        row.IsBusy = true;
        try
        {
            await _chat.Session.WithdrawKnockAsync(row.RoomId, _lifetimeToken);
            SentRequests.Remove(row);
            OnPropertyChanged(nameof(HasNoSentRequests));
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            InvitesError = $"Cancelling the request to join {row.Name} failed: {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    // --- Join rooms ---

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PreviewAddressCommand))]
    public partial string AddressInput { get; set; } = "";

    private bool CanPreviewAddress() => !string.IsNullOrWhiteSpace(AddressInput);

    [RelayCommand(CanExecute = nameof(CanPreviewAddress))]
    private void PreviewAddress()
    {
        var target = AddressInput.Trim();
        if (target.Length == 0)
            return;
        AddressInput = "";
        if (_chat.TryOpenJoinedRoomLink(target))
        {
            Close();
            return;
        }
        _chat.OpenRoomPreview(target);
    }

    private readonly List<SpaceDiscoverEntryViewModel> _allSpaceEntries = [];
    private readonly List<(ChatSpaceInfo Space, Func<CancellationToken, Task<ChatSpaceDirectoryPage>> NextPage)> _moreSpacePages = [];
    private readonly List<ChatRoomPreview> _loadedPublicRooms = [];

    public ObservableCollection<SpaceDiscoverEntryViewModel> SpaceEntries { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPublicRoomsEmpty), nameof(CanJoinSuggested), nameof(CanLoadMoreSpaceRooms))]
    public partial bool IsLoadingSpaceRooms { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMoreSpaceRooms))]
    public partial bool IsLoadingMoreSpaceRooms { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoinSuggested))]
    public partial bool IsJoiningSuggested { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSpaceRoomsError))]
    public partial string? SpaceRoomsError { get; private set; }

    public bool HasSpaceRoomsError => !string.IsNullOrEmpty(SpaceRoomsError);
    public bool CanJoinSuggested => !IsLoadingSpaceRooms && !IsJoiningSuggested
        && SpaceEntries.Any(entry => entry.IsSuggested && entry.CanJoinDirectly);
    public bool CanLoadMoreSpaceRooms => !IsLoadingSpaceRooms && !IsLoadingMoreSpaceRooms
        && _moreSpacePages.Count > 0 && string.IsNullOrWhiteSpace(Server);

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial string Server { get; set; } = "";

    private ChatRoomDirectoryKind _kind = ChatRoomDirectoryKind.All;

    public bool IsAllKind
    {
        get => _kind == ChatRoomDirectoryKind.All;
        set => SelectKind(value, ChatRoomDirectoryKind.All);
    }

    public bool IsRoomsKind
    {
        get => _kind == ChatRoomDirectoryKind.Rooms;
        set => SelectKind(value, ChatRoomDirectoryKind.Rooms);
    }

    public bool IsSpacesKind
    {
        get => _kind == ChatRoomDirectoryKind.Spaces;
        set => SelectKind(value, ChatRoomDirectoryKind.Spaces);
    }

    private void SelectKind(bool isChecked, ChatRoomDirectoryKind kind)
    {
        if (!isChecked || _kind == kind)
            return;
        _kind = kind;
        OnPropertyChanged(nameof(IsAllKind));
        OnPropertyChanged(nameof(IsRoomsKind));
        OnPropertyChanged(nameof(IsSpacesKind));
        RebuildVisibleJoinEntries();
        _ = SearchPublicRoomsAsync();
    }

    public ObservableCollection<PublicRoomEntryViewModel> PublicEntries { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPublicRoomsEmpty), nameof(CanLoadMorePublicRooms))]
    public partial bool IsLoadingPublicRooms { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMorePublicRooms))]
    public partial bool IsLoadingMorePublicRooms { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPublicSummary))]
    public partial string? PublicSummaryText { get; private set; }

    public bool HasPublicSummary => PublicSummaryText != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPublicRoomsError), nameof(IsPublicRoomsEmpty))]
    public partial string? PublicRoomsError { get; private set; }

    public bool HasPublicRoomsError => PublicRoomsError != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMorePublicRooms))]
    public partial bool HasMorePublicRooms { get; private set; }

    public bool CanLoadMorePublicRooms => HasMorePublicRooms && !IsLoadingPublicRooms && !IsLoadingMorePublicRooms;

    public bool IsPublicRoomsEmpty => !IsLoadingPublicRooms && !IsLoadingSpaceRooms && PublicRoomsError == null
        && SpaceEntries.Count == 0 && PublicEntries.Count == 0;

    private void EnsureDiscoverLoaded()
    {
        if (_discoverLoaded || _disposed)
            return;
        _discoverLoaded = true;
        _ = LoadSpaceRoomsAsync();
        _ = SearchPublicRoomsAsync();
    }

    internal void OnSpacesChanged()
    {
        RefreshMyRooms();
        if (_discoverLoaded && !_disposed)
            _ = LoadSpaceRoomsAsync();
    }

    internal void OnRoomJoined(string roomId)
    {
        RefreshMyRooms();
        RefreshInvites();
        foreach (var entry in _allSpaceEntries)
        {
            if (entry.RoomId == roomId)
                entry.MarkJoined();
        }
        OnPropertyChanged(nameof(CanJoinSuggested));
        foreach (var entry in PublicEntries)
        {
            if (entry.Preview.RoomId == roomId)
                entry.MarkJoined();
        }
    }

    public async Task LoadSpaceRoomsAsync()
    {
        if (_disposed)
            return;
        _spaceDiscoverLifetime?.Cancel();
        _spaceDiscoverLifetime?.Dispose();
        _spaceDiscoverLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        var token = _spaceDiscoverLifetime.Token;

        var roots = _chat.GetRootSpaces()
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _allSpaceEntries.Clear();
        _moreSpacePages.Clear();
        SpaceEntries.Clear();
        SpaceRoomsError = null;
        OnPropertyChanged(nameof(CanJoinSuggested));
        OnPropertyChanged(nameof(CanLoadMoreSpaceRooms));
        OnPropertyChanged(nameof(IsPublicRoomsEmpty));

        if (roots.Count == 0)
        {
            IsLoadingSpaceRooms = false;
            return;
        }

        IsLoadingSpaceRooms = true;
        try
        {
            var errors = new List<string>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var space in roots)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var page = await _chat.Session.BrowseSpaceAsync(space.SpaceId, maxDepth: 3, suggestedOnly: false, SpacePageSize, token);
                    if (_spaceDiscoverLifetime?.Token != token)
                        return;
                    AppendSpacePage(space, page, seenIds);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"{space.Name}: {ex.Message}");
                }
            }
            if (_spaceDiscoverLifetime?.Token == token && errors.Count > 0)
                SpaceRoomsError = $"Couldn't load rooms from some spaces: {string.Join("; ", errors)}";
            if (_spaceDiscoverLifetime?.Token == token)
                RebuildVisibleJoinEntries();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (_spaceDiscoverLifetime?.Token == token)
            {
                IsLoadingSpaceRooms = false;
                OnPropertyChanged(nameof(CanJoinSuggested));
                OnPropertyChanged(nameof(CanLoadMoreSpaceRooms));
                OnPropertyChanged(nameof(IsPublicRoomsEmpty));
            }
        }
    }

    private void AppendSpacePage(ChatSpaceInfo space, ChatSpaceDirectoryPage page, HashSet<string> seenIds)
    {
        foreach (var entry in page.Rooms)
        {
            if (entry.IsJoined || entry.IsReplaced || !seenIds.Add(entry.Room.RoomId))
                continue;
            var isKnocked = entry.Room.IsKnocked || _chat.IsRoomKnocked(entry.Room.RoomId);
            _allSpaceEntries.Add(new SpaceDiscoverEntryViewModel(this, space.Name, entry, isKnocked));
        }
        if (page.HasMore && page.NextPage != null)
            _moreSpacePages.Add((space, page.NextPage));
    }

    [RelayCommand]
    public async Task LoadMoreSpaceRoomsAsync()
    {
        if (!CanLoadMoreSpaceRooms || _spaceDiscoverLifetime is not { } lifetime)
            return;
        var token = lifetime.Token;
        IsLoadingMoreSpaceRooms = true;
        SpaceRoomsError = null;
        try
        {
            var pending = _moreSpacePages.ToList();
            _moreSpacePages.Clear();
            var seenIds = _allSpaceEntries.Select(e => e.RoomId).ToHashSet(StringComparer.Ordinal);
            foreach (var (space, nextPage) in pending)
            {
                token.ThrowIfCancellationRequested();
                var page = await nextPage(token);
                if (_spaceDiscoverLifetime?.Token != token)
                    return;
                AppendSpacePage(space, page, seenIds);
            }
            if (_spaceDiscoverLifetime?.Token == token)
                RebuildVisibleJoinEntries();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_spaceDiscoverLifetime?.Token == token)
                SpaceRoomsError = $"Couldn't load more rooms from your spaces: {ex.Message}";
        }
        finally
        {
            if (_spaceDiscoverLifetime?.Token == token)
            {
                IsLoadingMoreSpaceRooms = false;
                OnPropertyChanged(nameof(CanLoadMoreSpaceRooms));
            }
        }
    }

    [RelayCommand]
    public async Task JoinSuggestedAsync()
    {
        var suggested = SpaceEntries.Where(entry => entry.IsSuggested && entry.CanJoinDirectly).ToList();
        if (suggested.Count == 0)
            return;
        IsJoiningSuggested = true;
        SpaceRoomsError = null;
        try
        {
            foreach (var entry in suggested)
                await entry.JoinSilentlyAsync(_lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        finally
        {
            IsJoiningSuggested = false;
            OnPropertyChanged(nameof(CanJoinSuggested));
        }
    }

    private void RebuildVisibleJoinEntries()
    {
        SpaceEntries.Clear();
        var showSpaceRooms = string.IsNullOrWhiteSpace(Server);
        var query = string.IsNullOrWhiteSpace(Query) ? null : Query.Trim();
        var shownSpaceRoomIds = new HashSet<string>(StringComparer.Ordinal);
        if (showSpaceRooms)
        {
            foreach (var entry in _allSpaceEntries)
            {
                if (_kind == ChatRoomDirectoryKind.Rooms && entry.IsSpace)
                    continue;
                if (_kind == ChatRoomDirectoryKind.Spaces && !entry.IsSpace)
                    continue;
                if (query != null && !MatchesQuery(entry, query))
                    continue;
                SpaceEntries.Add(entry);
                shownSpaceRoomIds.Add(entry.RoomId);
            }
        }

        PublicEntries.Clear();
        foreach (var room in _loadedPublicRooms)
        {
            if (shownSpaceRoomIds.Contains(room.RoomId))
                continue;
            var isKnocked = room.IsKnocked || _chat.IsRoomKnocked(room.RoomId);
            var isJoined = room.IsJoined || _chat.FindRoom(room.RoomId) != null || _chat.FindSpace(room.RoomId) != null;
            PublicEntries.Add(new PublicRoomEntryViewModel(this, room, isJoined, isKnocked));
        }

        OnPropertyChanged(nameof(CanJoinSuggested));
        OnPropertyChanged(nameof(CanLoadMoreSpaceRooms));
        OnPropertyChanged(nameof(IsPublicRoomsEmpty));
    }

    private static bool MatchesQuery(SpaceDiscoverEntryViewModel entry, string query)
        => entry.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || (entry.Topic?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true)
            || (entry.Address?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true)
            || entry.SpaceName.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    internal void NotifyJoinSuggestedChanged() => OnPropertyChanged(nameof(CanJoinSuggested));

    internal async Task JoinSpaceEntryAsync(SpaceDiscoverEntryViewModel entry, CancellationToken ct)
    {
        SpaceRoomsError = null;
        if (entry.IsJoined)
        {
            if (!entry.IsSpace)
                OpenRoom(entry.RoomId);
            return;
        }
        if (entry.IsKnocked)
        {
            await _chat.Session.WithdrawKnockAsync(entry.RoomId, ct);
            entry.SyncKnocked(false);
            return;
        }
        if (!entry.CanJoinDirectly && entry.Entry.Room.JoinRule is ChatJoinRule.Knock or ChatJoinRule.KnockRestricted)
        {
            _chat.OpenRoomPreview(entry.Entry.Room.CanonicalAlias ?? entry.RoomId, entry.Entry.Room);
            return;
        }
        await entry.Entry.JoinAsync(ct);
        entry.MarkJoined();
    }

    internal void PreviewSpaceEntry(SpaceDiscoverEntryViewModel entry)
        => _chat.OpenRoomPreview(entry.Entry.Room.CanonicalAlias ?? entry.RoomId, entry.Entry.Room);

    internal void ReportSpaceRoomsError(string message) => SpaceRoomsError = message;

    [RelayCommand]
    public async Task SearchPublicRoomsAsync()
    {
        if (_disposed)
            return;
        _publicSearchLifetime?.Cancel();
        _publicSearchLifetime?.Dispose();
        _publicSearchLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        var token = _publicSearchLifetime.Token;

        IsLoadingPublicRooms = true;
        PublicRoomsError = null;
        PublicSummaryText = null;
        HasMorePublicRooms = false;
        _nextPublicPage = null;
        _loadedPublicRooms.Clear();
        RebuildVisibleJoinEntries();

        try
        {
            var term = string.IsNullOrWhiteSpace(Query) ? null : Query.Trim();
            var server = string.IsNullOrWhiteSpace(Server) ? null : Server.Trim();
            var page = await _chat.Session.BrowseRoomDirectoryAsync(term, server, _kind, PublicPageSize, token);
            if (_publicSearchLifetime?.Token != token)
                return;
            ApplyPublicPage(page);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_publicSearchLifetime?.Token == token)
                PublicRoomsError = $"Couldn't load public rooms: {ex.Message}";
        }
        finally
        {
            if (_publicSearchLifetime?.Token == token)
            {
                IsLoadingPublicRooms = false;
                OnPropertyChanged(nameof(IsPublicRoomsEmpty));
            }
        }
    }

    [RelayCommand]
    public async Task LoadMorePublicRoomsAsync()
    {
        if (!CanLoadMorePublicRooms || _nextPublicPage is not { } nextPage || _publicSearchLifetime is not { } search)
            return;
        var token = search.Token;
        IsLoadingMorePublicRooms = true;
        PublicRoomsError = null;
        try
        {
            var page = await nextPage(token);
            if (_publicSearchLifetime?.Token != token)
                return;
            ApplyPublicPage(page);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_publicSearchLifetime?.Token == token)
                PublicRoomsError = $"Couldn't load more rooms: {ex.Message}";
        }
        finally
        {
            if (_publicSearchLifetime?.Token == token)
                IsLoadingMorePublicRooms = false;
        }
    }

    private void ApplyPublicPage(ChatRoomDirectoryPage page)
    {
        _loadedPublicRooms.AddRange(page.Rooms);
        _nextPublicPage = page.NextPage;
        HasMorePublicRooms = page.HasMore;
        PublicSummaryText = page.TotalEstimate is { } total
            ? total == 1 ? "1 room" : $"About {total} rooms"
            : null;
        RebuildVisibleJoinEntries();
    }

    internal async Task JoinPublicEntryAsync(PublicRoomEntryViewModel entry)
    {
        var target = entry.Preview.CanonicalAlias ?? entry.Preview.RoomId;
        entry.IsBusy = true;
        PublicRoomsError = null;
        try
        {
            var joinedId = await _chat.Session.JoinRoomAsync(target, _lifetimeToken);
            entry.MarkJoined();
            if (!entry.IsSpace)
            {
                _chat.OpenWhenJoined(joinedId);
                Close();
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            PublicRoomsError = $"Joining {entry.DisplayName} failed: {ex.Message}";
        }
        finally
        {
            entry.IsBusy = false;
        }
    }

    internal async Task CancelPublicEntryKnockAsync(PublicRoomEntryViewModel entry)
    {
        entry.IsBusy = true;
        PublicRoomsError = null;
        try
        {
            await _chat.Session.WithdrawKnockAsync(entry.Preview.RoomId, _lifetimeToken);
            entry.SyncKnocked(false);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            PublicRoomsError = $"Cancelling the request to join {entry.DisplayName} failed: {ex.Message}";
        }
        finally
        {
            entry.IsBusy = false;
        }
    }

    internal void PreviewPublicEntry(PublicRoomEntryViewModel entry)
    {
        var target = entry.Preview.CanonicalAlias ?? entry.Preview.RoomId;
        _chat.OpenRoomPreview(target, entry.Preview);
    }

    internal bool IsRoomKnocked(string roomId) => _chat.IsRoomKnocked(roomId);

    internal CancellationToken LifetimeToken => _lifetimeToken;

    [RelayCommand]
    private void Close()
    {
        Dispose();
        _close();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _publicSearchLifetime?.Cancel();
        _publicSearchLifetime?.Dispose();
        _publicSearchLifetime = null;
        _spaceDiscoverLifetime?.Cancel();
        _spaceDiscoverLifetime?.Dispose();
        _spaceDiscoverLifetime = null;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}

/// <summary>A row in Manage rooms → My rooms (either a space/subspace or a room).</summary>
public sealed partial class ManagedRoomRowViewModel : ObservableObject
{
    private readonly ManageRoomsViewModel _owner;

    private ManagedRoomRowViewModel(ManageRoomsViewModel owner, string roomId, string name, string? topic, string? avatarUrl,
        bool isSpace, bool isEncrypted, bool isUpgraded, string? parentSpaceId, bool canRemoveFromParent,
        bool canManageChildren, bool canInvite, int depth, bool hasChildren, bool isExpanded, bool isInSpaceTree)
    {
        _owner = owner;
        RoomId = roomId;
        Name = name;
        Topic = topic;
        AvatarUrl = avatarUrl;
        IsSpace = isSpace;
        IsEncrypted = isEncrypted;
        IsUpgraded = isUpgraded;
        ParentSpaceId = parentSpaceId;
        CanRemoveFromParent = canRemoveFromParent;
        CanManageChildren = canManageChildren;
        CanInvite = canInvite;
        Depth = depth;
        HasChildren = hasChildren;
        IsExpanded = isExpanded;
        IsInSpaceTree = isInSpaceTree;
    }

    internal static ManagedRoomRowViewModel ForSpace(ManageRoomsViewModel owner, ChatSpaceInfo space, string? parentSpaceId,
        bool canRemoveFromParent, int depth, bool hasChildren, bool isExpanded)
        => new(owner, space.SpaceId, space.Name, space.Topic, space.AvatarUrl, isSpace: true, isEncrypted: false,
            isUpgraded: space.IsUpgraded, parentSpaceId, canRemoveFromParent,
            canManageChildren: space.Permissions.ManageSpaceChildren, canInvite: space.Permissions.Invite,
            depth, hasChildren, isExpanded, isInSpaceTree: true);

    internal static ManagedRoomRowViewModel ForRoom(ManageRoomsViewModel owner, RoomViewModel room, string? parentSpaceId,
        bool canRemoveFromParent, int depth)
        => new(owner, room.RoomId, room.Name, room.Topic, room.AvatarUrl, isSpace: false, isEncrypted: room.IsEncrypted,
            isUpgraded: room.IsUpgraded, parentSpaceId, canRemoveFromParent,
            canManageChildren: false, canInvite: room.Permissions.Invite,
            depth, hasChildren: false, isExpanded: false, isInSpaceTree: parentSpaceId != null);

    public string RoomId { get; }
    public string Name { get; }
    public string? Topic { get; }
    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);
    public string? AvatarUrl { get; }
    public bool IsSpace { get; }
    public bool IsRoom => !IsSpace;
    public bool IsEncrypted { get; }
    public bool IsUpgraded { get; }
    public string? ParentSpaceId { get; }
    public bool HasParentSpace => ParentSpaceId != null;
    public bool CanRemoveFromParent { get; }
    public bool CanManageChildren { get; }
    public bool CanInvite { get; }
    public int Depth { get; }
    public bool HasChildren { get; }
    public bool IsExpanded { get; }
    public bool IsInSpaceTree { get; }

    public string TypeLabel => IsSpace ? "Space" : "Room";
    public string SettingsLabel => IsSpace ? "Space settings…" : "Room settings…";
    public string LeaveLabel => IsSpace ? (ParentSpaceId != null ? "Leave subspace…" : "Leave space…") : "Leave room…";
    public Thickness IndentMargin => new(Depth * 20, 0, 0, 0);

    [RelayCommand]
    private void ToggleExpand() => _owner.ToggleSpaceExpanded(RoomId);

    [RelayCommand]
    private void Open()
    {
        if (!IsSpace)
            _owner.OpenRoom(RoomId);
    }

    [RelayCommand(CanExecute = nameof(CanManageChildren))]
    private void CreateRoomInSpace() => _owner.CreateRoomInSpace(RoomId);

    [RelayCommand(CanExecute = nameof(CanManageChildren))]
    private void CreateSubspace() => _owner.CreateSubspaceInSpace(RoomId);

    [RelayCommand(CanExecute = nameof(CanManageChildren))]
    private void AddExistingRoom() => _owner.StartAddingToSpace(RoomId);

    [RelayCommand(CanExecute = nameof(CanInvite))]
    private void Invite() => _owner.Invite(RoomId, IsSpace);

    [RelayCommand]
    private void OpenSettings() => _owner.OpenSettings(RoomId, IsSpace);

    [RelayCommand(CanExecute = nameof(CanRemoveFromParent))]
    private void RemoveFromSpace()
    {
        if (ParentSpaceId != null)
            _owner.RemoveFromParentSpace(ParentSpaceId, RoomId, Name, IsSpace);
    }

    [RelayCommand]
    private void Leave() => _owner.Leave(RoomId, IsSpace);
}

/// <summary>An existing room or space that can be added to a space.</summary>
public sealed record SpaceCandidateOption(string RoomId, string DisplayName, bool IsSpace)
{
    public override string ToString() => DisplayName;
}

/// <summary>A pending invite row in Manage rooms → Invites.</summary>
public sealed partial class PendingInviteRowViewModel(ManageRoomsViewModel owner, InviteReceived invite) : ObservableObject
{
    internal InviteReceived Invite => invite;
    public string RoomId => invite.RoomId;
    public string Name => invite.Name;
    public string? Topic => invite.Topic;
    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);
    public bool IsDirect => invite.IsDirect;
    public bool IsSpace => invite.IsSpace;
    public string TypeLabel => invite.IsDirect ? "Direct message" : invite.IsSpace ? "Space" : "Room";
    public string InviterText => $"Invited by {invite.From.DisplayName}";
    public string InviterId => invite.From.UserId;
    public string? AvatarUrl => invite.IsDirect ? invite.From.AvatarUrl : null;
    public string ColorSeed => invite.IsDirect ? invite.From.UserId : invite.RoomId;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand), nameof(DeclineCommand))]
    public partial bool IsBusy { get; internal set; }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private Task AcceptAsync() => owner.AcceptInviteAsync(this);

    [RelayCommand(CanExecute = nameof(CanAct))]
    private Task DeclineAsync() => owner.DeclineInviteAsync(this);

    private bool CanAct() => !IsBusy;
}

/// <summary>An outgoing join request (knocked room) row in Manage rooms → Invites.</summary>
public sealed partial class SentJoinRequestRowViewModel(ManageRoomsViewModel owner, ChatKnockedRoom room) : ObservableObject
{
    public string RoomId => room.RoomId;
    public string Name => room.DisplayName;
    public string? Topic => room.Topic;
    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);
    public string? AvatarUrl => room.AvatarUrl;
    public string? Address => room.CanonicalAlias;
    public bool HasAddress => !string.IsNullOrWhiteSpace(Address);
    public bool IsEncrypted => room.IsEncrypted;
    public bool IsSpace => room.IsSpace;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelRequestCommand))]
    public partial bool IsBusy { get; internal set; }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private Task CancelRequestAsync() => owner.CancelSentRequestAsync(this);

    private bool CanCancel() => !IsBusy;
}

/// <summary>An available room or subspace inside a joined space, listed at the top of Manage rooms → Join rooms.</summary>
public sealed partial class SpaceDiscoverEntryViewModel : ObservableObject
{
    private readonly ManageRoomsViewModel _owner;

    public SpaceDiscoverEntryViewModel(ManageRoomsViewModel owner, string spaceName,
        ChatSpaceDirectoryEntry entry, bool isKnocked)
    {
        _owner = owner;
        SpaceName = spaceName;
        Entry = entry;
        IsJoined = entry.IsJoined;
        IsKnocked = isKnocked;
    }

    internal ChatSpaceDirectoryEntry Entry { get; }
    public string SpaceName { get; }
    public string SpaceLabel => $"In {SpaceName}";
    public string RoomId => Entry.Room.RoomId;
    public string DisplayName => Entry.Room.DisplayName;
    public string? Topic => Entry.Room.Topic;
    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);
    public string? Address => Entry.Room.CanonicalAlias;
    public bool HasAddress => !string.IsNullOrWhiteSpace(Address);
    public string? AvatarUrl => Entry.Room.AvatarUrl;
    public bool IsSpace => Entry.Room.IsSpace;
    public bool IsSuggested => Entry.IsSuggested;
    public bool IsEncrypted => Entry.Room.IsEncrypted == true;
    public bool IsUpgraded => Entry.ReplacementRoomId != null && !Entry.IsReplaced;
    public bool ShowPendingBadge => IsKnocked && !IsJoined;
    public bool ShowJoinedBadge => IsJoined && IsSpace;
    public bool ShowActionButton => !(IsJoined && IsSpace);

    public string MemberCountText => Entry.Room.MemberCount == 1 ? "1 member" : $"{Entry.Room.MemberCount} members";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct), nameof(CanJoinDirectly), nameof(ShowPendingBadge), nameof(ShowJoinedBadge), nameof(ShowActionButton))]
    public partial bool IsJoined { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct), nameof(CanJoinDirectly), nameof(ShowPendingBadge))]
    public partial bool IsKnocked { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct))]
    public partial bool IsBusy { get; private set; }

    public bool CanJoinDirectly => !IsJoined && !IsKnocked && Entry.Room.JoinRule switch
    {
        ChatJoinRule.Public => true,
        ChatJoinRule.Restricted => Entry.Room.CanJoinRestricted,
        ChatJoinRule.KnockRestricted => Entry.Room.CanJoinRestricted,
        _ => false,
    };

    public bool CanAct => !IsBusy && ((IsJoined && !IsSpace) || IsKnocked || CanJoinDirectly
        || Entry.Room.JoinRule is ChatJoinRule.Knock or ChatJoinRule.KnockRestricted);

    public string ActionText => IsBusy ? (IsKnocked ? "Cancelling…" : "Joining…")
        : IsJoined ? (IsSpace ? "Joined" : "Open")
        : IsKnocked ? "Cancel request"
        : CanJoinDirectly ? "Join"
        : Entry.Room.JoinRule is ChatJoinRule.Knock or ChatJoinRule.KnockRestricted ? "Ask to join…"
        : "Invite only";

    internal void MarkJoined()
    {
        IsJoined = true;
        IsKnocked = false;
        _owner.NotifyJoinSuggestedChanged();
    }

    internal void SyncKnocked(bool knocked)
    {
        if (!IsJoined)
            IsKnocked = knocked;
    }

    [RelayCommand]
    private async Task ActAsync()
    {
        if (!CanAct)
            return;
        IsBusy = true;
        try
        {
            await _owner.JoinSpaceEntryAsync(this, _owner.LifetimeToken);
        }
        catch (OperationCanceledException) when (_owner.LifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _owner.ReportSpaceRoomsError($"Couldn't update {DisplayName}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void PreviewRoom() => _owner.PreviewSpaceEntry(this);

    internal async Task JoinSilentlyAsync(CancellationToken ct)
    {
        if (!CanJoinDirectly)
            return;
        IsBusy = true;
        try
        {
            await Entry.JoinAsync(ct);
            MarkJoined();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _owner.ReportSpaceRoomsError($"Couldn't join {DisplayName}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>A public room directory entry in Manage rooms → Discover.</summary>
public sealed partial class PublicRoomEntryViewModel : ObservableObject
{
    private readonly ManageRoomsViewModel _owner;

    public PublicRoomEntryViewModel(ManageRoomsViewModel owner, ChatRoomPreview preview, bool isJoined, bool isKnocked)
    {
        _owner = owner;
        Preview = preview;
        IsJoined = isJoined;
        IsKnocked = isKnocked;
    }

    public ChatRoomPreview Preview { get; }
    public string DisplayName => Preview.DisplayName;
    public string? Topic => Preview.Topic;
    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);
    public string? Address => Preview.CanonicalAlias;
    public bool HasAddress => !string.IsNullOrWhiteSpace(Address);
    public string? AvatarUrl => Preview.AvatarUrl;
    public string ColorSeed => Preview.RoomId;
    public bool IsSpace => Preview.IsSpace;
    public string MemberCountText => Preview.MemberCount == 1 ? "1 member" : $"{Preview.MemberCount} members";
    public bool ShowPendingBadge => IsKnocked && !IsJoined;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct), nameof(ShowPendingBadge))]
    public partial bool IsJoined { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct), nameof(ShowPendingBadge))]
    public partial bool IsKnocked { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct))]
    public partial bool IsBusy { get; internal set; }

    private bool CanJoinDirectly => !IsJoined && !IsKnocked && Preview.JoinRule switch
    {
        ChatJoinRule.Public => true,
        ChatJoinRule.Restricted => Preview.CanJoinRestricted,
        ChatJoinRule.KnockRestricted => Preview.CanJoinRestricted,
        _ => false,
    };

    private bool CanAskToJoin => !IsJoined && !IsKnocked && !CanJoinDirectly
        && Preview.JoinRule is ChatJoinRule.Knock or ChatJoinRule.KnockRestricted;

    public bool CanAct => !IsBusy && ((IsJoined && !IsSpace) || IsKnocked || CanJoinDirectly || CanAskToJoin);

    public string ActionText => IsBusy ? (IsKnocked ? "Cancelling…" : "Joining…")
        : IsJoined ? (IsSpace ? "Joined" : "Open")
        : IsKnocked ? "Cancel request"
        : CanJoinDirectly ? "Join"
        : CanAskToJoin ? "Ask to join…"
        : "Invite only";

    internal void MarkJoined()
    {
        IsJoined = true;
        IsKnocked = false;
    }

    internal void SyncKnocked(bool knocked)
    {
        if (!IsJoined)
            IsKnocked = knocked;
    }

    [RelayCommand]
    private async Task ActAsync()
    {
        if (!CanAct)
            return;
        if (IsJoined)
        {
            if (!IsSpace)
                _owner.OpenRoom(Preview.RoomId);
            return;
        }
        if (IsKnocked)
        {
            await _owner.CancelPublicEntryKnockAsync(this);
            return;
        }
        if (CanAskToJoin)
        {
            _owner.PreviewPublicEntry(this);
            return;
        }
        await _owner.JoinPublicEntryAsync(this);
    }

    [RelayCommand]
    private void PreviewRoom() => _owner.PreviewPublicEntry(this);
}
