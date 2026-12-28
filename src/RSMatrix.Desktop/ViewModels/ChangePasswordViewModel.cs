using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Dialog for changing the account's password.</summary>
/// <param name="onChanged">Called with true when other devices were signed out.</param>
public sealed partial class ChangePasswordViewModel(MatrixClient client, CancellationToken cancellationToken,
    Action<bool> onChanged, Action close) : ObservableObject
{
    public string UserId => client.CurrentUser.UserId.Full;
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
            var signedOutOthers = SignOutOtherDevices;
            await client.ChangePasswordAsync(CurrentPassword, NewPassword, signedOutOthers, cancellationToken);
            close();
            onChanged(signedOutOthers);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = AccountErrors.ForPassword(ex);
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => close();
}
