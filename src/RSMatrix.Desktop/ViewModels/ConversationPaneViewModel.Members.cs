using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ConversationPaneViewModel
{
    private WeakReference<MemberViewModel>? _standaloneUserCard;
    private RoomViewModel? _membersRoom;
    private Dictionary<string, MemberViewModel> _memberRows = [];
    private MemberViewModel[] _sortedMembers = [];
    private bool _refreshMembers;
    private bool _sortMembers;

    /// <summary>Shows the members of the selected room on the right.</summary>
    [ObservableProperty]
    public partial bool IsMemberListOpen { get; set; }

    [RelayCommand]
    private void ToggleMemberList() => IsMemberListOpen = !IsMemberListOpen;

    partial void OnIsMemberListOpenChanged(bool value) => ShowMembers(value ? SelectedConversation?.Room : null);

    internal IEnumerable<MemberViewModel> AllMembers => _memberRows.Values;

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
        RefreshLoadingMembers();
        RefreshMemberList();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LoadAllMembersAsync()
    {
        if (_membersRoom is not { } room || !HasMoreMembers)
            return;
        await Chat.LoadMembersAsync(room, ex =>
        {
            if (_membersRoom == room)
                Chat.ReportIssue($"Couldn't load the members of this room: {ex.Message}", room);
        });
    }

    internal void RefreshLoadingMembers() => IsLoadingMembers = _membersRoom != null && Chat.IsLoadingMembers(_membersRoom);

    internal void FinishMemberUpdates()
    {
        if (_refreshMembers)
            RefreshMemberList();
        else if (_sortMembers)
            SortMembers();
        _refreshMembers = _sortMembers = false;
    }

    internal void ApplyUserEncryption(string userId, ChatUserEncryption? encryption)
    {
        if (_memberRows.TryGetValue(userId, out var member))
            member.Encryption = encryption;
        if (_standaloneUserCard?.TryGetTarget(out var card) == true && card.User.UserId == userId)
            card.Encryption = encryption;
    }

    /// <summary>Reuse the member row when available, otherwise show what we know about this sender.</summary>
    internal MemberViewModel? GetUserCard(ChatUser user)
    {
        if (SelectedConversation?.Room is not { } room)
            return null;
        if (room == _membersRoom && _memberRows.TryGetValue(user.UserId, out var listed))
            return listed;
        var details = room.Model.Users.TryGetValue(user.MatrixId, out var member)
            ? Chat.ToMember(member, room.Model, room.Model.Permissions) : new ChatMember(user, IsInvited: false);
        var card = new MemberViewModel(details, Chat.GetNow, Chat, room);
        _standaloneUserCard = new WeakReference<MemberViewModel>(card);
        return card;
    }

    internal void RefreshMemberList()
    {
        if (_membersRoom is not { } room)
            return;
        if (Chat.IsApplyingUpdates)
        {
            _refreshMembers = true;
            return;
        }
        var model = room.Model;
        var permissions = model.Permissions;
        var rows = new Dictionary<string, MemberViewModel>();
        foreach (var roomUser in model.KnownMembers)
        {
            var member = Chat.ToMember(roomUser, model, permissions);
            if (_memberRows.TryGetValue(member.User.UserId, out var row))
                row.Update(member);
            else
                row = new MemberViewModel(member, Chat.GetNow, Chat, room);
            rows.Add(member.User.UserId, row);
        }
        _memberRows = rows;
        HasMoreMembers = !model.HasAllMembers;
        HasMemberPresence = rows.Values.Any(m => m.HasPresence);
        OnPropertyChanged(nameof(KnownMemberCount));
        SortMembers();
    }

    internal void ApplyMemberPresence(Models.User user, ChatPresence presence)
    {
        if (!_memberRows.TryGetValue(user.UserId.Full, out var row))
            return;
        var previous = row.Presence;
        row.Presence = presence;
        HasMemberPresence = true;
        if (SortByPresence && previous?.State != presence.State || SortByLastActive && previous != presence)
        {
            if (Chat.IsApplyingUpdates)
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
