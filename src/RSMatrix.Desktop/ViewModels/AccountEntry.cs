using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>An account stays in sidebar order even while disconnected.</summary>
public sealed partial class AccountEntry(AccountSettings settings, Action? saveSettings = null) : ObservableObject
{
    internal AccountSettings Settings { get; } = settings;
    internal bool IsSaved { get; set; } = true;
    public string UserId => Settings.UserId;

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
    [NotifyPropertyChangedFor(nameof(ConnectionText), nameof(ConnectionAction), nameof(CanSwitch), nameof(HasAccountMenu))]
    public partial ChatViewModel? Chat { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitch))]
    public partial bool IsSelected { get; internal set; }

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
    public bool CanSwitch => !IsSelected && Chat != null;
    internal bool HasFailedLogin => IsSaved && Attempt is { IsConnecting: false };
    public bool HasAccountMenu => Chat != null || HasFailedLogin;
    internal ConnectionState DisconnectedState { get; set; } = ConnectionState.Stopped;
    internal ConnectionState State => Chat?.ConnectionState ?? (Attempt?.IsConnecting == true ? ConnectionState.Connecting : DisconnectedState);
    internal string? Error => Chat?.ConnectionDetail ?? Attempt?.ErrorText;
    public string ConnectionText => Chat?.SecurityReminder ?? Chat?.ConnectionText
        ?? (Disconnecting != null ? "Disconnecting…" : State == ConnectionState.Connecting ? "Connecting…" : Error ?? "Disconnected");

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
