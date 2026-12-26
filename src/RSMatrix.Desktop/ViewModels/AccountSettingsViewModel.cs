using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Account settings: the user's profile, notifications, the people they ignore and their devices.</summary>
public sealed partial class AccountSettingsViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;
    private readonly Action _close;

    public AccountSettingsViewModel(ChatViewModel chat, Action close, int initialPageIndex = 0)
    {
        _chat = chat;
        _close = close;
        SelectedPageIndex = initialPageIndex;
        Profile = CreateProfile();
        RefreshIgnoredUsers();
        RefreshNotifications();
        RefreshInvitesBlocked();
        Devices = new DevicesViewModel(chat);
    }

    // Set while the checkboxes take the session's values, which aren't changes of the user.
    private bool _isLoading;

    [ObservableProperty]
    public partial int SelectedPageIndex { get; set; }

    public bool CanBlockInvites => _chat.Client.Capabilities.BlockInvites;

    /// <summary>Whether room invites are blocked for the whole account. Saved right away.</summary>
    [ObservableProperty]
    public partial bool InvitesBlocked { get; set; }

    [ObservableProperty]
    public partial bool IsSavingInvitesBlocked { get; private set; }

    [ObservableProperty]
    public partial string? InvitesBlockedError { get; private set; }

    partial void OnInvitesBlockedChanged(bool value)
    {
        if (!_isLoading)
            _ = SaveInvitesBlockedAsync(value);
    }

    private async Task SaveInvitesBlockedAsync(bool blocked)
    {
        if (IsSavingInvitesBlocked)
        {
            RefreshInvitesBlocked();
            return;
        }
        IsSavingInvitesBlocked = true;
        InvitesBlockedError = null;
        try
        {
            await _chat.Client.SetInvitesBlockedAsync(blocked, _chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InvitesBlockedError = $"Saving failed: {ex.Message}";
        }
        finally
        {
            RefreshInvitesBlocked();
            IsSavingInvitesBlocked = false;
        }
    }

    /// <summary>Reads the invite blocking flag again, after a change here or in another app.</summary>
    internal void RefreshInvitesBlocked()
    {
        _isLoading = true;
        InvitesBlocked = _chat.Client.InvitesBlocked;
        _isLoading = false;
    }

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
            _ = SaveNotificationSettingAsync(token => _chat.Client.NotificationSettings.SetEnabledAsync(value, token));
    }

    partial void OnBotMessagesNotifyChanged(bool value)
    {
        if (!_isLoading)
            _ = SaveNotificationSettingAsync(token => _chat.Client.NotificationSettings.SetBotMessagesNotifyAsync(value, token));
    }

    private async Task SaveNotificationSettingAsync(Func<CancellationToken, Task> save)
    {
        if (IsSavingNotifications)
        {
            RefreshNotifications();
            return;
        }
        IsSavingNotifications = true;
        NotificationsError = null;
        try
        {
            await save(_chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NotificationsError = $"Saving failed: {ex.Message}";
        }
        finally
        {
            // Shows what the server has, which is the old value after a failure.
            RefreshNotifications();
            IsSavingNotifications = false;
        }
    }

    /// <summary>Reads the notification switches and muted users again, after a change here or in another app.</summary>
    internal void RefreshNotifications()
    {
        var notifications = _chat.Client.NotificationSettings;
        _isLoading = true;
        NotificationsEnabled = notifications.Enabled;
        BotMessagesNotify = notifications.BotMessagesNotify;
        _isLoading = false;
        RefreshMutedUsers();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoMutedUsers))]
    public partial IReadOnlyList<PersonRowViewModel> MutedUsers { get; private set; } = [];

    public bool HasNoMutedUsers => MutedUsers.Count == 0;

    internal void RefreshMutedUsers()
        => MutedUsers = _chat.Client.NotificationSettings.MutedUsers.Select(ResolveUser)
            .OrderBy(u => u.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(u => new PersonRowViewModel(u, u.DisplayName == u.UserId ? null : u.UserId, "Unmute",
                row => _ = _chat.SetMutedAsync(row.User, mute: false)))
            .ToList();

    public DevicesViewModel Devices { get; }

    /// <summary>Replaced by a fresh one after saving, so Save is off until the next change.</summary>
    [ObservableProperty]
    public partial ProfileViewModel Profile { get; private set; }

    private ProfileViewModel CreateProfile()
    {
        var profile = new ProfileViewModel(_chat.Client, _chat.Lifetime, () =>
        {
            _chat.OnProfileSaved();
            Profile = CreateProfile();
        }, _chat.OpenChangePassword, _chat.OpenAddEmail, _chat.OpenDeactivateAccount, _chat.Ask, _chat.OpenBrowser);
        _ = profile.LoadContactAddressesAsync();
        return profile;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoIgnoredUsers))]
    public partial IReadOnlyList<PersonRowViewModel> IgnoredUsers { get; private set; } = [];

    public bool HasNoIgnoredUsers => IgnoredUsers.Count == 0;

    /// <summary>Reads the list again, after a change here or in another app.</summary>
    internal void RefreshIgnoredUsers()
        => IgnoredUsers = _chat.Client.IgnoredUsers.Select(ResolveUser)
            .OrderBy(u => u.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(u => new PersonRowViewModel(u, u.DisplayName == u.UserId ? null : u.UserId, "Stop ignoring",
                row => _ = _chat.SetIgnoredAsync(row.User, ignore: false)))
            .ToList();

    private ChatUser ResolveUser(MatrixId id) => _chat.Client.GetKnownUser(id) is { } user
        ? ChatUser.From(user) : new(id.Full, id.Full);

    [RelayCommand]
    private void Close()
    {
        Devices.CancelEncryptionReset();
        _close();
    }
}
