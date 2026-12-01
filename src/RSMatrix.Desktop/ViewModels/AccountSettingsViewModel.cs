using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Account settings: the user's profile, the people they ignore and their devices.</summary>
public sealed partial class AccountSettingsViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;
    private readonly Action _close;

    public AccountSettingsViewModel(ChatViewModel chat, Action close)
    {
        _chat = chat;
        _close = close;
        Profile = CreateProfile();
        RefreshIgnoredUsers();
        Devices = new DevicesViewModel(chat);
    }

    public DevicesViewModel Devices { get; }

    /// <summary>Replaced by a fresh one after saving, so Save is off until the next change.</summary>
    [ObservableProperty]
    public partial ProfileViewModel Profile { get; private set; }

    private ProfileViewModel CreateProfile() => new(_chat.Session, _chat.Lifetime, () =>
    {
        _chat.OnProfileSaved();
        Profile = CreateProfile();
    });

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoIgnoredUsers))]
    public partial IReadOnlyList<PersonRowViewModel> IgnoredUsers { get; private set; } = [];

    public bool HasNoIgnoredUsers => IgnoredUsers.Count == 0;

    /// <summary>Reads the list again, after a change here or in another app.</summary>
    internal void RefreshIgnoredUsers()
        => IgnoredUsers = _chat.Session.IgnoredUsers
            .OrderBy(u => u.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(u => new PersonRowViewModel(u, u.DisplayName == u.UserId ? null : u.UserId, "Stop ignoring",
                row => _ = _chat.SetIgnoredAsync(row.User, ignore: false)))
            .ToList();

    [RelayCommand]
    private void Close() => _close();
}
