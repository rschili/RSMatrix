using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public enum AccountSettingsPage
{
    Profile,
    Notifications,
    IgnoredUsers,
    Devices,
    ServerInfo,
}

/// <summary>Settings and server information for one Matrix account.</summary>
public sealed partial class AccountSettingsViewModel : ObservableObject
{
    private readonly Action _close;

    public AccountSettingsViewModel(ChatViewModel chat, Action close, AccountSettingsPage initialPage = AccountSettingsPage.Profile)
    {
        Chat = chat;
        _close = close;
        SelectedPageIndex = (int)initialPage;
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

    public ChatViewModel Chat { get; }

    [ObservableProperty]
    public partial ServerInfoViewModel? ServerInfo { get; private set; }

    partial void OnSelectedPageIndexChanged(int value)
    {
        if (value == (int)AccountSettingsPage.ServerInfo)
            ServerInfo ??= new ServerInfoViewModel(Chat);
    }

    public bool CanBlockInvites => Chat.Client.Capabilities.BlockInvites;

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
            await Chat.Client.SetInvitesBlockedAsync(blocked, Chat.Lifetime);
        }
        catch (OperationCanceledException) when (Chat.Lifetime.IsCancellationRequested)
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
        InvitesBlocked = Chat.Client.InvitesBlocked;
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
            _ = SaveNotificationSettingAsync(token => Chat.Client.NotificationSettings.SetEnabledAsync(value, token));
    }

    partial void OnBotMessagesNotifyChanged(bool value)
    {
        if (!_isLoading)
            _ = SaveNotificationSettingAsync(token => Chat.Client.NotificationSettings.SetBotMessagesNotifyAsync(value, token));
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
            await save(Chat.Lifetime);
        }
        catch (OperationCanceledException) when (Chat.Lifetime.IsCancellationRequested)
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
        var notifications = Chat.Client.NotificationSettings;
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

    [ObservableProperty]
    public partial string? MutedUsersError { get; private set; }

    private void Unmute(PersonRowViewModel row)
    {
        MutedUsersError = null;
        _ = Chat.SetMutedAsync(row.User, mute: false, error => MutedUsersError = error);
    }

    internal void RefreshMutedUsers()
        => MutedUsers = Chat.Client.NotificationSettings.MutedUsers.Select(ResolveUser)
            .OrderBy(u => u.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(u => new PersonRowViewModel(u, u.DisplayName == u.UserId ? null : u.UserId, "Unmute", Unmute))
            .ToList();

    public DevicesViewModel Devices { get; }

    /// <summary>Replaced by a fresh one after saving, so Save is off until the next change.</summary>
    [ObservableProperty]
    public partial ProfileViewModel Profile { get; private set; }

    private ProfileViewModel CreateProfile()
    {
        var profile = new ProfileViewModel(Chat.Client, Chat.Lifetime, () =>
        {
            Chat.OnProfileSaved();
            Profile = CreateProfile();
        }, Chat.OpenChangePassword, Chat.OpenAddEmail, Chat.OpenDeactivateAccount, Chat.AskAccount, Chat.OpenBrowser);
        _ = profile.LoadContactAddressesAsync();
        return profile;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoIgnoredUsers))]
    public partial IReadOnlyList<PersonRowViewModel> IgnoredUsers { get; private set; } = [];

    public bool HasNoIgnoredUsers => IgnoredUsers.Count == 0;

    [ObservableProperty]
    public partial string? IgnoredUsersError { get; private set; }

    private void StopIgnoring(PersonRowViewModel row)
    {
        IgnoredUsersError = null;
        _ = Chat.SetIgnoredAsync(row.User, ignore: false, error => IgnoredUsersError = error);
    }

    /// <summary>Reads the list again, after a change here or in another app.</summary>
    internal void RefreshIgnoredUsers()
        => IgnoredUsers = Chat.Client.IgnoredUsers.Select(ResolveUser)
            .OrderBy(u => u.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(u => new PersonRowViewModel(u, u.DisplayName == u.UserId ? null : u.UserId, "Stop ignoring", StopIgnoring))
            .ToList();

    private ChatUser ResolveUser(MatrixId id) => Chat.Client.GetKnownUser(id) is { } user
        ? ChatUser.From(user) : new(id.Full, id.Full);

    [RelayCommand]
    private void Close()
    {
        Devices.CancelEncryptionReset();
        _close();
    }
}
