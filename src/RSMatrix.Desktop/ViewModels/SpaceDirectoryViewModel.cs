using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// Dialog for browsing rooms and subspaces listed in a space on the server, including ones the user hasn't joined yet.
/// Also shown after joining a space to offer joining its rooms (suggested ones highlighted and one-click joinable).
/// </summary>
public sealed partial class SpaceDirectoryViewModel : ObservableObject, IDisposable
{
    private const int PageSize = 30;
    private readonly ChatViewModel _chat;
    private readonly string _spaceId;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime;
    private Func<CancellationToken, Task<ChatSpaceDirectoryPage>>? _nextPage;
    private readonly Dictionary<string, int> _depths = new(StringComparer.Ordinal);

    public SpaceDirectoryViewModel(ChatViewModel chat, string spaceId, string spaceName, Action close, bool afterJoin = false)
    {
        _chat = chat;
        _spaceId = spaceId;
        SpaceName = spaceName;
        _close = close;
        AfterJoin = afterJoin;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _depths[spaceId] = 0;
    }

    public string SpaceName { get; }
    public bool AfterJoin { get; }

    public string Title => AfterJoin ? $"Rooms in {SpaceName}" : $"Browse {SpaceName}";
    public string Subtitle => AfterJoin
        ? "Pick which rooms of this space you want to join. You can always browse them later."
        : "Rooms and subspaces listed in this space.";

    public ObservableCollection<SpaceDirectoryEntryViewModel> Entries { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(CanLoadMore), nameof(CanJoinSuggested))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMore))]
    public partial bool IsLoadingMore { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMore))]
    public partial bool HasMore { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoinSuggested))]
    public partial bool IsJoiningSuggested { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(IsEmpty))]
    public partial string? ErrorText { get; private set; }

    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool CanLoadMore => HasMore && !IsLoading && !IsLoadingMore;
    public bool IsEmpty => !IsLoading && !HasError && Entries.Count == 0;
    public bool CanJoinSuggested => !IsLoading && !IsJoiningSuggested
        && Entries.Any(entry => entry.IsSuggested && entry.CanJoinDirectly);

    public async Task LoadAsync()
    {
        IsLoading = true;
        ErrorText = null;
        Entries.Clear();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanJoinSuggested));
        try
        {
            var page = await _chat.Session.BrowseSpaceAsync(_spaceId, maxDepth: 3, suggestedOnly: false, PageSize, _lifetime.Token);
            ApplyPage(page);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't load the space's rooms: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(CanJoinSuggested));
        }
    }

    [RelayCommand]
    public async Task LoadMoreAsync()
    {
        if (!CanLoadMore || _nextPage is not { } nextPage)
            return;
        IsLoadingMore = true;
        ErrorText = null;
        try
        {
            var page = await nextPage(_lifetime.Token);
            ApplyPage(page);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't load more rooms: {ex.Message}";
        }
        finally
        {
            IsLoadingMore = false;
            OnPropertyChanged(nameof(CanJoinSuggested));
        }
    }

    [RelayCommand]
    public async Task JoinSuggestedAsync()
    {
        var suggested = Entries.Where(entry => entry.IsSuggested && entry.CanJoinDirectly).ToList();
        if (suggested.Count == 0)
            return;
        IsJoiningSuggested = true;
        ErrorText = null;
        try
        {
            foreach (var entry in suggested)
                await entry.JoinSilentlyAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            IsJoiningSuggested = false;
            OnPropertyChanged(nameof(CanJoinSuggested));
        }
    }

    internal async Task JoinEntryAsync(SpaceDirectoryEntryViewModel entry, CancellationToken ct)
    {
        ErrorText = null;
        if (entry.IsJoined)
        {
            _close();
            if (!entry.IsSpace)
                _chat.OpenWhenJoined(entry.RoomId);
            return;
        }
        if (entry.Entry.Room.JoinRule is ChatJoinRule.Knock or ChatJoinRule.KnockRestricted && !entry.CanJoinDirectly)
        {
            await _chat.Session.KnockRoomAsync(entry.RoomId, reason: null, ct);
            entry.MarkKnocked();
            return;
        }
        var joinedId = await entry.Entry.JoinAsync(ct);
        entry.MarkJoined();
        OnPropertyChanged(nameof(CanJoinSuggested));
        if (!entry.IsSpace && !AfterJoin)
            _chat.OpenWhenJoined(joinedId);
    }

    internal void ReportError(string message) => ErrorText = message;

    [RelayCommand]
    private void Close() => _close();

    private void ApplyPage(ChatSpaceDirectoryPage page)
    {
        foreach (var entry in page.Rooms)
        {
            var depth = _depths.TryGetValue(entry.ParentSpaceId, out var parentDepth) ? parentDepth : 0;
            if (entry.Room.IsSpace)
                _depths[entry.Room.RoomId] = depth + 1;
            Entries.Add(new SpaceDirectoryEntryViewModel(this, entry, depth));
        }
        _nextPage = page.NextPage;
        HasMore = page.HasMore && page.NextPage != null;
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanJoinSuggested));
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}

public sealed partial class SpaceDirectoryEntryViewModel : ObservableObject
{
    private readonly SpaceDirectoryViewModel _owner;

    public SpaceDirectoryEntryViewModel(SpaceDirectoryViewModel owner, ChatSpaceDirectoryEntry entry, int depth)
    {
        _owner = owner;
        Entry = entry;
        Depth = depth;
        IsJoined = entry.IsJoined;
        IsKnocked = entry.Room.IsKnocked;
    }

    internal ChatSpaceDirectoryEntry Entry { get; }
    public string RoomId => Entry.Room.RoomId;
    public string DisplayName => Entry.Room.DisplayName;
    public string? Topic => Entry.Room.Topic;
    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);
    public string? AvatarUrl => Entry.Room.AvatarUrl;
    public bool IsSpace => Entry.Room.IsSpace;
    public bool IsSuggested => Entry.IsSuggested;
    public bool IsEncrypted => Entry.Room.IsEncrypted == true;
    public bool IsReplaced => Entry.IsReplaced;
    public bool IsUpgraded => Entry.ReplacementRoomId != null && !Entry.IsReplaced;
    public bool ShowJoinedBadge => IsJoined && !IsReplaced;
    public bool ShowActionButton => !IsReplaced && !(IsJoined && IsSpace);
    public int Depth { get; }
    public Thickness IndentMargin => new(Depth * 20, 0, 0, 0);

    public string MemberCountText => Entry.Room.MemberCount == 1 ? "1 member" : $"{Entry.Room.MemberCount} members";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct), nameof(CanJoinDirectly), nameof(ShowJoinedBadge), nameof(ShowActionButton))]
    public partial bool IsJoined { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct), nameof(CanJoinDirectly))]
    public partial bool IsKnocked { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanAct))]
    public partial bool IsBusy { get; private set; }

    public bool CanJoinDirectly => !IsJoined && !IsReplaced && !IsKnocked && Entry.Room.JoinRule switch
    {
        ChatJoinRule.Public => true,
        ChatJoinRule.Restricted => Entry.Room.CanJoinRestricted,
        ChatJoinRule.KnockRestricted => Entry.Room.CanJoinRestricted,
        _ => false,
    };

    public bool CanAct => !IsBusy && !IsReplaced && ((IsJoined && !IsSpace) || CanJoinDirectly
        || (!IsKnocked && Entry.Room.JoinRule is ChatJoinRule.Knock or ChatJoinRule.KnockRestricted));

    public string ActionText => IsBusy ? "Joining…"
        : IsJoined ? (IsSpace ? "Joined" : "Open")
        : IsKnocked ? "Requested"
        : CanJoinDirectly ? "Join"
        : Entry.Room.JoinRule is ChatJoinRule.Knock or ChatJoinRule.KnockRestricted ? "Ask to join"
        : "Invite only";

    internal void MarkJoined() => IsJoined = true;
    internal void MarkKnocked() => IsKnocked = true;

    [RelayCommand]
    private async Task ActAsync()
    {
        if (!CanAct)
            return;
        IsBusy = true;
        try
        {
            await _owner.JoinEntryAsync(this, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _owner.ReportError($"Couldn't join {DisplayName}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal async Task JoinSilentlyAsync(CancellationToken ct)
    {
        if (!CanJoinDirectly)
            return;
        IsBusy = true;
        try
        {
            await Entry.JoinAsync(ct);
            IsJoined = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _owner.ReportError($"Couldn't join {DisplayName}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }
}
