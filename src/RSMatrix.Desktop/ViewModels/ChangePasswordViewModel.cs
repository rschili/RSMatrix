using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Dialog for changing the account's password.</summary>
public sealed partial class ChangePasswordViewModel : ObservableObject
{
    private readonly IChatSession _session;
    private readonly CancellationToken _cancellationToken;
    private readonly Action<bool> _onChanged;
    private readonly Action _close;

    /// <param name="onChanged">Called with true when other devices were signed out.</param>
    public ChangePasswordViewModel(IChatSession session, CancellationToken cancellationToken, Action<bool> onChanged, Action close)
    {
        _session = session;
        _cancellationToken = cancellationToken;
        _onChanged = onChanged;
        _close = close;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string CurrentPassword { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string NewPassword { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string ConfirmPassword { get; set; } = "";

    [ObservableProperty]
    public partial bool SignOutOtherDevices { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsSaving { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    private bool CanSave() => !IsSaving && CurrentPassword.Length > 0 && NewPassword.Length > 0 && ConfirmPassword.Length > 0;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (NewPassword != ConfirmPassword)
        {
            ErrorText = "The new passwords don't match.";
            return;
        }
        IsSaving = true;
        ErrorText = null;
        try
        {
            await _session.ChangePasswordAsync(CurrentPassword, NewPassword, SignOutOtherDevices, _cancellationToken);
            var signedOutOthers = SignOutOtherDevices;
            _close();
            _onChanged(signedOutOthers);
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _close();
}
