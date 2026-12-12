using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Dialog for permanently deactivating the account with password confirmation and optional data erasure.</summary>
public sealed partial class DeactivateAccountViewModel : ObservableObject
{
    private readonly IChatSession _session;
    private readonly CancellationToken _cancellationToken;
    private readonly Action _onDeactivated;
    private readonly Action _close;

    public DeactivateAccountViewModel(IChatSession session, CancellationToken cancellationToken, Action onDeactivated, Action close)
    {
        _session = session;
        _cancellationToken = cancellationToken;
        _onDeactivated = onDeactivated;
        _close = close;
    }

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
            await _session.DeactivateAccountAsync(CurrentPassword, Erase, _cancellationToken);
            _close();
            _onDeactivated();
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
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _close();
}
