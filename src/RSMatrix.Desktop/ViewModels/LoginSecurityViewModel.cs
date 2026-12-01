using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

public enum LoginSecurityPage
{
    /// <summary>Encryption is being set up for an account without it.</summary>
    SettingUp,

    /// <summary>Shows the new recovery key after setting up or resetting encryption.</summary>
    RecoveryKey,

    /// <summary>Offers to confirm this login from another app, or asks for the recovery key.</summary>
    Confirm,

    /// <summary>Waits until another app accepts to confirm this login.</summary>
    WaitingForOtherApp,

    /// <summary>Shows the emojis to compare with the other app.</summary>
    CompareEmojis,

    /// <summary>Replaces the account's encryption when the recovery key is lost.</summary>
    Reset,
}

/// <summary>
/// The screen that covers the app until this login can take part in chats: it sets up encryption for an account
/// without it, or confirms the login. It also comes back when another app changes the account's encryption.
/// </summary>
public sealed partial class LoginSecurityViewModel : ObservableObject
{
    private readonly IChatSession _session;
    private readonly Action _close;
    private readonly Func<Task> _signOut;

    /// <param name="notice">Says why the screen came back during a session, or null at sign-in.</param>
    /// <param name="close">Closes the screen and shows the chats.</param>
    /// <param name="signOut">Removes this login and ends the session.</param>
    public LoginSecurityViewModel(IChatSession session, LoginSecurity security, string? notice, Action close, Func<Task> signOut)
    {
        _session = session;
        Notice = notice;
        _close = close;
        _signOut = signOut;
        Page = security == LoginSecurity.EncryptionNotSetUp ? LoginSecurityPage.SettingUp : LoginSecurityPage.Confirm;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingUp), nameof(IsShowingRecoveryKey), nameof(IsConfirming), nameof(IsResetting),
        nameof(IsWaitingForOtherApp), nameof(IsComparingEmojis))]
    public partial LoginSecurityPage Page { get; private set; }

    public bool IsSettingUp => Page == LoginSecurityPage.SettingUp;

    public bool IsShowingRecoveryKey => Page == LoginSecurityPage.RecoveryKey;

    public bool IsConfirming => Page == LoginSecurityPage.Confirm;

    public bool IsResetting => Page == LoginSecurityPage.Reset;

    public bool IsWaitingForOtherApp => Page == LoginSecurityPage.WaitingForOtherApp;

    public bool IsComparingEmojis => Page == LoginSecurityPage.CompareEmojis;

    /// <summary>The emojis to compare, while <see cref="Page"/> shows them.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<ConfirmationEmoji> Emojis { get; private set; } = [];

    /// <summary>The running confirmation from another app, or null.</summary>
    private IEmojiConfirmation? _emojiConfirmation;

    public string? Notice { get; }

    /// <summary>The new recovery key, while <see cref="Page"/> shows it.</summary>
    [ObservableProperty]
    public partial string? RecoveryKey { get; private set; }

    /// <summary>What the user typed or pasted on the confirm page.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    public partial string EnteredRecoveryKey { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResetCommand))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand), nameof(ResetCommand), nameof(SetUpCommand), nameof(SignOutCommand),
        nameof(ConfirmFromOtherAppCommand), nameof(EmojisMatchCommand), nameof(EmojisDoNotMatchCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>Sets up encryption on the first page; runs right away and again when the user retries.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task SetUpAsync() => RunAsync(async () => ShowRecoveryKey(await _session.SetUpEncryptionAsync()),
        "Encryption couldn't be set up");

    private bool CanConfirm() => !IsBusy && !string.IsNullOrWhiteSpace(EnteredRecoveryKey);

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private Task ConfirmAsync() => RunAsync(async () =>
    {
        try
        {
            await _session.ConfirmWithRecoveryKeyAsync(EnteredRecoveryKey.Trim());
        }
        catch (ArgumentException)
        {
            ErrorMessage = "That recovery key doesn't match your account.";
            return;
        }
        _close();
    }, "This login couldn't be confirmed");

    /// <summary>Asks the other apps, waits for one to accept and shows the emojis.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ConfirmFromOtherAppAsync()
    {
        ErrorMessage = null;
        Page = LoginSecurityPage.WaitingForOtherApp;
        IEmojiConfirmation confirmation;
        try
        {
            confirmation = await _session.ConfirmFromOtherAppAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (Page == LoginSecurityPage.WaitingForOtherApp)
                ShowConfirmPage(ex.Message);
            return;
        }
        if (Page != LoginSecurityPage.WaitingForOtherApp)
        {
            // The user went back while the request was being sent.
            await confirmation.DisposeAsync();
            return;
        }
        _emojiConfirmation = confirmation;
        try
        {
            var emojis = await confirmation.GetEmojisAsync(CancellationToken.None);
            if (_emojiConfirmation != confirmation)
                return;
            Emojis = emojis;
            Page = LoginSecurityPage.CompareEmojis;
        }
        catch (Exception ex)
        {
            if (_emojiConfirmation != confirmation)
                return;
            await StopEmojiConfirmationAsync();
            ShowConfirmPage(ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task EmojisMatchAsync()
    {
        if (_emojiConfirmation is not { } confirmation)
            return;
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            await confirmation.ConfirmAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            await StopEmojiConfirmationAsync();
            ShowConfirmPage($"This login couldn't be confirmed: {ex.Message}");
            return;
        }
        finally
        {
            IsBusy = false;
        }
        await StopEmojiConfirmationAsync();
        _close();
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task EmojisDoNotMatchAsync()
    {
        await StopEmojiConfirmationAsync();
        ShowConfirmPage("This login wasn't confirmed, because the emojis didn't match.");
    }

    /// <summary>Leaves the waiting page and cancels the request.</summary>
    [RelayCommand]
    private async Task StopWaitingAsync()
    {
        ShowConfirmPage(null);
        await StopEmojiConfirmationAsync();
    }

    /// <summary>Cancels a running confirmation from another app, e.g. when this screen goes away.</summary>
    public async Task StopEmojiConfirmationAsync()
    {
        if (_emojiConfirmation is not { } confirmation)
            return;
        _emojiConfirmation = null;
        Emojis = [];
        await confirmation.DisposeAsync();
    }

    private void ShowConfirmPage(string? error)
    {
        Page = LoginSecurityPage.Confirm;
        ErrorMessage = error;
    }

    [RelayCommand]
    private void ShowReset()
    {
        ErrorMessage = null;
        Page = LoginSecurityPage.Reset;
    }

    [RelayCommand]
    private void Back()
    {
        ErrorMessage = null;
        Password = "";
        Page = LoginSecurityPage.Confirm;
    }

    private bool CanReset() => !IsBusy && !string.IsNullOrEmpty(Password);

    [RelayCommand(CanExecute = nameof(CanReset))]
    private Task ResetAsync() => RunAsync(async () =>
    {
        var recoveryKey = await _session.ResetEncryptionAsync(Password);
        Password = "";
        ShowRecoveryKey(recoveryKey);
    }, "Encryption couldn't be reset");

    [RelayCommand]
    private void Continue() => _close();

    public void ShowError(string message) => ErrorMessage = message;

    private bool IsIdle() => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task SignOutAsync() => RunAsync(_signOut, "Signing out failed");

    private void ShowRecoveryKey(string recoveryKey)
    {
        RecoveryKey = recoveryKey;
        Page = LoginSecurityPage.RecoveryKey;
    }

    private async Task RunAsync(Func<Task> action, string failure)
    {
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{failure}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
