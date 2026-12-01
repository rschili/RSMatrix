using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Matrix;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The sign-in screen. It goes away once a session is connected.</summary>
public sealed partial class LoginViewModel : ObservableObject
{
    private readonly LocalData _localData;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Action<IChatSession> _onConnected;
    private readonly Action _onSettingsRequested;
    private readonly Action _onAboutRequested;

    public LoginViewModel(LocalData localData, ILoggerFactory loggerFactory, Action<IChatSession> onConnected, Action onSettingsRequested,
        Action onAboutRequested)
    {
        _localData = localData;
        _loggerFactory = loggerFactory;
        _onConnected = onConnected;
        _onSettingsRequested = onSettingsRequested;
        _onAboutRequested = onAboutRequested;
        var settings = localData.LoadSettings();
        UserId = settings.LastUserId ?? "";
        Homeserver = settings.LastHomeserver ?? "";
        DeviceName = DefaultDeviceName;
    }

    public string DefaultDeviceName { get; } = Matrix.DefaultDeviceName.Get();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    public partial string UserId { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    public partial string Password { get; set; } = "";

    /// <summary>Optional. Without it, the homeserver is looked up from the user ID's domain.</summary>
    [ObservableProperty]
    public partial string Homeserver { get; set; }

    /// <summary>Where the account's recovery key is kept, instead of the account's data directory. Only settable from the command line for now.</summary>
    public string? RecoveryKeyFile { get; set; }

    /// <summary>The name other apps show for this login. Empty means <see cref="DefaultDeviceName"/>.</summary>
    [ObservableProperty]
    public partial string DeviceName { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    /// <summary>True while signing in or resuming the stored session.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    public partial bool IsConnecting { get; private set; }

    private bool CanSignIn() => !string.IsNullOrWhiteSpace(UserId) && !string.IsNullOrEmpty(Password) && !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanSignIn), IncludeCancelCommand = true)]
    private async Task SignInAsync(CancellationToken cancellationToken)
    {
        ErrorMessage = null;
        var userId = NormalizeUserId(UserId);
        if (!userId.StartsWith('@') || !userId.Contains(':'))
        {
            ErrorMessage = "Enter the full user ID, like @alice:example.org.";
            return;
        }
        UserId = userId;

        Uri? homeserver = null;
        if (!string.IsNullOrWhiteSpace(Homeserver) &&
            (!Uri.TryCreate(Homeserver.Trim(), UriKind.Absolute, out homeserver) || homeserver.Scheme is not ("http" or "https")))
        {
            ErrorMessage = "The homeserver must be a URL like https://matrix.example.org.";
            return;
        }

        var settings = _localData.LoadSettings();
        settings.LastUserId = userId;
        settings.LastHomeserver = homeserver?.ToString();
        _localData.SaveSettings(settings);
        var loginName = DeviceName.Trim() is { Length: > 0 } name ? name : DefaultDeviceName;
        await ConnectAsync(new MatrixLogin(userId, Password, homeserver, RecoveryKeyFile, loginName), cancellationToken);
    }

    /// <summary>
    /// Whether the user in the form has a stored session that <see cref="ResumeCommand"/> can continue without the
    /// password. Shows the error when the store can't be read.
    /// </summary>
    public bool HasStoredSession()
    {
        try
        {
            var userId = NormalizeUserId(UserId);
            return userId.Length > 0 && MatrixClient.GetStoredSession(_localData.StoreDirectory, userId) != null;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return false;
        }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private Task ResumeAsync(CancellationToken cancellationToken)
        => ConnectAsync(new MatrixLogin(NormalizeUserId(UserId), null, null, RecoveryKeyFile), cancellationToken);

    /// <summary>Trims the input and adds the "@" if only that is missing, as in "alice:example.org".</summary>
    internal static string NormalizeUserId(string input)
    {
        var userId = input.Trim();
        return userId.Contains(':') && !userId.StartsWith('@') ? "@" + userId : userId;
    }

    private async Task ConnectAsync(MatrixLogin login, CancellationToken cancellationToken)
    {
        IsConnecting = true;
        try
        {
            var session = await MatrixChatSession.ConnectAsync(login, _localData, _loggerFactory, cancellationToken);
            // The server may spell the user ID differently, and the stored session is kept under its spelling.
            var settings = _localData.LoadSettings();
            settings.LastUserId = session.CurrentUser.UserId;
            _localData.SaveSettings(settings);
            Password = "";
            _onConnected(session);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (PasswordRequiredException)
        {
            ErrorMessage = "The server ended the session. Enter the password to continue.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsConnecting = false;
        }
    }

    [RelayCommand]
    private void OpenSettings() => _onSettingsRequested();

    [RelayCommand]
    private void OpenAbout() => _onAboutRequested();

    /// <summary>Stops a running sign-in or resume.</summary>
    [RelayCommand]
    private void Cancel()
    {
        if (SignInCommand.IsRunning)
            SignInCommand.Cancel();
        if (ResumeCommand.IsRunning)
            ResumeCommand.Cancel();
    }

    /// <summary>Shows why the previous session ended.</summary>
    public void ShowError(string message) => ErrorMessage = message;
}
