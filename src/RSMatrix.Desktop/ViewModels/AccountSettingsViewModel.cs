using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Account settings: the user's profile, notifications, the people they ignore and their devices.</summary>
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
        var notifications = chat.Session.NotificationSettings;
        _isLoading = true;
        NotificationsEnabled = notifications.Enabled;
        BotMessagesNotify = notifications.BotMessagesNotify;
        _isLoading = false;
    }

    // Set while the checkboxes take the session's values, which aren't changes of the user.
    private bool _isLoading;

    /// <summary>Notifications for the whole account, on all the user's apps and devices. Saved right away.</summary>
    [ObservableProperty]
    public partial bool NotificationsEnabled { get; set; }

    /// <summary>Whether messages from bots notify like other messages. Saved right away.</summary>
    [ObservableProperty]
    public partial bool BotMessagesNotify { get; set; }

    [ObservableProperty]
    public partial bool IsSavingNotifications { get; private set; }

    [ObservableProperty]
    public partial string? NotificationsError { get; private set; }

    partial void OnNotificationsEnabledChanged(bool value)
    {
        if (!_isLoading)
            _ = SaveNotificationSettingAsync(token => _chat.Session.SetNotificationsEnabledAsync(value, token));
    }

    partial void OnBotMessagesNotifyChanged(bool value)
    {
        if (!_isLoading)
            _ = SaveNotificationSettingAsync(token => _chat.Session.SetBotMessagesNotifyAsync(value, token));
    }

    private async Task SaveNotificationSettingAsync(Func<CancellationToken, Task> save)
    {
        IsSavingNotifications = true;
        NotificationsError = null;
        try
        {
            await save(_chat.Lifetime);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NotificationsError = $"Saving failed: {ex.Message}";
        }
        // Shows what the server has, which is the old value after a failure.
        var notifications = _chat.Session.NotificationSettings;
        _isLoading = true;
        NotificationsEnabled = notifications.Enabled;
        BotMessagesNotify = notifications.BotMessagesNotify;
        _isLoading = false;
        IsSavingNotifications = false;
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
