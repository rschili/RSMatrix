using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>An account stays in sidebar order even while disconnected.</summary>
public sealed partial class AccountEntry(AccountSettings settings) : ObservableObject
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
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionText), nameof(ConnectionAction))]
    internal partial LoginViewModel? Attempt { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionText), nameof(ConnectionAction), nameof(CanSwitch))]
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
            OnPropertyChanged(nameof(ConnectionAction));
        if (e.PropertyName is nameof(LoginViewModel.IsConnecting) or nameof(LoginViewModel.ErrorText))
            OnPropertyChanged(nameof(ConnectionText));
    }

    partial void OnChatChanged(ChatViewModel? oldValue, ChatViewModel? newValue)
    {
        if (oldValue != null)
            oldValue.PropertyChanged -= OnChatPropertyChanged;
        if (newValue != null)
            newValue.PropertyChanged += OnChatPropertyChanged;
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatViewModel.ConnectionText) or nameof(ChatViewModel.SecurityReminder))
            OnPropertyChanged(nameof(ConnectionText));
    }
}
