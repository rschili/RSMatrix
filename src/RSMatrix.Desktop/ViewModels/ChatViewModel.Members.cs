using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ChatViewModel
{
    private RoomViewModel? _membersRoom;
    private readonly HashSet<RoomViewModel> _loadingMembers = [];
    private Dictionary<string, MemberViewModel> _memberRows = [];
    private MemberViewModel[] _sortedMembers = [];
    private bool _refreshMembers;
    private bool _sortMembers;
    private int _memberRevision;
    private HashSet<Models.User>? _usersChangedDuringRead;

    [ObservableProperty]
    public partial IReadOnlyList<MemberViewModel> Members { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortByName), nameof(SortByPresence), nameof(SortByLastActive))]
    public partial MemberSort MemberSort { get; set; }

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
        _memberRevision++;
        _usersChangedDuringRead = null;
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
        if (_membersRoom is not { } room || !HasMoreMembers || !_loadingMembers.Add(room))
            return;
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
            if (_membersRoom == room)
                ReportIssue($"Couldn't load the members of this room: {ex.Message}", room);
        }
        finally
        {
            if (_membersRoom == room && !Lifetime.IsCancellationRequested)
                await RefreshMemberRowsAsync(room);
            _loadingMembers.Remove(room);
            if (_membersRoom == room)
                IsLoadingMembers = false;
        }
    }

    private void RefreshMemberList()
    {
        if (_membersRoom == null)
            return;
        if (_applyingUpdates)
            _refreshMembers = true;
        else
            _ = RefreshMemberRowsAsync(_membersRoom);
    }

    private async Task RefreshMemberRowsAsync(RoomViewModel room)
    {
        var revision = ++_memberRevision;
        try
        {
            var model = room.Model;
            ChatMember[] ReadMembers()
            {
                var permissions = model.Permissions;
                return model.KnownMembers.Select(member => ToMember(member, model, permissions)).ToArray();
            }

            // Resolving display names and permissions for a large room can take a while even from memory.
            var background = model.Users.Count > 256;
            _usersChangedDuringRead = background ? [] : null;
            var members = background ? await Task.Run(ReadMembers, Lifetime) : ReadMembers();
            if (revision != _memberRevision || Lifetime.IsCancellationRequested)
                return;
            var rows = new Dictionary<string, MemberViewModel>(members.Length);
            foreach (var member in members)
            {
                if (_memberRows.TryGetValue(member.User.UserId, out var row))
                    row.Update(member);
                else
                    row = new MemberViewModel(member, _getNow, this, room);
                rows.Add(member.User.UserId, row);
            }
            // Presence and verification updates patch rows directly, so they don't supersede this read.
            if (_usersChangedDuringRead != null)
            {
                foreach (var user in _usersChangedDuringRead)
                    if (rows.TryGetValue(user.UserId.Full, out var row))
                    {
                        row.Presence = ChatPresence.From(user);
                        row.Encryption = ChatUserEncryption.From(user);
                    }
                _usersChangedDuringRead = null;
            }
            _memberRows = rows;
            HasMoreMembers = !model.HasAllMembers;
            HasMemberPresence = rows.Values.Any(m => m.HasPresence);
            OnPropertyChanged(nameof(KnownMemberCount));
            SortMembers();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (revision == _memberRevision)
            {
                _usersChangedDuringRead = null;
                ReportIssue($"Couldn't display the members of this room: {ex.Message}", room);
            }
        }
    }

    private void ApplyMemberPresence(Models.User user, ChatPresence presence)
    {
        _usersChangedDuringRead?.Add(user);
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
