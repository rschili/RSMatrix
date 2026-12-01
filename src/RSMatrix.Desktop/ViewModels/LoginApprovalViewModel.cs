using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

public enum LoginApprovalPage
{
    /// <summary>Shows which login asks, with the choice to compare emojis or decline.</summary>
    Ask,

    /// <summary>Waits until both apps worked out the emojis.</summary>
    Waiting,

    CompareEmojis,

    /// <summary>The other login is confirmed.</summary>
    Done,

    Failed,
}

/// <summary>
/// The dialog for another login of the user that asks this one to confirm it, usually right after signing in there.
/// It closes by itself when the request expires before the user answered.
/// </summary>
public sealed partial class LoginApprovalViewModel : ObservableObject
{
    private readonly ILoginApproval _approval;
    private readonly Action _close;
    private IEmojiConfirmation? _confirmation;
    private bool _closed;

    /// <param name="close">Removes the dialog.</param>
    public LoginApprovalViewModel(ILoginApproval approval, Action close)
    {
        _approval = approval;
        _close = close;
        _ = CloseWhenExpiredAsync();
    }

    public string LoginName => _approval.LoginName ?? _approval.LoginId;

    public string LoginId => _approval.LoginId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAsking), nameof(IsWaiting), nameof(IsComparingEmojis), nameof(IsDone), nameof(IsFailed))]
    public partial LoginApprovalPage Page { get; private set; }

    public bool IsAsking => Page == LoginApprovalPage.Ask;

    public bool IsWaiting => Page == LoginApprovalPage.Waiting;

    public bool IsComparingEmojis => Page == LoginApprovalPage.CompareEmojis;

    public bool IsDone => Page == LoginApprovalPage.Done;

    public bool IsFailed => Page == LoginApprovalPage.Failed;

    /// <summary>The emojis to compare, while <see cref="Page"/> shows them.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<ConfirmationEmoji> Emojis { get; private set; } = [];

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(DeclineCommand), nameof(EmojisMatchCommand), nameof(EmojisDoNotMatchCommand))]
    public partial bool IsBusy { get; private set; }

    private bool IsIdle() => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task StartAsync()
    {
        Page = LoginApprovalPage.Waiting;
        try
        {
            _confirmation = await _approval.AcceptAsync(CancellationToken.None);
            if (_closed)
            {
                await StopAsync();
                return;
            }
            var emojis = await _confirmation.GetEmojisAsync(CancellationToken.None);
            if (_closed)
                return;
            Emojis = emojis;
            Page = LoginApprovalPage.CompareEmojis;
        }
        catch (Exception ex)
        {
            await FailAsync(ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task DeclineAsync()
    {
        IsBusy = true;
        try
        {
            await _approval.DeclineAsync(CancellationToken.None);
            Close();
        }
        catch (Exception ex)
        {
            await FailAsync($"Declining failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task EmojisMatchAsync()
    {
        if (_confirmation is not { } confirmation)
            return;
        IsBusy = true;
        try
        {
            await confirmation.ConfirmAsync(CancellationToken.None);
            await StopAsync();
            if (!_closed)
                Page = LoginApprovalPage.Done;
        }
        catch (Exception ex)
        {
            await FailAsync($"The login couldn't be confirmed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Cancels the comparison; the other login hears that the emojis didn't match.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task EmojisDoNotMatchAsync()
    {
        Close();
        await StopAsync();
    }

    /// <summary>
    /// Esc and the Close button: ignores the request before the user started, and cancels a running comparison.
    /// </summary>
    [RelayCommand]
    public async Task DismissAsync()
    {
        Close();
        await StopAsync();
    }

    private async Task CloseWhenExpiredAsync()
    {
        try
        {
            await Task.Delay(Timeout.Infinite, _approval.Expired);
        }
        catch (OperationCanceledException)
        {
        }
        if (Page == LoginApprovalPage.Ask)
            Close();
    }

    private async Task FailAsync(string message)
    {
        await StopAsync();
        if (_closed)
            return;
        ErrorMessage = message;
        Page = LoginApprovalPage.Failed;
    }

    private async Task StopAsync()
    {
        if (_confirmation is not { } confirmation)
            return;
        _confirmation = null;
        await confirmation.DisposeAsync();
    }

    private void Close()
    {
        if (_closed)
            return;
        _closed = true;
        _close();
    }
}
