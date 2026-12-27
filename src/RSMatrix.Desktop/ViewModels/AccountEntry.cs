using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>A saved account stays in sidebar order even while disconnected.</summary>
internal sealed class AccountEntry(AccountSettings settings)
{
    public AccountSettings Settings { get; } = settings;
    public string UserId => Settings.UserId;
    public LoginViewModel? Attempt { get; set; }
    public ChatViewModel? Chat { get; set; }
    public ConnectionState DisconnectedState { get; set; } = ConnectionState.Stopped;
    public ConnectionState State => Chat?.ConnectionState ?? (Attempt?.IsConnecting == true ? ConnectionState.Connecting : DisconnectedState);
    public string? Error => Chat?.ConnectionDetail ?? Attempt?.ErrorText;
}
