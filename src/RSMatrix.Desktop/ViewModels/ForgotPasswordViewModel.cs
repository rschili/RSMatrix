using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Two-step dialog on the sign-in screen for resetting a forgotten password by email.</summary>
public sealed partial class ForgotPasswordViewModel : ObservableObject, IDisposable
{
    private readonly Func<string, string, CancellationToken, Task<IPasswordReset>> _startReset;
    private readonly Action _onReset;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime = new();
    private IPasswordReset? _reset;

    public ForgotPasswordViewModel(string? initialServer, Func<string, string, CancellationToken, Task<IPasswordReset>> startReset,
        Action onReset, Action close)
    {
        _startReset = startReset;
        _onReset = onReset;
        _close = close;
        Server = initialServer ?? "";
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Server { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Email { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnteringDetails), nameof(RequiresCode), nameof(InstructionText))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(CompleteCommand), nameof(ResendCommand))]
    public partial bool IsWaitingForConfirmation { get; private set; }

    public bool IsEnteringDetails => !IsWaitingForConfirmation;

    public bool RequiresCode => _reset?.RequiresCode ?? false;

    public string InstructionText => _reset == null
        ? ""
        : RequiresCode
            ? $"We sent a verification code to {_reset.Email}. Enter the code and choose a new password."
            : $"We sent a confirmation link to {_reset.Email}. Open the link in your email, then choose a new password.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompleteCommand))]
    public partial string VerificationCode { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompleteCommand))]
    public partial string NewPassword { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompleteCommand))]
    public partial string ConfirmPassword { get; set; } = "";

    [ObservableProperty]
    public partial bool SignOutOtherDevices { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(CompleteCommand), nameof(ResendCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? StatusText { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    private bool CanSend() => !IsBusy && !IsWaitingForConfirmation && !string.IsNullOrWhiteSpace(Server) && !string.IsNullOrWhiteSpace(Email);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        IsBusy = true;
        ErrorText = null;
        StatusText = null;
        try
        {
            _reset = await _startReset(Server.Trim(), Email.Trim(), _lifetime.Token);
            IsWaitingForConfirmation = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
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

    private bool CanResend() => !IsBusy && IsWaitingForConfirmation && _reset != null;

    [RelayCommand(CanExecute = nameof(CanResend))]
    private async Task ResendAsync()
    {
        if (_reset == null)
            return;
        IsBusy = true;
        ErrorText = null;
        StatusText = null;
        try
        {
            await _reset.ResendAsync(_lifetime.Token);
            OnPropertyChanged(nameof(RequiresCode));
            OnPropertyChanged(nameof(InstructionText));
            StatusText = "Reset email sent again.";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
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

    private bool CanComplete() => !IsBusy && IsWaitingForConfirmation && _reset != null
        && NewPassword.Length > 0 && ConfirmPassword.Length > 0
        && (!RequiresCode || !string.IsNullOrWhiteSpace(VerificationCode));

    [RelayCommand(CanExecute = nameof(CanComplete))]
    private async Task CompleteAsync()
    {
        if (_reset == null)
            return;
        if (NewPassword != ConfirmPassword)
        {
            ErrorText = "The new passwords don't match.";
            return;
        }
        IsBusy = true;
        ErrorText = null;
        StatusText = null;
        try
        {
            if (_reset.RequiresCode)
                await _reset.SubmitCodeAsync(VerificationCode.Trim(), _lifetime.Token);
            await _reset.CompleteAsync(NewPassword, SignOutOtherDevices, _lifetime.Token);
            Dispose();
            _close();
            _onReset();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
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
    private void Cancel()
    {
        Dispose();
        _close();
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _reset?.Dispose();
        _reset = null;
        _lifetime.Dispose();
    }
}
