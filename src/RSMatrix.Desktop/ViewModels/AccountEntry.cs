using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>An account stays in sidebar order even while disconnected.</summary>
public sealed partial class AccountEntry(AccountSettings settings, Action? saveSettings = null) : ObservableObject
{
    internal AccountSettings Settings { get; } = settings;
    internal bool IsSaved { get; set; } = true;
    public string UserId => Settings.UserId;
    public string DisplayName => Chat?.CurrentUser.DisplayName ?? UserId;

    [ObservableProperty]
    public partial bool ShowDivider { get; internal set; }

    public bool IsExpanded
    {
        get => !Settings.IsCollapsed;
        internal set
        {
            Settings.IsCollapsed = !value;
            OnPropertyChanged();
            saveSettings?.Invoke();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionText), nameof(ConnectionAction), nameof(HasAccountMenu))]
    internal partial LoginViewModel? Attempt { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(ConnectionText), nameof(ConnectionAction), nameof(CanSwitch), nameof(HasAccountMenu))]
    public partial ChatViewModel? Chat { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionText), nameof(ConnectionAction))]
    internal partial Task? Disconnecting { get; set; }

    public string? ConnectionAction => Attempt switch
    {
        { IsConnecting: true } => "Cancel",
        { CanRetryResume: true } => "Retry",
        not null => "Sign in…",
        null when Settings.StayDisconnected && Disconnecting == null => "Connect",
        _ => null,
    };
    public bool CanSwitch => Chat is { IsSelected: false };
    internal bool HasFailedLogin => IsSaved && Attempt is { IsConnecting: false };
    public bool HasAccountMenu => Chat != null || HasFailedLogin;

    public string ConnectionText => Chat?.SecurityReminder ?? Chat?.ConnectionText ?? Attempt switch
    {
        { IsConnecting: true } => "Connecting…",
        { ErrorText: { } error } => error,
        _ when Disconnecting != null => "Disconnecting…",
        _ => "Disconnected",
    };

    partial void OnAttemptChanged(LoginViewModel? oldValue, LoginViewModel? newValue)
    {
        if (oldValue != null)
            oldValue.PropertyChanged -= OnAttemptPropertyChanged;
        if (newValue != null)
            newValue.PropertyChanged += OnAttemptPropertyChanged;
    }

    private void OnAttemptPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoginViewModel.IsConnecting))
        {
            OnPropertyChanged(nameof(ConnectionAction));
            OnPropertyChanged(nameof(HasAccountMenu));
        }
        if (e.PropertyName is nameof(LoginViewModel.IsConnecting) or nameof(LoginViewModel.ErrorText))
            OnPropertyChanged(nameof(ConnectionText));
    }

    partial void OnChatChanged(ChatViewModel? oldValue, ChatViewModel? newValue)
    {
        if (oldValue != null)
        {
            oldValue.PropertyChanged -= OnChatPropertyChanged;
            oldValue.Presence.PropertyChanged -= OnPresencePropertyChanged;
        }
        if (newValue != null)
        {
            newValue.PropertyChanged += OnChatPropertyChanged;
            newValue.Presence.PropertyChanged += OnPresencePropertyChanged;
        }
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ChatViewModel chat)
            return;
        switch (e.PropertyName)
        {
            case nameof(ChatViewModel.CurrentUser):
                OnPropertyChanged(nameof(DisplayName));
                return;
            case nameof(ChatViewModel.IsSelected):
                OnPropertyChanged(nameof(CanSwitch));
                return;
            case nameof(ChatViewModel.ConnectionText):
            case nameof(ChatViewModel.SecurityReminder):
                OnPropertyChanged(nameof(ConnectionText));
                return;
            case nameof(ChatViewModel.SelectedConversation) when chat.SelectedConversation?.Room.RoomId is { } roomId:
                Settings.LastRoomId = roomId;
                break;
            case nameof(ChatViewModel.CollapsedGroups):
                Settings.CollapsedGroups = chat.CollapsedGroups;
                break;
            case nameof(ChatViewModel.ShowSpacesAtTopLevel):
                Settings.ShowSpacesAtTopLevel = chat.ShowSpacesAtTopLevel;
                break;
            default:
                return;
        }
        saveSettings?.Invoke();
    }

    private void OnPresencePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(OwnPresenceViewModel.Mode) || sender is not OwnPresenceViewModel presence)
            return;
        Settings.PresenceMode = presence.Mode;
        saveSettings?.Invoke();
    }
}
