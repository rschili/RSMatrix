using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class JoinRoomsViewModel : ObservableObject, IDisposable
{
    private const int PublicPageSize = 20;
    private const int SpacePageSize = 30;

    private readonly ChatViewModel _chat;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _lifetimeToken;
    private CancellationTokenSource? _publicSearchLifetime;
    private CancellationTokenSource? _spaceDiscoverLifetime;
    private RoomDirectoryPage? _publicPage;
    private bool _disposed;

    public JoinRoomsViewModel(ChatViewModel chat, Action close)
    {
        _chat = chat;
        _close = close;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _lifetimeToken = _lifetime.Token;
        ServerPlaceholder = string.IsNullOrEmpty(chat.ServerName) ? "matrix.org" : chat.ServerName;
    }

    public string AccountId => _chat.CurrentUser.UserId;
    public string ServerPlaceholder { get; }

    private void OpenRoom(string roomId)
    {
        _chat.OpenWhenJoined(roomId);
        Close();
    }

    private void RefreshDirectoryAccess(bool knocksChanged = false)
    {
        foreach (var entry in _allSpaceEntries.Concat(_allPublicEntries))
            entry.Access = _chat.GetRoomAccess(entry.Preview, pendingKnock: !knocksChanged && entry.IsKnocked);
        OnPropertyChanged(nameof(CanJoinSuggested));
    }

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

    internal Task LoadAsync() => Task.WhenAll(LoadSpaceRoomsAsync(), SearchPublicRoomsAsync());

    internal void OnSpacesChanged()
    {
        OnMembershipChanged();
        if (!_disposed)
            _ = LoadSpaceRoomsAsync();
    }

    internal void OnMembershipChanged() => RefreshDirectoryAccess();

    internal void RefreshSentRequests() => RefreshDirectoryAccess(knocksChanged: true);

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
                OpenRoom(room.RoomId.Full);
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

/// <summary>A room or space discovered in a joined space or the public directory.</summary>
public sealed partial class DirectoryEntryViewModel : ObservableObject
{
    private readonly JoinRoomsViewModel _owner;

    internal DirectoryEntryViewModel(JoinRoomsViewModel owner, RoomPreview preview, RoomAccess access,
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
