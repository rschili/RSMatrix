using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Shows a new recovery key in a dialog over the chat, after creating one or resetting encryption from settings.</summary>
public sealed partial class RecoveryKeyViewModel(string userId, string recoveryKey, Action close) : ObservableObject
{
    public string UserId { get; } = userId;
    public string RecoveryKey { get; } = recoveryKey;

    [RelayCommand]
    private void Close() => close();
}
