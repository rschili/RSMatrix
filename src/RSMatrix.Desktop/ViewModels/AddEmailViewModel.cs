using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Two-step dialog for adding and verifying a contact email address on the homeserver.</summary>
public sealed partial class AddEmailViewModel : ObservableObject
{
    private readonly IChatSession _session;
    private readonly CancellationToken _cancellationToken;
    private readonly Action _onAdded;
    private readonly Action _close;
    private IEmailVerification? _verification;

    public AddEmailViewModel(IChatSession session, CancellationToken cancellationToken, Action onAdded, Action close)
    {
        _session = session;
        _cancellationToken = cancellationToken;
        _onAdded = onAdded;
        _close = close;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Email { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnteringEmail), nameof(RequiresCode), nameof(InstructionText))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(CompleteCommand), nameof(ResendCommand))]
    public partial bool IsWaitingForConfirmation { get; private set; }

    public bool IsEnteringEmail => !IsWaitingForConfirmation;

    public bool RequiresCode => _verification?.RequiresCode ?? false;

    public string InstructionText => _verification == null
        ? ""
        : RequiresCode
            ? $"We sent a verification code to {_verification.Email}. Enter the code and your password to finish."
            : $"We sent a confirmation link to {_verification.Email}. Open the link in your email, then enter your password to finish.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompleteCommand))]
    public partial string VerificationCode { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompleteCommand))]
    public partial string CurrentPassword { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(CompleteCommand), nameof(ResendCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? StatusText { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    private bool CanSend() => !IsBusy && !IsWaitingForConfirmation && !string.IsNullOrWhiteSpace(Email);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        IsBusy = true;
        ErrorText = null;
        StatusText = null;
        try
        {
            _verification = await _session.StartAddEmailAsync(Email.Trim(), _cancellationToken);
            IsWaitingForConfirmation = true;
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

    private bool CanResend() => !IsBusy && IsWaitingForConfirmation && _verification != null;

    [RelayCommand(CanExecute = nameof(CanResend))]
    private async Task ResendAsync()
    {
        if (_verification == null)
            return;
        IsBusy = true;
        ErrorText = null;
        StatusText = null;
        try
        {
            await _verification.ResendAsync(_cancellationToken);
            OnPropertyChanged(nameof(RequiresCode));
            OnPropertyChanged(nameof(InstructionText));
            StatusText = "Verification email sent again.";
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

    private bool CanComplete() => !IsBusy && IsWaitingForConfirmation && _verification != null
        && CurrentPassword.Length > 0 && (!RequiresCode || !string.IsNullOrWhiteSpace(VerificationCode));

    [RelayCommand(CanExecute = nameof(CanComplete))]
    private async Task CompleteAsync()
    {
        if (_verification == null)
            return;
        IsBusy = true;
        ErrorText = null;
        StatusText = null;
        try
        {
            if (_verification.RequiresCode)
                await _verification.SubmitCodeAsync(VerificationCode.Trim(), _cancellationToken);
            await _verification.CompleteAsync(CurrentPassword, _cancellationToken);
            _close();
            _onAdded();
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
