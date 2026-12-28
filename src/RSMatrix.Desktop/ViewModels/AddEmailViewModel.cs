using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Two-step dialog for adding and verifying a contact email address on the homeserver.</summary>
public sealed partial class AddEmailViewModel(MatrixClient client, CancellationToken cancellationToken,
    Action onAdded, Action close) : ObservableObject
{
    private EmailVerification? _verification;

    public string UserId => client.CurrentUser.UserId.Full;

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
    private Task SendAsync() => RunAsync(async () =>
    {
        _verification = await client.StartAddEmailAsync(Email.Trim(), cancellationToken);
        IsWaitingForConfirmation = true;
    });

    private bool CanResend() => !IsBusy && _verification != null;

    [RelayCommand(CanExecute = nameof(CanResend))]
    private Task ResendAsync() => RunAsync(async () =>
    {
        if (_verification == null)
            return;
        await _verification.ResendAsync(cancellationToken);
        OnPropertyChanged(nameof(RequiresCode));
        OnPropertyChanged(nameof(InstructionText));
        StatusText = "Verification email sent again.";
    });

    private bool CanComplete() => !IsBusy && _verification != null
        && CurrentPassword.Length > 0 && (!RequiresCode || !string.IsNullOrWhiteSpace(VerificationCode));

    [RelayCommand(CanExecute = nameof(CanComplete))]
    private Task CompleteAsync() => RunAsync(async () =>
    {
        if (_verification == null)
            return;
        if (_verification.RequiresCode)
            await _verification.SubmitCodeAsync(VerificationCode.Trim(), cancellationToken);
        await _verification.CompleteAsync(CurrentPassword, cancellationToken);
        close();
        onAdded();
    });

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        ErrorText = null;
        StatusText = null;
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = AccountErrors.ForEmail(ex, RequiresCode);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => close();
}
