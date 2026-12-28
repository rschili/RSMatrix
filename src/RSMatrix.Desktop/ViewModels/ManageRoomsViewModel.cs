using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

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
    private RoomDirectoryPage? _publicPage;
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

    public string AccountId => _chat.CurrentUser.UserId;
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
    private partial Room? AddingToSpace { get; set; }

    public bool IsAddingToSpace => AddingToSpace != null;

    public string AddToSpaceTitle => AddingToSpace is { } space ? $"Add an existing room or space to {space.DisplayName}" : "";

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
        SpaceTreeEntries.Clear();
        var path = new HashSet<string>(StringComparer.Ordinal);

        void WalkSpace(ChatSpaceInfo space, string? parentSpaceId, bool canRemoveFromParent, int depth)
        {
            if (!path.Add(space.SpaceId))
                return;

            var childRooms = space.RoomIds.Select(_chat.FindRoom).OfType<RoomViewModel>().Where(r => !r.IsDirect).ToList();
            var childSpaces = space.Subspaces.Where(id => !path.Contains(id)).Select(_chat.FindSpace).OfType<ChatSpaceInfo>().ToList();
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
                    WalkSpace(sub, space.SpaceId, space.Permissions.ManageSpaceChildren, depth + 1);
                }
            }
            path.Remove(space.SpaceId);
        }

        foreach (var root in _chat.RootSpaces.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
            WalkSpace(root, parentSpaceId: null, canRemoveFromParent: false, depth: 0);

        StandaloneRooms.Clear();
        foreach (var room in _chat.StandaloneRooms.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            StandaloneRooms.Add(ManagedRoomRowViewModel.ForRoom(
                this, room, parentSpaceId: null, canRemoveFromParent: false, depth: 0));
        }

        if (AddingToSpace is { } addingTo)
        {
            if (_chat.FindSpace(addingTo.RoomId.Full) is { Permissions.ManageSpaceChildren: true } target)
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

    internal void CreateSubspaceInSpace(string spaceId) => _chat.AskToCreateSpace(parentSpaceId: spaceId);

    internal void StartAddingToSpace(string spaceId)
    {
        if (_chat.FindSpace(spaceId) is not { } space || !space.Permissions.ManageSpaceChildren)
            return;
        MyRoomsError = null;
        PopulateCandidatesForSpace(space);
    }

    private void PopulateCandidatesForSpace(ChatSpaceInfo space)
    {
        AddingToSpace = space.Space;
        var excludedIds = new HashSet<string>(StringComparer.Ordinal) { space.SpaceId };
        excludedIds.UnionWith(space.RoomIds);
        excludedIds.UnionWith(space.Subspaces);

        // Exclude ancestors so adding a space as a child cannot create a cycle.
        var queue = new Queue<string>(space.ParentSpaces);
        while (queue.Count > 0)
        {
            var ancestorId = queue.Dequeue();
            if (!excludedIds.Add(ancestorId))
                continue;
            if (_chat.FindSpace(ancestorId) is { } ancestor)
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
            candidates.Add(new SpaceCandidateOption(room.Model.RoomId, room.Name));
        }
        foreach (var otherSpace in _chat.AllSpaces
            .Where(s => !excludedIds.Contains(s.SpaceId))
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            candidates.Add(new SpaceCandidateOption(otherSpace.Space.RoomId, $"{otherSpace.Name} (Space)"));
        }
        AvailableRoomsToAdd = candidates;
        if (SelectedRoomToAdd == null || !candidates.Any(c => c.RoomId == SelectedRoomToAdd.RoomId))
            SelectedRoomToAdd = candidates.FirstOrDefault();
    }

    private bool CanConfirmAddToSpace() => !IsSavingSpaceChild && IsAddingToSpace && SelectedRoomToAdd != null;

    [RelayCommand(CanExecute = nameof(CanConfirmAddToSpace))]
    private async Task ConfirmAddToSpaceAsync()
    {
        if (AddingToSpace is not { } space || SelectedRoomToAdd is not { } candidate)
            return;
        IsSavingSpaceChild = true;
        MyRoomsError = null;
        try
        {
            await space.AddChildAsync(candidate.RoomId, cancellationToken: _lifetimeToken);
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
        AddingToSpace = null;
        AvailableRoomsToAdd = [];
        SelectedRoomToAdd = null;
    }

    internal void OpenRoom(string roomId)
    {
        _chat.OpenWhenJoined(roomId);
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

        RefreshDirectoryAccess(knocksChanged: true);
    }

    private void RefreshDirectoryAccess(bool knocksChanged = false)
    {
        foreach (var entry in _allSpaceEntries.Concat(_allPublicEntries))
            entry.Access = _chat.GetRoomAccess(entry.Preview, pendingKnock: !knocksChanged && entry.IsKnocked);
        OnPropertyChanged(nameof(CanJoinSuggested));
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
            await _chat.WithdrawKnockAsync(row.Room.RoomId, _lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            InvitesError = $"Canceling the request to join {row.Name} failed: {ex.Message}";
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
        if (RoomLink.TryParse(target, out var link) && _chat.TryOpenJoinedRoom(link!.RoomIdOrAlias))
        {
            Close();
            return;
        }
        _chat.OpenRoomPreview(target);
    }

    private readonly List<DirectoryEntryViewModel> _allSpaceEntries = [];
    private readonly List<(ChatSpaceInfo Space, SpaceDirectoryPage? Page)> _spacePages = [];
    private readonly List<DirectoryEntryViewModel> _allPublicEntries = [];

    public ObservableCollection<DirectoryEntryViewModel> SpaceEntries { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPublicRoomsEmpty), nameof(CanJoinSuggested), nameof(CanLoadMoreSpaceRooms))]
    public partial bool IsLoadingSpaceRooms { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoinSuggested))]
    public partial bool IsJoiningSuggested { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSpaceRoomsError))]
    public partial string? SpaceRoomsError { get; private set; }

    public bool HasSpaceRoomsError => !string.IsNullOrEmpty(SpaceRoomsError);
    public bool CanJoinSuggested => !IsLoadingSpaceRooms && !IsJoiningSuggested
        && SpaceEntries.Any(entry => entry.IsSuggested && entry.CanJoinDirectly);
    public bool CanLoadMoreSpaceRooms => !IsLoadingSpaceRooms && _spacePages.Count > 0 && string.IsNullOrWhiteSpace(Server);

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial string Server { get; set; } = "";

    private RoomDirectoryKind _kind = RoomDirectoryKind.All;

    public bool IsAllKind
    {
        get => _kind == RoomDirectoryKind.All;
        set => SelectKind(value, RoomDirectoryKind.All);
    }

    public bool IsRoomsKind
    {
        get => _kind == RoomDirectoryKind.Rooms;
        set => SelectKind(value, RoomDirectoryKind.Rooms);
    }

    public bool IsSpacesKind
    {
        get => _kind == RoomDirectoryKind.Spaces;
        set => SelectKind(value, RoomDirectoryKind.Spaces);
    }

    private void SelectKind(bool isChecked, RoomDirectoryKind kind)
    {
        if (!isChecked || _kind == kind)
            return;
        _kind = kind;
        OnPropertyChanged(nameof(IsAllKind));
        OnPropertyChanged(nameof(IsRoomsKind));
        OnPropertyChanged(nameof(IsSpacesKind));
        _ = SearchPublicRoomsAsync();
    }

    public ObservableCollection<DirectoryEntryViewModel> PublicEntries { get; } = [];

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
        OnMembershipChanged();
        if (_discoverLoaded && !_disposed)
            _ = LoadSpaceRoomsAsync();
    }

    internal void OnMembershipChanged()
    {
        RefreshMyRooms();
        RefreshDirectoryAccess();
    }

    private Task LoadSpaceRoomsAsync()
    {
        _spaceDiscoverLifetime?.Cancel();
        _spaceDiscoverLifetime?.Dispose();
        _spaceDiscoverLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        _allSpaceEntries.Clear();
        _spacePages.Clear();
        foreach (var space in _chat.RootSpaces.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
            _spacePages.Add((space, null));
        SpaceEntries.Clear();
        return LoadSpacePagesAsync(_spaceDiscoverLifetime.Token);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public Task LoadMoreSpaceRoomsAsync() => CanLoadMoreSpaceRooms && _spaceDiscoverLifetime != null
        ? LoadSpacePagesAsync(_spaceDiscoverLifetime.Token) : Task.CompletedTask;

    private async Task LoadSpacePagesAsync(CancellationToken token)
    {
        IsLoadingSpaceRooms = true;
        SpaceRoomsError = null;
        var pending = _spacePages.ToList();
        _spacePages.Clear();
        var seenIds = _allSpaceEntries.Select(e => e.RoomId).ToHashSet(StringComparer.Ordinal);
        var errors = new List<string>();
        foreach (var (space, previous) in pending)
        {
            try
            {
                var page = previous == null
                    ? await space.Space.BrowseSpaceAsync(maxDepth: 3, limit: SpacePageSize, cancellationToken: token)
                    : await previous.GetNextAsync(token);
                if (token.IsCancellationRequested)
                    return;
                foreach (var entry in page.Rooms)
                {
                    if (!entry.IsJoined && !entry.IsReplaced && seenIds.Add(entry.Room.RoomId.Full))
                        _allSpaceEntries.Add(new(this, entry.Room, _chat.GetRoomAccess(entry.Room), entry, space.Name));
                }
                if (page.HasMore)
                    _spacePages.Add((space, page));
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                    return;
                errors.Add($"{space.Name}: {ex.Message}");
            }
        }
        if (errors.Count > 0)
            SpaceRoomsError = $"Couldn't load rooms from some spaces: {string.Join("; ", errors)}";
        RebuildVisibleJoinEntries();
        IsLoadingSpaceRooms = false;
    }

    [RelayCommand]
    public async Task JoinSuggestedAsync()
    {
        if (!CanJoinSuggested)
            return;
        IsJoiningSuggested = true;
        SpaceRoomsError = null;
        try
        {
            foreach (var entry in SpaceEntries.Where(e => e.IsSuggested).ToList())
            {
                if (_disposed)
                    return;
                if (entry.CanJoinDirectly)
                    await ActAsync(entry);
            }
        }
        finally
        {
            IsJoiningSuggested = false;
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
                if (_kind == RoomDirectoryKind.Rooms && entry.IsSpace)
                    continue;
                if (_kind == RoomDirectoryKind.Spaces && !entry.IsSpace)
                    continue;
                if (query != null && !MatchesQuery(entry, query))
                    continue;
                SpaceEntries.Add(entry);
                shownSpaceRoomIds.Add(entry.RoomId);
            }
        }

        PublicEntries.Clear();
        foreach (var entry in _allPublicEntries)
        {
            if (!shownSpaceRoomIds.Contains(entry.RoomId))
                PublicEntries.Add(entry);
        }

        OnPropertyChanged(nameof(CanJoinSuggested));
        OnPropertyChanged(nameof(CanLoadMoreSpaceRooms));
        OnPropertyChanged(nameof(IsPublicRoomsEmpty));
    }

    private static bool MatchesQuery(DirectoryEntryViewModel entry, string query)
        => entry.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || (entry.Topic?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true)
            || (entry.Address?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true)
            || entry.SpaceName.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    [RelayCommand]
    public Task SearchPublicRoomsAsync()
    {
        if (_disposed)
            return Task.CompletedTask;
        _publicSearchLifetime?.Cancel();
        _publicSearchLifetime?.Dispose();
        _publicSearchLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        PublicSummaryText = null;
        HasMorePublicRooms = false;
        _publicPage = null;
        _allPublicEntries.Clear();
        RebuildVisibleJoinEntries();
        return LoadPublicPageAsync(_publicSearchLifetime.Token);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public Task LoadMorePublicRoomsAsync() => CanLoadMorePublicRooms && _publicSearchLifetime != null
        ? LoadPublicPageAsync(_publicSearchLifetime.Token) : Task.CompletedTask;

    private async Task LoadPublicPageAsync(CancellationToken token)
    {
        var previous = _publicPage;
        IsLoadingPublicRooms = previous == null;
        IsLoadingMorePublicRooms = previous != null;
        PublicRoomsError = null;
        try
        {
            var page = previous == null
                ? await _chat.Client.BrowseRoomDirectoryAsync(Query?.Trim(), Server?.Trim(), _kind, PublicPageSize, token)
                : await previous.GetNextAsync(token);
            if (token.IsCancellationRequested)
                return;
            foreach (var preview in page.Rooms)
                _allPublicEntries.Add(new(this, preview, _chat.GetRoomAccess(preview)));
            _publicPage = page;
            HasMorePublicRooms = page.HasMore;
            PublicSummaryText = page.TotalEstimate is { } total
                ? total == 1 ? "1 room" : $"About {total} rooms"
                : null;
            RebuildVisibleJoinEntries();
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                PublicRoomsError = previous == null ? $"Couldn't load public rooms: {ex.Message}" : $"Couldn't load more rooms: {ex.Message}";
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsLoadingPublicRooms = false;
                IsLoadingMorePublicRooms = false;
            }
        }
    }

    internal void PreviewRoom(DirectoryEntryViewModel entry)
        => _chat.OpenRoomPreview(entry.Address ?? entry.RoomId, entry);

    internal async Task ActAsync(DirectoryEntryViewModel entry)
    {
        if (!entry.CanAct || _disposed)
            return;
        if (entry.IsJoined)
        {
            OpenRoom(entry.RoomId);
            return;
        }
        if (entry.Access == RoomAccess.Knock)
        {
            PreviewRoom(entry);
            return;
        }

        if (entry.FromSpace && !IsJoiningSuggested)
            SpaceRoomsError = null;
        if (!entry.FromSpace)
            PublicRoomsError = null;
        entry.IsBusy = true;
        var withdrawing = entry.IsKnocked;
        try
        {
            if (withdrawing)
            {
                await _chat.WithdrawKnockAsync(entry.Preview.RoomId, _lifetimeToken);
                return;
            }
            var room = entry.SpaceEntry != null
                ? await entry.SpaceEntry.JoinAsync(_lifetimeToken)
                : await _chat.Client.JoinRoomAsync(entry.Address ?? entry.RoomId, _lifetimeToken);
            if (_disposed)
                return;
            entry.Access = RoomAccess.Open;
            if (entry.SpaceEntry == null && !room.IsSpace)
            {
                _chat.OpenWhenJoined(room.RoomId.Full);
                Close();
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var action = withdrawing ? "Canceling the request to join" : "Joining";
            var error = $"{action} {entry.DisplayName} failed: {ex.Message}";
            if (entry.SpaceEntry != null)
                SpaceRoomsError = error;
            else
                PublicRoomsError = error;
        }
        finally
        {
            entry.IsBusy = false;
            OnPropertyChanged(nameof(CanJoinSuggested));
        }
    }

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
public sealed record SpaceCandidateOption(MatrixId RoomId, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>A pending invite row in Manage rooms → Invites.</summary>
public sealed partial class PendingInviteRowViewModel(ManageRoomsViewModel owner, RoomInvite invite) : ObservableObject
{
    internal RoomInvite Invite => invite;
    public string RoomId => invite.RoomId.Full;
    public string Name => invite.DisplayName;
    public string? Topic => invite.Topic;
    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);
    public bool IsDirect => invite.IsDirect;
    public bool IsSpace => invite.IsSpace;
    public string TypeLabel => invite.IsDirect ? "Direct message" : invite.IsSpace ? "Space" : "Room";
    public string InviterText => $"Invited by {invite.From.DisplayName}";
    public string InviterId => invite.From.User.UserId.Full;
    public string? AvatarUrl => invite.IsDirect ? invite.From.AvatarUrl : null;
    public string ColorSeed => invite.IsDirect ? InviterId : RoomId;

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
public sealed partial class SentJoinRequestRowViewModel(ManageRoomsViewModel owner, KnockedRoom room) : ObservableObject
{
    internal KnockedRoom Room => room;
    public string RoomId => room.RoomId.Full;
    public string Name => room.DisplayName;
    public string? Topic => room.Topic;
    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);
    public string? AvatarUrl => room.AvatarUrl;
    public string? Address => room.CanonicalAlias?.Full;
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

/// <summary>A room or space discovered in a joined space or the public directory.</summary>
public sealed partial class DirectoryEntryViewModel : ObservableObject
{
    private readonly ManageRoomsViewModel _owner;

    internal DirectoryEntryViewModel(ManageRoomsViewModel owner, RoomPreview preview, RoomAccess access,
        SpaceDirectoryEntry? spaceEntry = null, string spaceName = "")
    {
        _owner = owner;
        Preview = preview;
        Access = access;
        SpaceEntry = spaceEntry;
        SpaceName = spaceName;
    }

    internal SpaceDirectoryEntry? SpaceEntry { get; }
    public RoomPreview Preview { get; }
    public string SpaceName { get; }
    public string SpaceLabel => $"In {SpaceName}";
    public bool FromSpace => SpaceEntry != null;
    public string RoomId => Preview.RoomId.Full;
    public string DisplayName => Preview.DisplayName;
    public string? Topic => Preview.Topic;
    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);
    public string? Address => Preview.CanonicalAlias?.Full;
    public bool HasAddress => Address != null;
    public string? AvatarUrl => Preview.AvatarUrl;
    public bool IsSpace => Preview.IsSpace;
    public bool IsSuggested => SpaceEntry?.IsSuggested == true;
    public bool IsEncrypted => Preview.IsEncrypted == true;
    public bool IsUpgraded => SpaceEntry is { ReplacementRoomId: not null, IsReplaced: false };
    public string MemberCountText => Preview.MemberCount == 1 ? "1 member" : $"{Preview.MemberCount} members";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct), nameof(CanJoinDirectly), nameof(IsJoined), nameof(IsKnocked),
        nameof(ShowJoinedBadge), nameof(ShowActionButton))]
    internal partial RoomAccess Access { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct))]
    public partial bool IsBusy { get; internal set; }

    public bool IsJoined => Access == RoomAccess.Open;
    public bool IsKnocked => Access == RoomAccess.Withdraw;
    public bool CanJoinDirectly => Access == RoomAccess.Join;
    public bool ShowJoinedBadge => IsJoined && IsSpace;
    public bool ShowActionButton => !ShowJoinedBadge;
    public bool CanAct => !IsBusy && ShowActionButton && Access != RoomAccess.InviteOnly;

    public string ActionText => IsBusy ? (IsKnocked ? "Canceling…" : "Joining…") : Access switch
    {
        RoomAccess.Open => IsSpace ? "Joined" : "Open",
        RoomAccess.Withdraw => "Cancel request",
        RoomAccess.Join => "Join",
        RoomAccess.Knock => "Ask to join…",
        _ => "Invite only",
    };

    [RelayCommand]
    private Task ActAsync() => _owner.ActAsync(this);

    [RelayCommand]
    private void PreviewRoom() => _owner.PreviewRoom(this);
}
