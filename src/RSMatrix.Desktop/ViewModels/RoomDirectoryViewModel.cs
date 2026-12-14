using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// Searches and browses the public room directory of this homeserver or another one, page by page.
/// </summary>
public sealed partial class RoomDirectoryViewModel : ObservableObject, IDisposable
{
    private const int PageSize = 20;
    private readonly ChatViewModel _chat;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _lifetimeToken;
    private CancellationTokenSource? _searchLifetime;
    private Func<CancellationToken, Task<ChatRoomDirectoryPage>>? _nextPage;
    private bool _disposed;

    public RoomDirectoryViewModel(ChatViewModel chat, Action close)
    {
        _chat = chat;
        _close = close;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _lifetimeToken = _lifetime.Token;
        ServerPlaceholder = string.IsNullOrEmpty(chat.ServerName) ? "matrix.org" : chat.ServerName;
    }

    public string ServerPlaceholder { get; }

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
        _ = SearchAsync();
    }

    public ObservableCollection<RoomDirectoryEntryViewModel> Entries { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(CanLoadMore))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMore))]
    public partial bool IsLoadingMore { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSummary))]
    public partial string? SummaryText { get; private set; }

    public bool HasSummary => SummaryText != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(IsEmpty))]
    public partial string? ErrorText { get; private set; }

    public bool HasError => ErrorText != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMore))]
    public partial bool HasMore { get; private set; }

    public bool CanLoadMore => HasMore && !IsLoading && !IsLoadingMore;

    public bool IsEmpty => !IsLoading && ErrorText == null && Entries.Count == 0;

    [RelayCommand]
    public async Task SearchAsync()
    {
        if (_disposed)
            return;
        _searchLifetime?.Cancel();
        _searchLifetime?.Dispose();
        _searchLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        var token = _searchLifetime.Token;

        IsLoading = true;
        ErrorText = null;
        SummaryText = null;
        HasMore = false;
        _nextPage = null;
        Entries.Clear();
        OnPropertyChanged(nameof(IsEmpty));

        try
        {
            var term = string.IsNullOrWhiteSpace(Query) ? null : Query.Trim();
            var server = string.IsNullOrWhiteSpace(Server) ? null : Server.Trim();
            var page = await _chat.Session.BrowseRoomDirectoryAsync(term, server, _kind, PageSize, token);
            if (_searchLifetime?.Token != token)
                return;
            ApplyPage(page);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_searchLifetime?.Token == token)
                ErrorText = $"Couldn't load public rooms: {ex.Message}";
        }
        finally
        {
            if (_searchLifetime?.Token == token)
            {
                IsLoading = false;
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    [RelayCommand]
    public async Task LoadMoreAsync()
    {
        if (!CanLoadMore || _nextPage is not { } nextPage || _searchLifetime is not { } search)
            return;
        var token = search.Token;
        IsLoadingMore = true;
        ErrorText = null;
        try
        {
            var page = await nextPage(token);
            if (_searchLifetime?.Token != token)
                return;
            ApplyPage(page);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_searchLifetime?.Token == token)
                ErrorText = $"Couldn't load more rooms: {ex.Message}";
        }
        finally
        {
            if (_searchLifetime?.Token == token)
                IsLoadingMore = false;
        }
    }

    private void ApplyPage(ChatRoomDirectoryPage page)
    {
        foreach (var room in page.Rooms)
            Entries.Add(new RoomDirectoryEntryViewModel(this, room));
        _nextPage = page.NextPage;
        HasMore = page.HasMore;
        SummaryText = page.TotalEstimate is { } total
            ? total == 1 ? "1 room" : $"About {total} rooms"
            : null;
        OnPropertyChanged(nameof(IsEmpty));
    }

    internal async Task JoinEntryAsync(RoomDirectoryEntryViewModel entry)
    {
        var target = entry.Preview.CanonicalAlias ?? entry.Preview.RoomId;
        entry.IsBusy = true;
        ErrorText = null;
        try
        {
            var joinedId = await _chat.Session.JoinRoomAsync(target, _lifetimeToken);
            _chat.OpenWhenJoined(joinedId);
            Close();
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Joining {entry.DisplayName} failed: {ex.Message}";
        }
        finally
        {
            entry.IsBusy = false;
        }
    }

    internal void OpenEntry(RoomDirectoryEntryViewModel entry)
    {
        _chat.OpenJoinedRoom(entry.Preview.RoomId);
        Close();
    }

    internal void PreviewEntry(RoomDirectoryEntryViewModel entry)
    {
        var target = entry.Preview.CanonicalAlias ?? entry.Preview.RoomId;
        var preview = entry.Preview;
        Close();
        _chat.OpenRoomPreview(target, preview);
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
        _searchLifetime?.Cancel();
        _searchLifetime?.Dispose();
        _searchLifetime = null;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}

public sealed partial class RoomDirectoryEntryViewModel : ObservableObject
{
    private readonly RoomDirectoryViewModel _directory;

    public RoomDirectoryEntryViewModel(RoomDirectoryViewModel directory, ChatRoomPreview preview)
    {
        _directory = directory;
        Preview = preview;
    }

    public ChatRoomPreview Preview { get; }

    public string DisplayName => Preview.DisplayName;

    public string? Address => Preview.CanonicalAlias;

    public bool HasAddress => Address != null;

    public string? Topic => Preview.Topic;

    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);

    public string? AvatarUrl => Preview.AvatarUrl;

    public string ColorSeed => Preview.RoomId;

    public bool IsSpace => Preview.IsSpace;

    public string MemberCountText => Preview.MemberCount == 1 ? "1 member" : $"{Preview.MemberCount} members";

    public bool IsJoined => Preview.IsJoined;

    public bool IsKnocked => !Preview.IsJoined && Preview.IsKnocked;

    public bool CanJoin => !Preview.IsJoined && !Preview.IsKnocked && Preview.JoinRule == ChatJoinRule.Public;

    public bool CanKnock => !Preview.IsJoined && !Preview.IsKnocked && Preview.JoinRule is ChatJoinRule.Knock or ChatJoinRule.KnockRestricted;

    public string ActionText => IsJoined ? "Open"
        : IsKnocked ? "Requested…"
        : CanJoin ? "Join"
        : CanKnock ? "Ask to join…"
        : "Preview…";

    [ObservableProperty]
    public partial bool IsBusy { get; internal set; }

    [RelayCommand]
    private Task ActAsync()
    {
        if (IsJoined)
        {
            _directory.OpenEntry(this);
            return Task.CompletedTask;
        }
        if (CanJoin)
            return _directory.JoinEntryAsync(this);
        _directory.PreviewEntry(this);
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void PreviewRoom() => _directory.PreviewEntry(this);
}
