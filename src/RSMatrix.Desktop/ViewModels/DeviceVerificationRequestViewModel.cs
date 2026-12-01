using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

public enum DeviceVerificationRequestPage
{
    /// <summary>Shows which device asks, with the choice to compare emojis or decline.</summary>
    Ask,

    /// <summary>Waits until both apps worked out the emojis.</summary>
    Waiting,

    CompareEmojis,

    /// <summary>The other device is verified.</summary>
    Done,

    Failed,
}

/// <summary>
/// The dialog for another device of the user that asks this one to verify it, usually right after signing in there.
/// It closes by itself when the request expires before the user answered.
/// </summary>
public sealed partial class DeviceVerificationRequestViewModel : ObservableObject
{
    private readonly IDeviceVerificationRequest _request;
    private readonly Action _close;
    private IEmojiVerification? _verification;
    private bool _closed;

    /// <param name="close">Removes the dialog.</param>
    public DeviceVerificationRequestViewModel(IDeviceVerificationRequest request, Action close)
    {
        _request = request;
        _close = close;
        _ = CloseWhenExpiredAsync();
    }

    public string DeviceName => _request.DeviceName ?? _request.DeviceId;

    public string DeviceId => _request.DeviceId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAsking), nameof(IsWaiting), nameof(IsComparingEmojis), nameof(IsDone), nameof(IsFailed))]
    public partial DeviceVerificationRequestPage Page { get; private set; }

    public bool IsAsking => Page == DeviceVerificationRequestPage.Ask;

    public bool IsWaiting => Page == DeviceVerificationRequestPage.Waiting;

    public bool IsComparingEmojis => Page == DeviceVerificationRequestPage.CompareEmojis;

    public bool IsDone => Page == DeviceVerificationRequestPage.Done;

    public bool IsFailed => Page == DeviceVerificationRequestPage.Failed;

    /// <summary>The emojis to compare, while <see cref="Page"/> shows them.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<VerificationEmoji> Emojis { get; private set; } = [];

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(DeclineCommand), nameof(EmojisMatchCommand), nameof(EmojisDoNotMatchCommand))]
    public partial bool IsBusy { get; private set; }

    private bool IsIdle() => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task StartAsync()
    {
        Page = DeviceVerificationRequestPage.Waiting;
        try
        {
            _verification = await _request.AcceptAsync(CancellationToken.None);
            if (_closed)
            {
                await StopAsync();
                return;
            }
            var emojis = await _verification.GetEmojisAsync(CancellationToken.None);
            if (_closed)
                return;
            Emojis = emojis;
            Page = DeviceVerificationRequestPage.CompareEmojis;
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
            await _request.DeclineAsync(CancellationToken.None);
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
        if (_verification is not { } verification)
            return;
        IsBusy = true;
        try
        {
            await verification.ConfirmAsync(CancellationToken.None);
            await StopAsync();
            if (!_closed)
                Page = DeviceVerificationRequestPage.Done;
        }
        catch (Exception ex)
        {
            await FailAsync($"The device couldn't be verified: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Cancels the comparison; the other device hears that the emojis didn't match.</summary>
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
            await Task.Delay(Timeout.Infinite, _request.Expired);
        }
        catch (OperationCanceledException)
        {
        }
        if (Page == DeviceVerificationRequestPage.Ask)
            Close();
    }

    private async Task FailAsync(string message)
    {
        await StopAsync();
        if (_closed)
            return;
        ErrorMessage = message;
        Page = DeviceVerificationRequestPage.Failed;
    }

    private async Task StopAsync()
    {
        if (_verification is not { } verification)
            return;
        _verification = null;
        await verification.DisposeAsync();
    }

    private void Close()
    {
        if (_closed)
            return;
        _closed = true;
        _close();
    }
}
