using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// Room settings: who is invited and who is banned, and who can read the history. List actions apply right away after a
/// confirmation, the history setting right away.
/// </summary>
public sealed partial class RoomSettingsViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;
    private readonly Action _close;

    public RoomSettingsViewModel(ChatViewModel chat, RoomViewModel room, Action close)
    {
        _chat = chat;
        Room = room;
        _close = close;
        _historyVisibility = room.HistoryVisibility;
        _joinRule = room.JoinRule;
        room.PropertyChanged += OnRoomChanged;
    }

    private void OnRoomChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RoomViewModel.HistoryVisibility) && !IsSavingHistoryVisibility)
            ShowHistoryVisibility(Room.HistoryVisibility);
        else if (e.PropertyName == nameof(RoomViewModel.JoinRule) && !IsSavingJoinRule)
            ShowJoinRule(Room.JoinRule);
        else if (e.PropertyName == nameof(RoomViewModel.Permissions))
        {
            OnPropertyChanged(nameof(CanChangeHistoryVisibility));
            OnPropertyChanged(nameof(CanChangeJoinRule));
        }
    }

    public RoomViewModel Room { get; }

    private ChatHistoryVisibility _historyVisibility;

    // For radio buttons: checking one saves its setting, unchecking does nothing.
    public bool IsSharedHistory
    {
        get => _historyVisibility == ChatHistoryVisibility.Shared;
        set => SelectHistoryVisibility(value, ChatHistoryVisibility.Shared);
    }

    public bool IsInvitedHistory
    {
        get => _historyVisibility == ChatHistoryVisibility.Invited;
        set => SelectHistoryVisibility(value, ChatHistoryVisibility.Invited);
    }

    public bool IsJoinedHistory
    {
        get => _historyVisibility == ChatHistoryVisibility.Joined;
        set => SelectHistoryVisibility(value, ChatHistoryVisibility.Joined);
    }

    public bool IsWorldReadableHistory
    {
        get => _historyVisibility == ChatHistoryVisibility.WorldReadable;
        set => SelectHistoryVisibility(value, ChatHistoryVisibility.WorldReadable);
    }

    public bool CanChangeHistoryVisibility => Room.Permissions.ChangeHistoryVisibility && !IsSavingHistoryVisibility;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeHistoryVisibility))]
    public partial bool IsSavingHistoryVisibility { get; private set; }

    [ObservableProperty]
    public partial string? HistoryVisibilityError { get; private set; }

    private void SelectHistoryVisibility(bool isChecked, ChatHistoryVisibility visibility)
    {
        if (isChecked && visibility != _historyVisibility)
            _ = SaveHistoryVisibilityAsync(visibility);
    }

    internal async Task SaveHistoryVisibilityAsync(ChatHistoryVisibility visibility)
    {
        ShowHistoryVisibility(visibility);
        IsSavingHistoryVisibility = true;
        HistoryVisibilityError = null;
        try
        {
            await _chat.Session.SetHistoryVisibilityAsync(Room.RoomId, visibility, _chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            HistoryVisibilityError = $"Saving failed: {ex.Message}";
            ShowHistoryVisibility(Room.HistoryVisibility);
        }
        finally
        {
            IsSavingHistoryVisibility = false;
        }
    }

    private void ShowHistoryVisibility(ChatHistoryVisibility visibility)
    {
        _historyVisibility = visibility;
        OnPropertyChanged(nameof(IsSharedHistory));
        OnPropertyChanged(nameof(IsInvitedHistory));
        OnPropertyChanged(nameof(IsJoinedHistory));
        OnPropertyChanged(nameof(IsWorldReadableHistory));
    }

    private ChatJoinRule _joinRule;

    public bool IsInviteJoinRule
    {
        get => _joinRule == ChatJoinRule.Invite;
        set => SelectJoinRule(value, ChatJoinRule.Invite);
    }

    public bool IsKnockJoinRule
    {
        get => _joinRule == ChatJoinRule.Knock;
        set => SelectJoinRule(value, ChatJoinRule.Knock);
    }

    public bool IsPublicJoinRule
    {
        get => _joinRule == ChatJoinRule.Public;
        set => SelectJoinRule(value, ChatJoinRule.Public);
    }

    public bool IsRestrictedJoinRule => _joinRule is ChatJoinRule.Restricted or ChatJoinRule.KnockRestricted;

    public bool CanChangeJoinRule => Room.Permissions.ChangeJoinRules && !IsSavingJoinRule;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeJoinRule))]
    public partial bool IsSavingJoinRule { get; private set; }

    [ObservableProperty]
    public partial string? JoinRuleError { get; private set; }

    private void SelectJoinRule(bool isChecked, ChatJoinRule joinRule)
    {
        if (isChecked && joinRule != _joinRule)
            _ = SaveJoinRuleAsync(joinRule);
    }

    internal async Task SaveJoinRuleAsync(ChatJoinRule joinRule)
    {
        ShowJoinRule(joinRule);
        IsSavingJoinRule = true;
        JoinRuleError = null;
        try
        {
            await _chat.Session.SetJoinRuleAsync(Room.RoomId, joinRule, _chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            JoinRuleError = $"Saving failed: {ex.Message}";
            ShowJoinRule(Room.JoinRule);
        }
        finally
        {
            IsSavingJoinRule = false;
        }
    }

    private void ShowJoinRule(ChatJoinRule joinRule)
    {
        _joinRule = joinRule;
        OnPropertyChanged(nameof(IsInviteJoinRule));
        OnPropertyChanged(nameof(IsKnockJoinRule));
        OnPropertyChanged(nameof(IsPublicJoinRule));
        OnPropertyChanged(nameof(IsRestrictedJoinRule));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoInvited))]
    public partial IReadOnlyList<PersonRowViewModel> Invited { get; private set; } = [];

    public bool HasNoInvited => !IsLoading && Invited.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoBanned))]
    public partial IReadOnlyList<PersonRowViewModel> Banned { get; private set; } = [];

    public bool HasNoBanned => !IsLoading && Banned.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoInvited), nameof(HasNoBanned))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    internal async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var members = await _chat.Session.GetMembersAsync(Room.RoomId, _chat.Lifetime);
            var bans = await _chat.Session.GetBannedUsersAsync(Room.RoomId, _chat.Lifetime);
            Invited = members.Where(m => m.IsInvited)
                .OrderBy(m => m.User.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(m => new PersonRowViewModel(m.User, null, "Cancel invite…", m.CanKick ? row => AskToCancelInvite(row) : null))
                .ToList();
            Banned = bans
                .OrderBy(b => b.User.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(b => new PersonRowViewModel(b.User, DescribeBan(b), "Unban…", b.CanUnban ? row => AskToUnban(row) : null))
                .ToList();
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't load the lists: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static string? DescribeBan(ChatBan ban) => (ban.BannedBy, ban.Reason) switch
    {
        ({ } by, { } reason) => $"Banned by {by.DisplayName}: {reason}",
        ({ } by, null) => $"Banned by {by.DisplayName}",
        (null, { } reason) => reason,
        _ => null,
    };

    private void AskToCancelInvite(PersonRowViewModel row)
        => _chat.Ask(new QuestionViewModel($"Cancel {row.User.DisplayName}'s invite?", $"They won't be able to join {Room.Name} with it.",
            [QuestionChoice.Cancel("Keep invite"), new("Cancel invite", () => RunAsync(row,
                () => _chat.Session.KickAsync(Room.RoomId, row.User.UserId, null, _chat.Lifetime), "Canceling the invite"), IsAccent: true)]));

    private void AskToUnban(PersonRowViewModel row)
        => _chat.Ask(new QuestionViewModel($"Unban {row.User.DisplayName}?",
            $"They can join {Room.Name} again if it's public or someone invites them.",
            [QuestionChoice.Cancel(), new("Unban", () => RunAsync(row,
                () => _chat.Session.UnbanAsync(Room.RoomId, row.User.UserId, _chat.Lifetime), "Unbanning"), IsAccent: true)]));

    /// <summary>Runs the row's action and takes the row out of its list once it worked.</summary>
    private async Task RunAsync(PersonRowViewModel row, Func<Task> action, string what)
    {
        ErrorText = null;
        try
        {
            await action();
            Invited = Invited.Where(r => r != row).ToList();
            Banned = Banned.Where(r => r != row).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorText = $"{what} failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Close()
    {
        Room.PropertyChanged -= OnRoomChanged;
        _close();
    }
}

/// <summary>A person in a settings list, with one action like Unban.</summary>
/// <param name="detail">A line below the name, like who banned them.</param>
/// <param name="act">Null when the user may not take the action.</param>
public sealed partial class PersonRowViewModel(ChatUser user, string? detail, string actionText, Action<PersonRowViewModel>? act)
    : ObservableObject
{
    public ChatUser User => user;

    public string? Detail => detail;

    public bool HasDetail => detail != null;

    public string ActionText => actionText;

    public bool HasAction => act != null;

    [RelayCommand]
    private void Act() => act?.Invoke(this);
}
