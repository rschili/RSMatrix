using System.Collections.ObjectModel;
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

    /// <summary>Legacy password server: user ID and password sign-in form.</summary>
    Password,

    /// <summary>Legacy password server: create a new account via /register.</summary>
    Register,
}

/// <summary>One policy document the user must accept when creating an account on a legacy server.</summary>
public sealed partial class RegistrationPolicyItem : ObservableObject
{
    private readonly Action<Uri>? _openBrowser;
    private readonly Action _onAcceptedChanged;

    public RegistrationPolicyItem(RegistrationPolicy policy, Action<Uri>? openBrowser, Action onAcceptedChanged)
    {
        Name = policy.Name;
        Url = policy.Url;
        _openBrowser = openBrowser;
        _onAcceptedChanged = onAcceptedChanged;
    }

    public string Name { get; }
    public Uri Url { get; }
    public bool CanOpen => _openBrowser != null;

    [ObservableProperty]
    public partial bool IsAccepted { get; set; }

    partial void OnIsAcceptedChanged(bool value) => _onAcceptedChanged();

    [RelayCommand]
    private void Open() => _openBrowser?.Invoke(Url);
}

/// <summary>The sign-in and account creation screen. It goes away once a session is connected.</summary>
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
    private readonly Func<MatrixRegistration, CancellationToken, Task<IChatSession>> _registerLegacy;
    private string? _oauthServerInput;
    private string? _oauthLoginHint;
    private LegacyRegistrationOptions? _legacyRegistration;

    public LoginViewModel(LocalData localData, ILoggerFactory loggerFactory, Action<IChatSession> onConnected, Action onSettingsRequested,
        Action onAboutRequested, Action<string?>? onForgotPasswordRequested = null, Action<Uri>? openBrowser = null,
        Func<string, CancellationToken, Task<ServerAuthOptions>>? getAuthOptions = null,
        Func<string, bool, string?, string?, string?, Action<Uri>, CancellationToken, Task<IChatSession>>? connectOAuth = null,
        Func<MatrixLogin, CancellationToken, Task<IChatSession>>? connectLegacy = null,
        Func<MatrixRegistration, CancellationToken, Task<IChatSession>>? registerLegacy = null)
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
        _registerLegacy = registerLegacy
            ?? (async (registration, ct) => await MatrixChatSession.RegisterAsync(registration, _localData, _loggerFactory, ct));

        var settings = localData.LoadSettings();
        UserId = settings.LastUserId ?? "";
        Homeserver = settings.LastHomeserver ?? "";
        Server = settings.LastHomeserver ?? ExtractDomain(UserId) ?? "";
        DeviceName = DefaultDeviceName;
    }

    public string DefaultDeviceName { get; } = Matrix.DefaultDeviceName.Get();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsServerStep), nameof(IsOAuthStep), nameof(IsPasswordStep), nameof(IsRegisterStep),
        nameof(ScreenTitle))]
    public partial LoginStep Step { get; private set; } = LoginStep.Server;

    public bool IsServerStep => Step == LoginStep.Server;
    public bool IsOAuthStep => Step == LoginStep.OAuth;
    public bool IsPasswordStep => Step == LoginStep.Password;
    public bool IsRegisterStep => Step == LoginStep.Register;

    public string ScreenTitle => Step switch
    {
        LoginStep.Server => "Connect to Matrix",
        LoginStep.OAuth when IsWaitingForBrowser && IsCreatingAccount => "Create account",
        LoginStep.OAuth when IsWaitingForBrowser => "Sign in",
        LoginStep.OAuth when SupportsAccountCreation => "Sign in or create an account",
        LoginStep.Register => "Create account",
        _ => "Sign in",
    };

    /// <summary>Homeserver domain or URL entered on the first step, e.g. "matrix.org" or "https://matrix.example.org".</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCommand))]
    public partial string Server { get; set; }

    /// <summary>The resolved server address shown on the OAuth, Password, and Register steps.</summary>
    [ObservableProperty]
    public partial string? ResolvedServerDisplay { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScreenTitle))]
    [NotifyCanExecuteChangedFor(nameof(CreateAccountCommand))]
    public partial bool SupportsAccountCreation { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScreenTitle))]
    public partial bool IsWaitingForBrowser { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScreenTitle), nameof(OAuthWaitingTitle), nameof(OAuthWaitingDescription))]
    public partial bool IsCreatingAccount { get; private set; }

    public string OAuthWaitingTitle => IsCreatingAccount
        ? "Finish creating your account in your browser."
        : "Finish signing in in your browser.";

    public string OAuthWaitingDescription => IsCreatingAccount
        ? "You can return here once your browser confirms your new account."
        : "You can return here once your browser confirms the sign-in.";

    public bool CanRegisterLegacy => _legacyRegistration != null;
    public bool RequiresRegistrationToken => _legacyRegistration?.RequiresToken == true;
    public bool HasRegistrationPolicies => RegistrationPolicies.Count > 0;
    public ObservableCollection<RegistrationPolicyItem> RegistrationPolicies { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    public partial string UserId { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand), nameof(RegisterCommand))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RegisterCommand))]
    public partial string ConfirmPassword { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RegisterCommand))]
    public partial string RegisterUsername { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RegisterCommand))]
    public partial string RegistrationToken { get; set; } = "";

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

    /// <summary>True while checking the server, signing in, creating an account, or resuming the stored session.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCommand), nameof(SignInCommand), nameof(SignInWithBrowserCommand),
        nameof(CreateAccountCommand), nameof(RegisterCommand), nameof(ShowRegisterCommand), nameof(ShowSignInCommand))]
    public partial bool IsConnecting { get; private set; }

    internal void ShowPasswordStep()
    {
        SetLegacyRegistration(null);
        Step = LoginStep.Password;
        ResolvedServerDisplay = Homeserver.Trim() is { Length: > 0 } hs ? hs : ExtractDomain(UserId);
    }

    private void SetLegacyRegistration(LegacyRegistrationOptions? options)
    {
        _legacyRegistration = options;
        RegistrationPolicies.Clear();
        if (options != null)
        {
            foreach (var policy in options.Policies)
                RegistrationPolicies.Add(new RegistrationPolicyItem(policy, _openBrowser, () => RegisterCommand.NotifyCanExecuteChanged()));
        }
        OnPropertyChanged(nameof(CanRegisterLegacy));
        OnPropertyChanged(nameof(RequiresRegistrationToken));
        OnPropertyChanged(nameof(HasRegistrationPolicies));
        ShowRegisterCommand.NotifyCanExecuteChanged();
        RegisterCommand.NotifyCanExecuteChanged();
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
            SupportsAccountCreation = options.SupportsBrowserAccountCreation;

            if (options.SupportsBrowserLogin)
            {
                SetLegacyRegistration(null);
                _oauthServerInput = resolved;
                _oauthLoginHint = loginHint;
                Step = LoginStep.OAuth;
            }
            else if (options.SupportsPasswordLogin)
            {
                Homeserver = resolved;
                SetLegacyRegistration(options.LegacyRegistration);
                Step = LoginStep.Password;
            }
            else
            {
                SetLegacyRegistration(null);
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
        UserId = "";
        Password = "";
        ConfirmPassword = "";
        RegisterUsername = "";
        RegistrationToken = "";
        IsCreatingAccount = false;
        SetLegacyRegistration(null);
        Step = LoginStep.Server;
    }

    private bool CanShowRegister() => CanRegisterLegacy && !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanShowRegister))]
    private void ShowRegister()
    {
        ErrorText = null;
        NoticeMessage = null;
        Password = "";
        ConfirmPassword = "";
        RegistrationToken = "";
        foreach (var policy in RegistrationPolicies)
            policy.IsAccepted = false;
        Step = LoginStep.Register;
    }

    private bool CanShowSignIn() => !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanShowSignIn))]
    private void ShowSignIn()
    {
        ErrorText = null;
        NoticeMessage = null;
        Password = "";
        ConfirmPassword = "";
        RegistrationToken = "";
        Step = LoginStep.Password;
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
        IsCreatingAccount = register;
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
            IsCreatingAccount = false;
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

    private bool CanRegister() =>
        CanRegisterLegacy &&
        !IsConnecting &&
        !string.IsNullOrWhiteSpace(RegisterUsername) &&
        !string.IsNullOrEmpty(Password) &&
        !string.IsNullOrEmpty(ConfirmPassword) &&
        (!RequiresRegistrationToken || !string.IsNullOrWhiteSpace(RegistrationToken)) &&
        RegistrationPolicies.All(p => p.IsAccepted);

    [RelayCommand(CanExecute = nameof(CanRegister), IncludeCancelCommand = true)]
    private async Task RegisterAsync(CancellationToken cancellationToken)
    {
        ErrorText = null;
        NoticeMessage = null;

        var username = RegisterUsername.Trim();
        if (username.StartsWith('@') || username.Contains(':'))
        {
            ErrorText = "Enter just a username, without '@' or the server name.";
            return;
        }
        if (!string.Equals(Password, ConfirmPassword, StringComparison.Ordinal))
        {
            ErrorText = "The passwords don't match.";
            return;
        }
        var server = Homeserver.Trim() is { Length: > 0 } hs ? hs : Server.Trim();
        var loginName = DeviceName.Trim() is { Length: > 0 } name ? name : DefaultDeviceName;
        var token = RequiresRegistrationToken ? RegistrationToken.Trim() : null;
        var acceptTerms = HasRegistrationPolicies;

        IsConnecting = true;
        try
        {
            var session = await _registerLegacy(
                new MatrixRegistration(server, username, Password, token, acceptTerms, RecoveryKeyFile, loginName),
                cancellationToken);
            var settings = _localData.LoadSettings();
            settings.LastUserId = session.CurrentUser.UserId;
            settings.LastHomeserver = server;
            _localData.SaveSettings(settings);
            Password = "";
            ConfirmPassword = "";
            RegistrationToken = "";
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
            IsConnecting = false;
        }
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

    /// <summary>Stops a running server check, sign-in, account creation, or resume.</summary>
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
        if (RegisterCommand.IsRunning)
            RegisterCommand.Cancel();
        if (ResumeCommand.IsRunning)
            ResumeCommand.Cancel();
    }

    /// <summary>Shows why the previous session ended.</summary>
    public void ShowError(string message) => ErrorText = message;
}
