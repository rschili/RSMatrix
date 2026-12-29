using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ChatViewModel
{
    private const int AutoLoadMemberLimit = 20;
    private RoomViewModel? _membersRoom;
    private readonly HashSet<RoomViewModel> _loadingMembers = [];
    private Dictionary<string, MemberViewModel> _memberRows = [];
    private MemberViewModel[] _sortedMembers = [];
    private bool _refreshMembers;
    private bool _sortMembers;

    [ObservableProperty]
    public partial IReadOnlyList<MemberViewModel> Members { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortByName), nameof(SortByPresence), nameof(SortByLastActive))]
    public partial MemberSort MemberSort { get; set; }

    [ObservableProperty]
    public partial double MemberListWidth { get; set; } = AppSettings.DefaultMemberListWidth;

    [ObservableProperty]
    public partial string? MemberFilter { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMembers { get; private set; }

    [ObservableProperty]
    public partial bool HasMoreMembers { get; private set; }

    [ObservableProperty]
    public partial bool HasMemberPresence { get; private set; }

    public int KnownMemberCount => _memberRows.Count;
    public bool NoMatchingMembers => Members.Count == 0 && !string.IsNullOrWhiteSpace(MemberFilter);
    public bool SortByName => MemberSort == MemberSort.Name;
    public bool SortByPresence => MemberSort == MemberSort.Presence;
    public bool SortByLastActive => MemberSort == MemberSort.LastActive;

    [RelayCommand]
    private void SetMemberSort(MemberSort sort) => MemberSort = sort;

    partial void OnMemberSortChanged(MemberSort value) => SortMembers();

    partial void OnMemberFilterChanged(string? value) => FilterMembers();

    private void ShowMembers(RoomViewModel? room)
    {
        _membersRoom = room;
        _memberRows.Clear();
        _sortedMembers = [];
        Members = [];
        MemberFilter = null;
        HasMoreMembers = HasMemberPresence = false;
        IsLoadingMembers = room != null && _loadingMembers.Contains(room);
        RefreshMemberList();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LoadAllMembersAsync()
    {
        if (_membersRoom is not { } room || !HasMoreMembers)
            return;
        await LoadMembersAsync(room, ex =>
        {
            if (_membersRoom == room)
                ReportIssue($"Couldn't load the members of this room: {ex.Message}", room);
        });
    }

    /// <summary>Completes the member list of a small room when the user opens it, for mentions, user cards and the member list.</summary>
    private async Task LoadSmallRoomMembersAsync(RoomViewModel room)
    {
        var count = room.Model.JoinedMemberCount + room.Model.InvitedMemberCount;
        if (!CanSeeChat || count is 0 or > AutoLoadMemberLimit || room.Model.HasAllMembers)
            return;
        await LoadMembersAsync(room, ex => _logger?.LogDebug(ex, "Could not load the members of a small room."));
    }

    private async Task LoadMembersAsync(RoomViewModel room, Action<Exception> onError)
    {
        if (!_loadingMembers.Add(room))
            return;
        if (_membersRoom == room)
            IsLoadingMembers = true;
        try
        {
            await room.Model.GetMembersAsync(Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            onError(ex);
        }
        finally
        {
            _loadingMembers.Remove(room);
            if (_membersRoom == room && !Lifetime.IsCancellationRequested)
            {
                RefreshMemberList();
                IsLoadingMembers = false;
            }
        }
    }

    private void RefreshMemberList()
    {
        if (_membersRoom is not { } room)
            return;
        if (_applyingUpdates)
        {
            _refreshMembers = true;
            return;
        }
        var model = room.Model;
        var permissions = model.Permissions;
        var rows = new Dictionary<string, MemberViewModel>();
        foreach (var roomUser in model.KnownMembers)
        {
            var member = ToMember(roomUser, model, permissions);
            if (_memberRows.TryGetValue(member.User.UserId, out var row))
                row.Update(member);
            else
                row = new MemberViewModel(member, _getNow, this, room);
            rows.Add(member.User.UserId, row);
        }
        _memberRows = rows;
        HasMoreMembers = !model.HasAllMembers;
        HasMemberPresence = rows.Values.Any(m => m.HasPresence);
        OnPropertyChanged(nameof(KnownMemberCount));
        SortMembers();
    }

    private void ApplyMemberPresence(Models.User user, ChatPresence presence)
    {
        if (!_memberRows.TryGetValue(user.UserId.Full, out var row))
            return;
        var previous = row.Presence;
        row.Presence = presence;
        HasMemberPresence = true;
        if (SortByPresence && previous?.State != presence.State || SortByLastActive && previous != presence)
        {
            if (_applyingUpdates)
                _sortMembers = true;
            else
                SortMembers();
        }
    }

    private void SortMembers()
    {
        var rows = _memberRows.Values.OrderBy(m => m.IsInvited);
        if (SortByPresence)
            rows = rows.ThenBy(m => m.Presence?.State switch
            {
                Models.Presence.Online => 0,
                Models.Presence.Unavailable => 1,
                Models.Presence.Offline => 2,
                _ => 3,
            });
        else if (SortByLastActive)
            rows = rows.ThenByDescending(m => m.Presence?.IsCurrentlyActive == true)
                .ThenByDescending(m => m.Presence?.LastActiveAt);
        _sortedMembers = rows.ThenBy(m => m.User.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(m => m.User.UserId, StringComparer.Ordinal).ToArray();
        FilterMembers();
    }

    private void FilterMembers()
    {
        var filtered = MemberFilter?.Trim() is { Length: > 0 } query
            ? _sortedMembers.Select(row => (Row: row, Rank: MemberMatcher.Rank(row.User, query)))
                .Where(m => m.Rank >= 0).OrderBy(m => m.Row.IsInvited).ThenBy(m => m.Rank).Select(m => m.Row).ToArray()
            : _sortedMembers;
        if (!Members.SequenceEqual(filtered))
            Members = filtered;
        OnPropertyChanged(nameof(NoMatchingMembers));
    }
}
