using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Two-step dialog on the sign-in screen for resetting a forgotten password by email.</summary>
public sealed partial class ForgotPasswordViewModel(string? initialServer, Func<string, string, CancellationToken, Task<PasswordReset>> startReset,
    Action onReset, Action close) : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private PasswordReset? _reset;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Server { get; set; } = initialServer ?? "";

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
    private Task SendAsync() => RunAsync(async () =>
    {
        var reset = await startReset(Server.Trim(), Email.Trim(), _lifetime.Token);
        if (_lifetime.IsCancellationRequested)
        {
            reset.Dispose();
            return;
        }
        _reset = reset;
        IsWaitingForConfirmation = true;
    });

    private bool CanResend() => !IsBusy && _reset != null;

    [RelayCommand(CanExecute = nameof(CanResend))]
    private Task ResendAsync() => RunAsync(async () =>
    {
        if (_reset == null)
            return;
        await _reset.ResendAsync(_lifetime.Token);
        OnPropertyChanged(nameof(RequiresCode));
        OnPropertyChanged(nameof(InstructionText));
        StatusText = "Reset email sent again.";
    });

    private bool CanComplete() => !IsBusy && _reset != null && NewPassword.Length > 0 && ConfirmPassword.Length > 0
        && (!RequiresCode || !string.IsNullOrWhiteSpace(VerificationCode));

    [RelayCommand(CanExecute = nameof(CanComplete))]
    private Task CompleteAsync() => RunAsync(async () =>
    {
        if (_reset is not { } reset)
            return;
        if (NewPassword != ConfirmPassword)
        {
            ErrorText = "The new passwords don't match.";
            return;
        }
        var token = _lifetime.Token;
        if (reset.RequiresCode)
            await reset.SubmitCodeAsync(VerificationCode.Trim(), token);
        await reset.CompleteAsync(NewPassword, SignOutOtherDevices, token);
        Dispose();
        close();
        onReset();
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
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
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
    private void Cancel()
    {
        Dispose();
        close();
    }

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        _lifetime.Cancel();
        _reset?.Dispose();
        _reset = null;
        _lifetime.Dispose();
    }
}
