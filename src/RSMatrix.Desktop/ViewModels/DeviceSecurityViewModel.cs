using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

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

/// <summary>
/// The screen that covers the app until this device can take part in chats: it sets up encryption for an account
/// without it, or verifies the device. It also comes back when another app changes the account's encryption.
/// </summary>
public sealed partial class DeviceSecurityViewModel : ObservableObject
{
    private readonly IChatSession _session;
    private readonly Action _close;
    private readonly Func<Task> _signOut;
    private readonly Action<Uri>? _openBrowser;
    private CancellationTokenSource? _resetCancellation;

    /// <param name="notice">Says why the screen came back during a session, or null at sign-in.</param>
    /// <param name="close">Closes the screen and shows the chats.</param>
    /// <param name="signOut">Removes this device and ends the session.</param>
    public DeviceSecurityViewModel(IChatSession session, DeviceSecurity security, string? notice, Action close, Func<Task> signOut,
        Action<Uri>? openBrowser = null)
    {
        _session = session;
        IsWarningNotice = security == DeviceSecurity.IdentityChanged;
        Notice = security == DeviceSecurity.IdentityChanged && notice == null
            ? "Your account's encryption keys changed on the server since this device was verified. If you reset encryption in another app, verify this device with your new recovery key or another verified device. If you didn't reset encryption, someone or your server may have changed your keys."
            : notice;
        _close = close;
        _signOut = signOut;
        _openBrowser = openBrowser;
        Page = security == DeviceSecurity.EncryptionNotSetUp ? DeviceSecurityPage.SettingUp : DeviceSecurityPage.Verify;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingUp), nameof(IsShowingRecoveryKey), nameof(IsVerifying), nameof(IsResetting),
        nameof(IsWaitingForOtherDevice), nameof(IsComparingEmojis))]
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
    private IEmojiVerification? _emojiVerification;

    public string? Notice { get; }

    public bool IsWarningNotice { get; }

    public bool HasRecoveryKey => _session.HasRecoveryKey;

    public bool ManagesAccountInBrowser => _session.ManagesAccountInBrowser;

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
    public partial bool IsBusy { get; private set; }

    /// <summary>Sets up encryption on the first page; runs right away and again when the user retries.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task SetUpAsync() => RunAsync(async () => ShowRecoveryKey(await _session.SetUpEncryptionAsync(CancellationToken.None)),
        "Encryption couldn't be set up");

    private bool CanVerify() => !IsBusy && !string.IsNullOrWhiteSpace(EnteredRecoveryKey);

    [RelayCommand(CanExecute = nameof(CanVerify))]
    private Task VerifyAsync() => RunAsync(async () =>
    {
        try
        {
            await _session.VerifyWithRecoveryKeyAsync(EnteredRecoveryKey.Trim(), CancellationToken.None);
        }
        catch (ArgumentException)
        {
            ErrorText = "That recovery key doesn't match your account.";
            return;
        }
        _close();
    }, "This device couldn't be verified");

    /// <summary>Asks the other devices, waits for one to accept and shows the emojis.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task VerifyFromOtherDeviceAsync()
    {
        ErrorText = null;
        Page = DeviceSecurityPage.WaitingForOtherDevice;
        IEmojiVerification verification;
        try
        {
            verification = await _session.VerifyFromOtherDeviceAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (Page == DeviceSecurityPage.WaitingForOtherDevice)
                ShowVerifyPage(ex.Message);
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
            var emojis = await verification.GetEmojisAsync(CancellationToken.None);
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
            ShowVerifyPage(ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task EmojisMatchAsync()
    {
        if (_emojiVerification is not { } verification)
            return;
        ErrorText = null;
        IsBusy = true;
        try
        {
            await verification.ConfirmAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            await StopEmojiVerificationAsync();
            ShowVerifyPage($"This device couldn't be verified: {ex.Message}");
            return;
        }
        finally
        {
            IsBusy = false;
        }
        await StopEmojiVerificationAsync();
        if (!_session.HasRecoveryKey)
        {
            IsBusy = true;
            try
            {
                var recoveryKey = await _session.CreateRecoveryKeyAsync(CancellationToken.None);
                ShowRecoveryKey(recoveryKey);
                return;
            }
            catch (Exception)
            {
                // This device is already verified; leave the screen even if finishing recovery setup failed.
            }
            finally
            {
                IsBusy = false;
            }
        }
        _close();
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
                var recoveryKey = await _session.ResetEncryptionAsync(Password, CancellationToken.None);
                Password = "";
                ShowRecoveryKey(recoveryKey);
            }, "Encryption couldn't be reset");
            return;
        }

        ErrorText = null;
        IsBusy = true;
        using var cts = new CancellationTokenSource();
        _resetCancellation = cts;
        try
        {
            var reset = await _session.StartEncryptionResetAsync(cts.Token);
            if (reset.ApprovalUrl != null)
            {
                if (_openBrowser == null)
                {
                    ErrorText = "Browser approval isn't available in this environment.";
                    return;
                }
                ApprovalUrl = reset.ApprovalUrl.AbsoluteUri;
                _openBrowser(reset.ApprovalUrl);
            }
            var recoveryKey = await reset.CompleteAsync(cts.Token);
            ShowRecoveryKey(recoveryKey);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Encryption couldn't be reset: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_resetCancellation, cts))
                _resetCancellation = null;
            ApprovalUrl = null;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Continue() => _close();

    public void ShowError(string message) => ErrorText = message;

    private bool IsIdle() => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task SignOutAsync() => RunAsync(_signOut, "Signing out failed");

    private void ShowRecoveryKey(string recoveryKey)
    {
        RecoveryKey = recoveryKey;
        Page = DeviceSecurityPage.RecoveryKey;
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
