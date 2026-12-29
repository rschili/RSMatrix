using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public enum DeviceSecurityPage
{
    /// <summary>Encryption is being set up for an account without it.</summary>
    SettingUp,

    /// <summary>Shows the new recovery key after setting up or resetting encryption.</summary>
    RecoveryKey,

    /// <summary>Offers to verify this device from another device, or asks for the recovery key.</summary>
    Verify,

    /// <summary>Waits until another device accepts to verify this one.</summary>
    WaitingForOtherDevice,

    /// <summary>Shows the emojis to compare with the other device.</summary>
    CompareEmojis,

    /// <summary>Replaces the account's encryption when the recovery key is lost.</summary>
    Reset,
}

/// <summary>Sets up encryption or verifies the device before opening this account's rooms.</summary>
public sealed partial class DeviceSecurityViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;
    private readonly Action _close;
    private CancellationTokenSource? _resetCancellation;

    /// <param name="notice">Explains why verification is needed again, or null at sign-in.</param>
    /// <param name="close">Completes setup and makes this account's rooms available.</param>
    public DeviceSecurityViewModel(ChatViewModel chat, EncryptionState security, string? notice, Action close)
    {
        _chat = chat;
        IsWarningNotice = security == EncryptionState.IdentityChanged;
        Notice = security == EncryptionState.IdentityChanged && notice == null
            ? "Your account's encryption keys changed on the server since this device was verified. If you reset encryption in another app, verify this device with your new recovery key or another verified device. If you didn't reset encryption, someone or your server may have changed your keys."
            : notice;
        _close = close;
        Page = security == EncryptionState.AccountNotSetUp ? DeviceSecurityPage.SettingUp : DeviceSecurityPage.Verify;
    }

    [ObservableProperty]
    public partial bool IsDialog { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDefer))]
    public partial Action? Dismiss { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingUp), nameof(IsShowingRecoveryKey), nameof(IsVerifying), nameof(IsResetting),
        nameof(IsWaitingForOtherDevice), nameof(IsComparingEmojis), nameof(CanSignOut), nameof(CanDefer))]
    public partial DeviceSecurityPage Page { get; private set; }

    public bool IsSettingUp => Page == DeviceSecurityPage.SettingUp;

    public bool IsShowingRecoveryKey => Page == DeviceSecurityPage.RecoveryKey;

    public bool IsVerifying => Page == DeviceSecurityPage.Verify;

    public bool IsResetting => Page == DeviceSecurityPage.Reset;

    public bool IsWaitingForOtherDevice => Page == DeviceSecurityPage.WaitingForOtherDevice;

    public bool IsComparingEmojis => Page == DeviceSecurityPage.CompareEmojis;

    /// <summary>The emojis to compare, while <see cref="Page"/> shows them.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<VerificationEmoji> Emojis { get; private set; } = [];

    /// <summary>The running verification from another device, or null.</summary>
    private EmojiVerification? _emojiVerification;

    public string UserId => _chat.CurrentUser.UserId;

    public string? Notice { get; }

    public bool IsWarningNotice { get; }

    public bool HasRecoveryKey => _chat.Client.HasRecoveryKey;

    public bool ManagesAccountInBrowser => _chat.Client.ManagesAccountInBrowser;

    /// <summary>The page where the user confirms the reset, while waiting for that. Null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaitingForBrowserApproval))]
    public partial string? ApprovalUrl { get; private set; }

    public bool IsWaitingForBrowserApproval => ApprovalUrl != null;

    public string VerifyDescription => HasRecoveryKey
        ? "Your account uses encryption. Verify that this device is yours from another device where you're signed in, or with your recovery key."
        : "Your account uses encryption. Verify that this device is yours from another device where you're signed in.";

    /// <summary>The new recovery key, while <see cref="Page"/> shows it.</summary>
    [ObservableProperty]
    public partial string? RecoveryKey { get; private set; }

    /// <summary>What the user typed or pasted on the verify page.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(VerifyCommand))]
    public partial string EnteredRecoveryKey { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResetCommand))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(VerifyCommand), nameof(ResetCommand), nameof(SetUpCommand), nameof(SignOutCommand),
        nameof(VerifyFromOtherDeviceCommand), nameof(EmojisMatchCommand), nameof(EmojisDoNotMatchCommand))]
    [NotifyPropertyChangedFor(nameof(CanSignOut), nameof(CanDefer))]
    public partial bool IsBusy { get; private set; }

    partial void OnIsBusyChanged(bool value)
    {
        if (!value && !IsShowingRecoveryKey)
            _chat.ApplyPendingSecurityChange();
    }

    /// <summary>Sets up encryption on the first page; runs right away and again when the user retries.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task SetUpAsync() => RunAsync(async () => await ShowRecoveryKeyAsync(await _chat.Client.SetUpEncryptionAsync(_chat.Lifetime)),
        "Couldn't set up encryption");

    private bool CanVerify() => !IsBusy && !string.IsNullOrWhiteSpace(EnteredRecoveryKey);

    [RelayCommand(CanExecute = nameof(CanVerify))]
    private Task VerifyAsync() => RunAsync(async () =>
    {
        var key = EnteredRecoveryKey.Trim();
        try
        {
            await _chat.Client.VerifyWithRecoveryKeyAsync(key, _chat.Lifetime);
        }
        catch (ArgumentException)
        {
            ErrorText = "That recovery key doesn't match your account.";
            return;
        }
        await _chat.KeepRecoveryKeyAsync(key);
        _close();
    }, "Couldn't verify this device");

    /// <summary>Asks the other devices, waits for one to accept and shows the emojis.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task VerifyFromOtherDeviceAsync()
    {
        ErrorText = null;
        Page = DeviceSecurityPage.WaitingForOtherDevice;
        EmojiVerification verification;
        try
        {
            verification = await _chat.Client.RequestDeviceVerificationAsync(_chat.Lifetime);
        }
        catch (Exception ex)
        {
            if (Page == DeviceSecurityPage.WaitingForOtherDevice)
                ShowVerifyPage(ex is InvalidOperationException
                    ? "No other device where you're signed in can verify this one." : ex.Message);
            return;
        }
        if (Page != DeviceSecurityPage.WaitingForOtherDevice)
        {
            // The user went back while the request was being sent.
            await verification.DisposeAsync();
            return;
        }
        _emojiVerification = verification;
        try
        {
            var emojis = await verification.GetEmojisAsync(_chat.Lifetime);
            if (_emojiVerification != verification)
                return;
            Emojis = emojis;
            Page = DeviceSecurityPage.CompareEmojis;
        }
        catch (Exception ex)
        {
            if (_emojiVerification != verification)
                return;
            await StopEmojiVerificationAsync();
            ShowVerifyPage(VerificationError.Describe(ex));
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task EmojisMatchAsync() => _emojiVerification is { } verification
        ? ConfirmEmojisAsync(verification.ConfirmAsync, _chat.Client.CreateRecoveryKeyAsync)
        : Task.CompletedTask;

    internal async Task ConfirmEmojisAsync(Func<CancellationToken, Task> confirm, Func<CancellationToken, Task<string>> createRecoveryKey)
    {
        ErrorText = null;
        IsBusy = true;
        try
        {
            try
            {
                await confirm(_chat.Lifetime);
            }
            catch (Exception ex)
            {
                await StopEmojiVerificationAsync();
                ShowVerifyPage($"Couldn't verify this device: {VerificationError.Describe(ex)}");
                return;
            }
            await StopEmojiVerificationAsync();
            if (!_chat.Client.HasRecoveryKey)
            {
                try
                {
                    await ShowRecoveryKeyAsync(await createRecoveryKey(_chat.Lifetime));
                    return;
                }
                catch (Exception)
                {
                    // This device is already verified; leave the screen even if finishing recovery setup failed.
                }
            }
            _close();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task EmojisDoNotMatchAsync()
    {
        await StopEmojiVerificationAsync();
        ShowVerifyPage("This device wasn't verified, because the emojis didn't match.");
    }

    /// <summary>Leaves the waiting page and cancels the request.</summary>
    [RelayCommand]
    private async Task StopWaitingAsync()
    {
        ShowVerifyPage(null);
        await StopEmojiVerificationAsync();
    }

    /// <summary>Cancels a running verification from another device, e.g. when this screen goes away.</summary>
    public async Task StopEmojiVerificationAsync()
    {
        if (_emojiVerification is not { } verification)
            return;
        _emojiVerification = null;
        Emojis = [];
        await verification.DisposeAsync();
    }

    private void ShowVerifyPage(string? error)
    {
        Page = DeviceSecurityPage.Verify;
        ErrorText = error;
    }

    [RelayCommand]
    private void ShowReset()
    {
        ErrorText = null;
        Page = DeviceSecurityPage.Reset;
    }

    [RelayCommand]
    private void Back()
    {
        CancelReset();
        ErrorText = null;
        Password = "";
        Page = DeviceSecurityPage.Verify;
    }

    public void CancelReset()
    {
        _resetCancellation?.Cancel();
    }

    [RelayCommand]
    private void CancelOAuthReset() => CancelReset();

    private bool CanReset() => !IsBusy && (ManagesAccountInBrowser || !string.IsNullOrEmpty(Password));

    [RelayCommand(CanExecute = nameof(CanReset))]
    private async Task ResetAsync()
    {
        if (!ManagesAccountInBrowser)
        {
            await RunAsync(async () =>
            {
                var recoveryKey = await _chat.Client.ResetEncryptionAsync(Password, _chat.Lifetime);
                Password = "";
                await ShowRecoveryKeyAsync(recoveryKey);
            }, "Couldn't reset encryption");
            return;
        }

        await ResetInBrowserAsync(_chat.Client.StartEncryptionResetAsync);
    }

    internal async Task ResetInBrowserAsync(Func<CancellationToken, Task<EncryptionReset>> start)
    {
        ErrorText = null;
        IsBusy = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_chat.Lifetime);
        _resetCancellation = cts;
        try
        {
            var reset = await start(cts.Token);
            if (reset.ApprovalUrl != null)
            {
                if (!_chat.CanOpenBrowser)
                {
                    ErrorText = "Browser approval isn't available in this environment.";
                    return;
                }
                ApprovalUrl = reset.ApprovalUrl.AbsoluteUri;
                _chat.OpenBrowser(reset.ApprovalUrl);
            }
            var recoveryKey = await reset.CompleteAsync(cts.Token);
            await ShowRecoveryKeyAsync(recoveryKey);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't reset encryption: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_resetCancellation, cts))
                _resetCancellation = null;
            ApprovalUrl = null;
            IsBusy = false;
        }
    }

    public bool CanDefer => Dismiss != null && !IsBusy && (IsVerifying || IsSettingUp);

    [RelayCommand]
    private void Defer()
    {
        if (!CanDefer)
            return;
        EnteredRecoveryKey = "";
        Dismiss?.Invoke();
    }

    [RelayCommand]
    private void Continue() => _close();

    private bool IsIdle() => !IsBusy;

    public bool CanSignOut => !IsBusy && !IsShowingRecoveryKey;

    [RelayCommand(CanExecute = nameof(CanSignOut))]
    private void SignOut() => _chat.AskToSignOutCommand.Execute(null);

    internal async Task ShowRecoveryKeyAsync(string recoveryKey)
    {
        RecoveryKey = recoveryKey;
        Page = DeviceSecurityPage.RecoveryKey;
        await _chat.KeepRecoveryKeyAsync(recoveryKey);
    }

    private async Task RunAsync(Func<Task> action, string failure)
    {
        ErrorText = null;
        IsBusy = true;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ErrorText = $"{failure}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
