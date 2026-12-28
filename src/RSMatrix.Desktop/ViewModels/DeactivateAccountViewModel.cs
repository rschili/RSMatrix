using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Dialog for permanently deactivating the account with password confirmation and optional data erasure.</summary>
public sealed partial class DeactivateAccountViewModel(MatrixClient client, CancellationToken cancellationToken,
    Action onDeactivated, Action close) : ObservableObject
{
    public string UserId => client.CurrentUser.UserId.Full;

    public string WarningText =>
        "This permanently deletes your account on this server. You won't be able to sign in again or recover this username.";

    [ObservableProperty]
    public partial bool Erase { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeactivateCommand))]
    public partial string CurrentPassword { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeactivateCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    private bool CanDeactivate() => !IsBusy && CurrentPassword.Length > 0;

    [RelayCommand(CanExecute = nameof(CanDeactivate))]
    private async Task DeactivateAsync()
    {
        IsBusy = true;
        ErrorText = null;
        try
        {
            await client.DeactivateAccountAsync(CurrentPassword, Erase, cancellationToken);
            close();
            onDeactivated();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => close();
}
