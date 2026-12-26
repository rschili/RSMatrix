using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public enum UserVerificationPage
{
    /// <summary>Explains emoji verification before sending the request.</summary>
    Intro,

    /// <summary>Waits for the other user to accept and for both clients to derive the emojis.</summary>
    Waiting,

    CompareEmojis,

    Done,

    Failed,
}

/// <summary>
/// Non-modal top banner for an incoming user verification request. Disappears automatically when the request expires.
/// </summary>
public sealed partial class UserVerificationBannerViewModel : ObservableObject
{
    private readonly UserVerificationRequest _request;
    private readonly Action<UserVerificationRequest> _accept;
    private readonly Action _dismiss;
    private bool _closed;

    public UserVerificationBannerViewModel(UserVerificationRequest request, Action<UserVerificationRequest> accept, Action dismiss)
    {
        _request = request;
        User = ChatUser.From(request.From);
        _accept = accept;
        _dismiss = dismiss;
        _ = DismissWhenExpiredAsync();
    }

    public ChatUser User { get; }

    public string PromptText => $"{User.DisplayName} wants to confirm identities with you.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand), nameof(DeclineCommand))]
    public partial bool IsBusy { get; private set; }

    private bool IsIdle() => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void Accept()
    {
        if (_closed)
            return;
        _closed = true;
        _dismiss();
        _accept(_request);
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task DeclineAsync()
    {
        if (_closed)
            return;
        IsBusy = true;
        try
        {
            await _request.DeclineAsync();
        }
        catch
        {
        }
        finally
        {
            IsBusy = false;
            Close();
        }
    }

    private async Task DismissWhenExpiredAsync()
    {
        try
        {
            await Task.Delay(Timeout.Infinite, _request.Expired);
        }
        catch (OperationCanceledException)
        {
        }
        Close();
    }

    private void Close()
    {
        if (_closed)
            return;
        _closed = true;
        _dismiss();
    }
}

/// <summary>
/// Dialog for an interactive user-to-user emoji verification. Supports both initiating a new request (starting at
/// <see cref="UserVerificationPage.Intro"/>) and continuing an accepted incoming request (starting at
/// <see cref="UserVerificationPage.Waiting"/>).
/// </summary>
public sealed partial class UserVerificationViewModel : ObservableObject
{
    private readonly Func<CancellationToken, Task<EmojiVerification>> _startVerification;
    private readonly Action _close;
    private readonly UserVerificationRequest? _request;
    private readonly CancellationTokenSource _lifetime = new();
    private EmojiVerification? _verification;
    private bool _closed;

    /// <summary>Opens the dialog on the intro step to verify <paramref name="user"/>.</summary>
    public UserVerificationViewModel(ChatUser user, Func<CancellationToken, Task<EmojiVerification>> startVerification, Action close)
    {
        User = user;
        _startVerification = startVerification;
        _close = close;
        Page = UserVerificationPage.Intro;
    }

    /// <summary>Opens the dialog straight into the waiting step for an accepted incoming request.</summary>
    public UserVerificationViewModel(UserVerificationRequest request, Action close)
    {
        User = ChatUser.From(request.From);
        _startVerification = request.AcceptAsync;
        _close = close;
        _request = request;
        Page = UserVerificationPage.Waiting;
        _ = RunStartAsync();
    }

    public ChatUser User { get; }

    public string Title => $"Verify {User.DisplayName}";

    public string IntroText =>
        $"Make sure you're really talking to {User.DisplayName} by comparing a set of emojis on both of your devices. " +
        "Compare them in person or over another trusted channel.";

    public string WaitingText => _request != null
        ? $"Preparing verification with {User.DisplayName}…"
        : $"Waiting for {User.DisplayName} to accept…";

    public string CompareText =>
        $"Check that {User.DisplayName} sees the same emojis in the same order. Compare them in person or over a trusted channel, not in this chat.";

    public string WaitingAfterConfirmText => $"Waiting for {User.DisplayName}…";

    public string DoneText =>
        $"{User.DisplayName} is now verified. You can trust their identity when sending and receiving messages.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIntro), nameof(IsWaiting), nameof(IsComparingEmojis), nameof(IsDone), nameof(IsFailed))]
    public partial UserVerificationPage Page { get; private set; }

    public bool IsIntro => Page == UserVerificationPage.Intro;

    public bool IsWaiting => Page == UserVerificationPage.Waiting;

    public bool IsComparingEmojis => Page == UserVerificationPage.CompareEmojis;

    public bool IsDone => Page == UserVerificationPage.Done;

    public bool IsFailed => Page == UserVerificationPage.Failed;

    [ObservableProperty]
    public partial IReadOnlyList<VerificationEmoji> Emojis { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMismatchWarning), nameof(IsPlainError))]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMismatchWarning), nameof(IsPlainError))]
    public partial bool IsMismatch { get; private set; }

    public bool IsMismatchWarning => IsFailed && IsMismatch;

    public bool IsPlainError => IsFailed && !IsMismatch;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(EmojisMatchCommand), nameof(EmojisDoNotMatchCommand))]
    public partial bool IsBusy { get; private set; }

    private bool IsIdle() => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task StartAsync() => RunStartAsync();

    private async Task RunStartAsync()
    {
        Page = UserVerificationPage.Waiting;
        try
        {
            _verification = await _startVerification(_lifetime.Token);
            if (_closed)
            {
                await StopAsync();
                return;
            }
            var emojis = await _verification.GetEmojisAsync(_lifetime.Token);
            if (_closed)
                return;
            Emojis = emojis;
            Page = UserVerificationPage.CompareEmojis;
        }
        catch (Exception ex)
        {
            await FailAsync(ex);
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
            await verification.ConfirmAsync(_lifetime.Token);
            await StopAsync();
            if (!_closed)
                Page = UserVerificationPage.Done;
        }
        catch (Exception ex)
        {
            await FailAsync(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Cancels the comparison; the other user hears that the emojis didn't match.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task EmojisDoNotMatchAsync()
    {
        Close();
        await StopAsync();
    }

    /// <summary>Esc, Cancel, and Close: closes the dialog and cancels any active verification.</summary>
    [RelayCommand]
    public async Task DismissAsync()
    {
        Close();
        await StopAsync();
    }

    private async Task FailAsync(Exception ex)
    {
        await StopAsync();
        if (_closed)
            return;
        IsMismatch = ex is VerificationCancelledException { Code: "m.mismatched_sas" };
        ErrorText = ex is InvalidOperationException && _request?.Expired.IsCancellationRequested == true
            ? "The verification request expired." : VerificationError.Describe(ex, isUser: true);
        Page = UserVerificationPage.Failed;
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
        _lifetime.Cancel();
        _lifetime.Dispose();
        _close();
    }
}
