using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Room settings: who is invited and who is banned. Actions apply right away after a confirmation.</summary>
public sealed partial class RoomSettingsViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;
    private readonly Action _close;

    public RoomSettingsViewModel(ChatViewModel chat, RoomViewModel room, Action close)
    {
        _chat = chat;
        Room = room;
        _close = close;
    }

    public RoomViewModel Room { get; }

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
    private void Close() => _close();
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
