using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Matrix;
using RSMatrix.Desktop.Storage;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public enum LoginStep
{
    /// <summary>Asks for the homeserver address to discover whether it uses OAuth 2.0 or password login.</summary>
    Server,

    /// <summary>OAuth 2.0 server: sign in or create an account in the user's browser.</summary>
    OAuth,

    /// <summary>Legacy password server: user ID and password form.</summary>
    Password,
}

/// <summary>The sign-in screen. It goes away once a session is connected.</summary>
public sealed partial class LoginViewModel : ObservableObject
{
    private readonly LocalData _localData;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Action<IChatSession> _onConnected;
    private readonly Action _onSettingsRequested;
    private readonly Action _onAboutRequested;
    private readonly Action<string?>? _onForgotPasswordRequested;
    private readonly Action<Uri>? _openBrowser;
    private readonly Func<string, CancellationToken, Task<ServerAuthOptions>> _getAuthOptions;
    private readonly Func<string, bool, string?, string?, string?, Action<Uri>, CancellationToken, Task<IChatSession>> _connectOAuth;
    private readonly Func<MatrixLogin, CancellationToken, Task<IChatSession>> _connectLegacy;
    private string? _oauthServerInput;
    private string? _oauthLoginHint;

    public LoginViewModel(LocalData localData, ILoggerFactory loggerFactory, Action<IChatSession> onConnected, Action onSettingsRequested,
        Action onAboutRequested, Action<string?>? onForgotPasswordRequested = null, Action<Uri>? openBrowser = null,
        Func<string, CancellationToken, Task<ServerAuthOptions>>? getAuthOptions = null,
        Func<string, bool, string?, string?, string?, Action<Uri>, CancellationToken, Task<IChatSession>>? connectOAuth = null,
        Func<MatrixLogin, CancellationToken, Task<IChatSession>>? connectLegacy = null)
    {
        _localData = localData;
        _loggerFactory = loggerFactory;
        _onConnected = onConnected;
        _onSettingsRequested = onSettingsRequested;
        _onAboutRequested = onAboutRequested;
        _onForgotPasswordRequested = onForgotPasswordRequested;
        _openBrowser = openBrowser;
        _getAuthOptions = getAuthOptions
            ?? ((server, ct) => MatrixChatSession.GetAuthOptionsAsync(server, _loggerFactory, ct));
        _connectOAuth = connectOAuth
            ?? (async (server, register, loginHint, deviceName, recoveryKeyFile, open, ct) =>
                await MatrixChatSession.ConnectOAuthAsync(server, register, loginHint, deviceName, recoveryKeyFile, open,
                    _localData, _loggerFactory, ct));
        _connectLegacy = connectLegacy
            ?? (async (login, ct) => await MatrixChatSession.ConnectAsync(login, _localData, _loggerFactory, ct));

        var settings = localData.LoadSettings();
        UserId = settings.LastUserId ?? "";
        Homeserver = settings.LastHomeserver ?? "";
        Server = settings.LastHomeserver ?? ExtractDomain(UserId) ?? "";
        DeviceName = DefaultDeviceName;
    }

    public string DefaultDeviceName { get; } = Matrix.DefaultDeviceName.Get();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsServerStep), nameof(IsOAuthStep), nameof(IsPasswordStep))]
    public partial LoginStep Step { get; private set; } = LoginStep.Server;

    public bool IsServerStep => Step == LoginStep.Server;
    public bool IsOAuthStep => Step == LoginStep.OAuth;
    public bool IsPasswordStep => Step == LoginStep.Password;

    /// <summary>Homeserver domain or URL entered on the first step, e.g. "matrix.org" or "https://matrix.example.org".</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCommand))]
    public partial string Server { get; set; }

    /// <summary>The resolved server address shown on the OAuth / Password step.</summary>
    [ObservableProperty]
    public partial string? ResolvedServerDisplay { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateAccountCommand))]
    public partial bool SupportsAccountCreation { get; private set; }

    [ObservableProperty]
    public partial bool IsWaitingForBrowser { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    public partial string UserId { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    public partial string Password { get; set; } = "";

    /// <summary>Optional. Without it, the homeserver is looked up from the user ID's domain.</summary>
    [ObservableProperty]
    public partial string Homeserver { get; set; }

    /// <summary>For development: the recovery key is read from and written to this file. Set from the command line.</summary>
    public string? RecoveryKeyFile { get; set; }

    /// <summary>The name other apps show for this login. Empty means <see cref="DefaultDeviceName"/>.</summary>
    [ObservableProperty]
    public partial string DeviceName { get; set; }

    [ObservableProperty]
    public partial string? ErrorText { get; set; }

    [ObservableProperty]
    public partial string? NoticeMessage { get; set; }

    public bool CanForgotPassword => _onForgotPasswordRequested != null;

    /// <summary>True while checking the server, signing in, or resuming the stored session.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCommand), nameof(SignInCommand), nameof(SignInWithBrowserCommand), nameof(CreateAccountCommand))]
    public partial bool IsConnecting { get; private set; }

    internal void ShowPasswordStep()
    {
        Step = LoginStep.Password;
        ResolvedServerDisplay = Homeserver.Trim() is { Length: > 0 } hs ? hs : ExtractDomain(UserId);
    }

    private bool CanContinue() => !string.IsNullOrWhiteSpace(Server) && !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanContinue), IncludeCancelCommand = true)]
    private async Task ContinueAsync(CancellationToken cancellationToken)
    {
        ErrorText = null;
        NoticeMessage = null;
        var input = Server.Trim();
        string serverToCheck;
        string? loginHint = null;

        // If the user typed a full Matrix user ID like @alice:matrix.org, extract its server domain and remember the ID.
        if (input.StartsWith('@') && input.Contains(':'))
        {
            var domain = ExtractDomain(input);
            if (string.IsNullOrWhiteSpace(domain))
            {
                ErrorText = "Enter a homeserver address like matrix.org.";
                return;
            }
            serverToCheck = domain;
            UserId = input;
            loginHint = $"mxid:{input}";
        }
        else
        {
            serverToCheck = input;
        }

        IsConnecting = true;
        try
        {
            var options = await _getAuthOptions(serverToCheck, cancellationToken);
            var resolved = options.Homeserver.AbsoluteUri.TrimEnd('/');
            ResolvedServerDisplay = resolved;
            SupportsAccountCreation = options.SupportsAccountCreation;

            if (options.SupportsBrowserLogin)
            {
                _oauthServerInput = resolved;
                _oauthLoginHint = loginHint;
                Step = LoginStep.OAuth;
            }
            else if (options.SupportsPasswordLogin)
            {
                Homeserver = resolved;
                Step = LoginStep.Password;
            }
            else
            {
                ErrorText = "This server doesn't support browser or password sign-in.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsConnecting = false;
        }
    }

    [RelayCommand]
    private void ChangeServer()
    {
        Cancel();
        ErrorText = null;
        NoticeMessage = null;
        Password = "";
        Step = LoginStep.Server;
    }

    private bool CanBrowserSignIn() => !IsConnecting;
    private bool CanCreateAccount() => SupportsAccountCreation && !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanBrowserSignIn), IncludeCancelCommand = true)]
    private Task SignInWithBrowserAsync(CancellationToken cancellationToken)
        => ConnectOAuthAsync(register: false, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanCreateAccount), IncludeCancelCommand = true)]
    private Task CreateAccountAsync(CancellationToken cancellationToken)
        => ConnectOAuthAsync(register: true, cancellationToken);

    private async Task ConnectOAuthAsync(bool register, CancellationToken cancellationToken)
    {
        if (_openBrowser == null)
        {
            ErrorText = "Browser sign-in isn't available in this environment.";
            return;
        }
        ErrorText = null;
        NoticeMessage = null;
        var server = _oauthServerInput ?? Server.Trim();
        var loginName = DeviceName.Trim() is { Length: > 0 } name ? name : DefaultDeviceName;
        IsConnecting = true;
        try
        {
            var session = await _connectOAuth(server, register, register ? null : _oauthLoginHint, loginName,
                RecoveryKeyFile, uri =>
                {
                    IsWaitingForBrowser = true;
                    _openBrowser(uri);
                }, cancellationToken);
            var settings = _localData.LoadSettings();
            settings.LastUserId = session.CurrentUser.UserId;
            settings.LastHomeserver = server;
            _localData.SaveSettings(settings);
            _onConnected(session);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsWaitingForBrowser = false;
            IsConnecting = false;
        }
    }

    private bool CanSignIn() => !string.IsNullOrWhiteSpace(UserId) && !string.IsNullOrEmpty(Password) && !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanSignIn), IncludeCancelCommand = true)]
    private async Task SignInAsync(CancellationToken cancellationToken)
    {
        ErrorText = null;
        NoticeMessage = null;
        var userId = NormalizeUserId(UserId);
        if (!userId.StartsWith('@') || !userId.Contains(':'))
        {
            ErrorText = "Enter the full user ID, like @alice:example.org.";
            return;
        }
        UserId = userId;

        Uri? homeserver = null;
        if (!string.IsNullOrWhiteSpace(Homeserver) &&
            (!Uri.TryCreate(Homeserver.Trim(), UriKind.Absolute, out homeserver) || homeserver.Scheme is not ("http" or "https")))
        {
            ErrorText = "The homeserver must be a URL like https://matrix.example.org.";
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
            ErrorText = ex.Message;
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

    internal static string? ExtractDomain(string userId)
    {
        var trimmed = userId.Trim();
        var colon = trimmed.IndexOf(':');
        return colon >= 0 && colon + 1 < trimmed.Length ? trimmed[(colon + 1)..] : null;
    }

    private async Task ConnectAsync(MatrixLogin login, CancellationToken cancellationToken)
    {
        IsConnecting = true;
        try
        {
            var session = await _connectLegacy(login, cancellationToken);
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
            ShowPasswordStep();
            ErrorText = "The server ended the session. Enter the password to continue.";
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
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

    [RelayCommand]
    private void OpenForgotPassword()
    {
        string? server = Homeserver.Trim() is { Length: > 0 } hs ? hs : ExtractDomain(NormalizeUserId(UserId));
        _onForgotPasswordRequested?.Invoke(server);
    }

    public void OnPasswordReset()
    {
        Password = "";
        ErrorText = null;
        NoticeMessage = "Your password was reset. Sign in with your new password.";
    }

    /// <summary>Stops a running server check, sign-in, or resume.</summary>
    [RelayCommand]
    private void Cancel()
    {
        if (ContinueCommand.IsRunning)
            ContinueCommand.Cancel();
        if (SignInWithBrowserCommand.IsRunning)
            SignInWithBrowserCommand.Cancel();
        if (CreateAccountCommand.IsRunning)
            CreateAccountCommand.Cancel();
        if (SignInCommand.IsRunning)
            SignInCommand.Cancel();
        if (ResumeCommand.IsRunning)
            ResumeCommand.Cancel();
    }

    /// <summary>Shows why the previous session ended.</summary>
    public void ShowError(string message) => ErrorText = message;
}
