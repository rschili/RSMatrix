using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Shows a new recovery key in a dialog over the chat, after creating one or resetting encryption from settings.</summary>
public sealed partial class RecoveryKeyViewModel(string recoveryKey, Action close) : ObservableObject
{
    public string RecoveryKey { get; } = recoveryKey;

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    public void ShowError(string message) => ErrorMessage = message;

    [RelayCommand]
    private void Close() => close();
}
