using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Matrix;
using RSMatrix.Desktop.Storage;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public enum LoginStep
{
    /// <summary>Asks for a Matrix ID or server to sign in.</summary>
    SignIn,

    /// <summary>Asks which server to create a new account on (defaults to matrix.org).</summary>
    CreateAccount,

    /// <summary>OAuth 2.0 server: waiting for the user to finish signing in or creating an account in their browser.</summary>
    BrowserAuth,

    /// <summary>Legacy password server: username/Matrix ID and password sign-in form.</summary>
    Password,

    /// <summary>Legacy password server: create a new account via /register.</summary>
    Register,
}

/// <summary>One policy document the user must accept when creating an account on a legacy server.</summary>
public sealed partial class RegistrationPolicyItem : ObservableObject
{
    private readonly Action<Uri>? _openBrowser;
    private readonly Action _onAcceptedChanged;

    public RegistrationPolicyItem(ServerPolicy policy, Action<Uri>? openBrowser, Action onAcceptedChanged)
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
    public const string DefaultPublicServer = "matrix.org";

    private readonly LocalData _localData;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly Action<MatrixClient, string?> _onConnected;
    private readonly Action _onSettingsRequested;
    private readonly Action _onAboutRequested;
    private readonly Action<string?>? _onForgotPasswordRequested;
    private readonly Action<Uri>? _openBrowser;
    private readonly Func<string, CancellationToken, Task<ServerAuthOptions>> _getAuthOptions;
    private readonly Func<string, bool, string?, string?, string?, Action<Uri>, CancellationToken, Task<MatrixClient>> _connectOAuth;
    private readonly Func<MatrixLogin, CancellationToken, Task<MatrixClient>> _connectLegacy;
    private readonly Func<MatrixRegistration, CancellationToken, Task<MatrixClient>> _registerLegacy;
    private string? _explicitServerUrl;
    private string? _serverDomain;
    private PasswordAccountCreationOptions? _legacyRegistration;

    public LoginViewModel(LocalData localData, ILoggerFactory loggerFactory, Action<MatrixClient, string?> onConnected, Action onSettingsRequested,
        Action onAboutRequested, Action<string?>? onForgotPasswordRequested = null, Action<Uri>? openBrowser = null,
        Func<string, CancellationToken, Task<ServerAuthOptions>>? getAuthOptions = null,
        Func<string, bool, string?, string?, string?, Action<Uri>, CancellationToken, Task<MatrixClient>>? connectOAuth = null,
        Func<MatrixLogin, CancellationToken, Task<MatrixClient>>? connectLegacy = null,
        Func<MatrixRegistration, CancellationToken, Task<MatrixClient>>? registerLegacy = null)
    {
        _localData = localData;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<LoginViewModel>();
        _onConnected = onConnected;
        _onSettingsRequested = onSettingsRequested;
        _onAboutRequested = onAboutRequested;
        _onForgotPasswordRequested = onForgotPasswordRequested;
        _openBrowser = openBrowser;
        _getAuthOptions = getAuthOptions
            ?? ((server, ct) => MatrixClient.GetAuthOptionsAsync(server, _loggerFactory.CreateLogger<MatrixClient>(), ct));
        _connectOAuth = connectOAuth
            ?? ((server, createAccount, loginHint, deviceName, recoveryKeyFile, open, ct) =>
                MatrixSignIn.ConnectOAuthAsync(server, createAccount, loginHint, deviceName, recoveryKeyFile, open,
                    _localData, _loggerFactory, ct));
        _connectLegacy = connectLegacy
            ?? ((login, ct) => MatrixSignIn.ConnectAsync(login, _localData, _loggerFactory, ct));
        _registerLegacy = registerLegacy
            ?? ((registration, ct) => MatrixSignIn.RegisterAsync(registration, _localData, _loggerFactory, ct));

        var settings = localData.LoadSettings();
        UserId = settings.LastUserId ?? "";
        Homeserver = settings.LastHomeserver ?? "";
        Server = PickInitialSignInInput(settings.LastUserId, settings.LastHomeserver);
        CreateAccountServer = DefaultPublicServer;
    }

    public string DefaultDeviceName { get; } = Matrix.DefaultDeviceName.Get();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignInStep), nameof(IsCreateAccountStep), nameof(IsBrowserAuthStep),
        nameof(IsPasswordStep), nameof(IsRegisterStep), nameof(IsServerChosen), nameof(ScreenTitle))]
    public partial LoginStep Step { get; private set; } = LoginStep.SignIn;

    public bool IsSignInStep => Step == LoginStep.SignIn;
    public bool IsCreateAccountStep => Step == LoginStep.CreateAccount;
    public bool IsBrowserAuthStep => Step == LoginStep.BrowserAuth;

    /// <summary>Steps that show the chosen server above the form.</summary>
    public bool IsServerChosen => Step is LoginStep.BrowserAuth or LoginStep.Password or LoginStep.Register;
    public bool IsPasswordStep => Step == LoginStep.Password;
    public bool IsRegisterStep => Step == LoginStep.Register;

    public string ScreenTitle => Step switch
    {
        LoginStep.CreateAccount => "Create account",
        LoginStep.BrowserAuth when IsCreatingAccount => "Create account",
        LoginStep.Register => "Create account",
        _ => "Sign in",
    };

    /// <summary>Matrix ID, server name, or URL entered on the sign-in step.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCommand))]
    public partial string Server { get; set; }

    /// <summary>Server name or URL entered on the create-account step.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCreateAccountCommand))]
    public partial string CreateAccountServer { get; set; }

    /// <summary>The friendly server name shown on follow-up steps (e.g. "matrix.org" or an explicit custom URL).</summary>
    [ObservableProperty]
    public partial string? ResolvedServerDisplay { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScreenTitle), nameof(OAuthWaitingTitle), nameof(OAuthWaitingDescription))]
    public partial bool IsCreatingAccount { get; private set; }

    /// <summary>The page the browser was asked to open, to copy by hand when it didn't open.</summary>
    [ObservableProperty]
    public partial string? BrowserUrl { get; private set; }

    public string OAuthWaitingTitle => IsCreatingAccount
        ? "Finish creating your account in your browser."
        : "Finish signing in in your browser.";

    public string OAuthWaitingDescription => IsCreatingAccount
        ? "You can return here once your browser confirms your new account."
        : "You can return here once your browser confirms the sign-in.";

    public string UserIdLabel => _serverDomain != null ? "Username" : "Matrix ID";
    public string UserIdPlaceholder => _serverDomain != null ? "alice" : "@alice:example.org";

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

    /// <summary>Resolved homeserver URL used for legacy password login and registration.</summary>
    [ObservableProperty]
    public partial string Homeserver { get; set; }

    /// <summary>For development: the recovery key is read from and written to this file. Set from the command line.</summary>
    public string? RecoveryKeyFile { get; set; }

    [ObservableProperty]
    public partial string? ErrorText { get; set; }

    [ObservableProperty]
    public partial string? NoticeMessage { get; set; }

    public bool CanForgotPassword => _onForgotPasswordRequested != null;

    /// <summary>True while checking the server, waiting for browser auth, signing in, creating an account, or resuming.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCommand), nameof(ContinueCreateAccountCommand), nameof(SignInCommand),
        nameof(RegisterCommand), nameof(ShowCreateAccountCommand), nameof(BackToSignInCommand),
        nameof(ShowRegisterCommand), nameof(ShowSignInCommand))]
    public partial bool IsConnecting { get; private set; }

    internal void ShowPasswordStep()
    {
        SetLegacyRegistration(null);
        Step = LoginStep.Password;
        var domain = ExtractDomain(UserId);
        SetServerDomain(domain);
        if (Homeserver.Trim() is { Length: > 0 } hs)
        {
            _explicitServerUrl = hs.TrimEnd('/');
            ResolvedServerDisplay = _explicitServerUrl;
        }
        else
        {
            ResolvedServerDisplay = domain;
        }
    }

    private void SetServerDomain(string? domain)
    {
        _serverDomain = domain;
        OnPropertyChanged(nameof(UserIdLabel));
        OnPropertyChanged(nameof(UserIdPlaceholder));
    }

    private void SetLegacyRegistration(PasswordAccountCreationOptions? options)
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

        if (!TryParseSignInInput(Server, out var parsed, out var parseError))
        {
            ErrorText = parseError;
            return;
        }

        IsConnecting = true;
        try
        {
            var options = await _getAuthOptions(parsed.ServerToCheck, cancellationToken);
            var resolved = options.Homeserver.AbsoluteUri.TrimEnd('/');
            ResolvedServerDisplay = parsed.DisplayServer;
            _explicitServerUrl = parsed.ExplicitServerUrl;

            if (options.SupportsBrowserLogin)
            {
                SetLegacyRegistration(null);
                await RunOAuthAsync(resolved, createAccount: false, parsed.LoginHint, parsed.ExplicitServerUrl,
                    returnStep: LoginStep.SignIn, cancellationToken);
            }
            else if (options.SupportsPasswordLogin)
            {
                var previousHomeserver = Homeserver.TrimEnd('/');
                Homeserver = resolved;
                SetServerDomain(parsed.ServerDomain);
                SetLegacyRegistration(options.PasswordAccountCreation);
                if (parsed.UserId != null)
                    UserId = parsed.UserId;
                else if (parsed.ServerDomain != null)
                {
                    if (!string.Equals(ExtractDomain(UserId), parsed.ServerDomain, StringComparison.OrdinalIgnoreCase))
                        UserId = "";
                }
                else if (!string.Equals(previousHomeserver, parsed.ExplicitServerUrl, StringComparison.OrdinalIgnoreCase))
                {
                    UserId = "";
                }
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
            Step = LoginStep.SignIn;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sign-in failed at {Step}.", Step);
            Step = LoginStep.SignIn;
            ErrorText = ex.Message;
        }
        finally
        {
            IsCreatingAccount = false;
            IsConnecting = false;
        }
    }

    private bool CanShowCreateAccount() => !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanShowCreateAccount))]
    private void ShowCreateAccount()
    {
        ErrorText = null;
        NoticeMessage = null;
        CreateAccountServer = SuggestCreateAccountServer(Server);
        Step = LoginStep.CreateAccount;
    }

    private bool CanBackToSignIn() => !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanBackToSignIn))]
    private void BackToSignIn()
    {
        ErrorText = null;
        NoticeMessage = null;
        Step = LoginStep.SignIn;
    }

    private bool CanContinueCreateAccount() => !string.IsNullOrWhiteSpace(CreateAccountServer) && !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanContinueCreateAccount), IncludeCancelCommand = true)]
    private async Task ContinueCreateAccountAsync(CancellationToken cancellationToken)
    {
        ErrorText = null;
        NoticeMessage = null;

        if (!TryParseCreateAccountServer(CreateAccountServer, out var parsed, out var parseError))
        {
            ErrorText = parseError;
            return;
        }

        IsConnecting = true;
        try
        {
            var options = await _getAuthOptions(parsed.ServerToCheck, cancellationToken);
            var resolved = options.Homeserver.AbsoluteUri.TrimEnd('/');
            ResolvedServerDisplay = parsed.DisplayServer;
            _explicitServerUrl = parsed.ExplicitServerUrl;

            if (options.SupportsBrowserLogin)
            {
                SetLegacyRegistration(null);
                if (!options.SupportsBrowserAccountCreation)
                {
                    ErrorText = "This server doesn't allow creating new accounts.";
                    return;
                }
                await RunOAuthAsync(resolved, createAccount: true, loginHint: null, parsed.ExplicitServerUrl,
                    returnStep: LoginStep.CreateAccount, cancellationToken);
            }
            else if (options.SupportsPasswordLogin)
            {
                Homeserver = resolved;
                SetServerDomain(parsed.ServerDomain);
                if (options.PasswordAccountCreation == null)
                {
                    SetLegacyRegistration(null);
                    ErrorText = "This server doesn't allow creating new accounts.";
                    return;
                }
                SetLegacyRegistration(options.PasswordAccountCreation);
                Password = "";
                ConfirmPassword = "";
                RegistrationToken = "";
                Step = LoginStep.Register;
            }
            else
            {
                SetLegacyRegistration(null);
                ErrorText = "This server doesn't support browser or password sign-in.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Step = LoginStep.CreateAccount;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Account creation failed at {Step}.", Step);
            Step = LoginStep.CreateAccount;
            ErrorText = ex.Message;
        }
        finally
        {
            IsCreatingAccount = false;
            IsConnecting = false;
        }
    }

    private async Task RunOAuthAsync(string resolvedServer, bool createAccount, string? loginHint,
        string? explicitServerUrl, LoginStep returnStep, CancellationToken cancellationToken)
    {
        if (_openBrowser == null)
        {
            Step = returnStep;
            ErrorText = "Browser sign-in isn't available in this environment.";
            return;
        }
        IsCreatingAccount = createAccount;
        var client = await _connectOAuth(resolvedServer, createAccount, loginHint, DefaultDeviceName,
            RecoveryKeyFile, uri =>
            {
                BrowserUrl = uri.AbsoluteUri;
                Step = LoginStep.BrowserAuth;
                _openBrowser(uri);
            }, cancellationToken);
        var settings = _localData.LoadSettings();
        settings.LastUserId = client.CurrentUser.UserId.Full;
        settings.LastHomeserver = explicitServerUrl;
        _localData.SaveSettings(settings);
        _onConnected(client, RecoveryKeyFile);
    }

    [RelayCommand]
    private void ChangeServer()
    {
        Cancel();
        var returnToCreateAccount = Step == LoginStep.Register;
        ErrorText = null;
        NoticeMessage = null;
        UserId = "";
        Password = "";
        ConfirmPassword = "";
        RegisterUsername = "";
        RegistrationToken = "";
        IsCreatingAccount = false;
        SetServerDomain(null);
        SetLegacyRegistration(null);
        Step = returnToCreateAccount ? LoginStep.CreateAccount : LoginStep.SignIn;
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

    private bool CanSignIn() => !string.IsNullOrWhiteSpace(UserId) && !string.IsNullOrEmpty(Password) && !IsConnecting;

    [RelayCommand(CanExecute = nameof(CanSignIn), IncludeCancelCommand = true)]
    private async Task SignInAsync(CancellationToken cancellationToken)
    {
        ErrorText = null;
        NoticeMessage = null;
        var userId = ResolveLoginUserId(UserId, _serverDomain);
        if (!userId.StartsWith('@') || !userId.Contains(':'))
        {
            ErrorText = "Enter your full Matrix ID, like @alice:example.org.";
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

        await ConnectAsync(new MatrixLogin(userId, Password, homeserver, RecoveryKeyFile, DefaultDeviceName),
            saveLastHomeserver: true, cancellationToken);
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
        var server = Homeserver.Trim() is { Length: > 0 } hs ? hs : CreateAccountServer.Trim();
        var token = RequiresRegistrationToken ? RegistrationToken.Trim() : null;
        var acceptTerms = HasRegistrationPolicies;

        IsConnecting = true;
        try
        {
            var client = await _registerLegacy(
                new MatrixRegistration(server, username, Password, token, acceptTerms, DefaultDeviceName),
                cancellationToken);
            var settings = _localData.LoadSettings();
            settings.LastUserId = client.CurrentUser.UserId.Full;
            settings.LastHomeserver = _explicitServerUrl;
            _localData.SaveSettings(settings);
            Password = "";
            ConfirmPassword = "";
            RegistrationToken = "";
            _onConnected(client, RecoveryKeyFile);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Password registration failed.");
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
            _logger.LogWarning(ex, "Could not read the stored session.");
            ErrorText = ex.Message;
            return false;
        }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private Task ResumeAsync(CancellationToken cancellationToken)
        => ConnectAsync(new MatrixLogin(NormalizeUserId(UserId), null, null, RecoveryKeyFile),
            saveLastHomeserver: false, cancellationToken);

    /// <summary>Trims the input and adds the "@" if only that is missing, as in "alice:example.org".</summary>
    internal static string NormalizeUserId(string input)
    {
        var userId = input.Trim();
        return userId.Contains(':') && !userId.StartsWith('@') ? "@" + userId : userId;
    }

    internal static string ResolveLoginUserId(string input, string? serverDomain)
    {
        var trimmed = input.Trim();
        if (trimmed.Contains(':'))
            return NormalizeUserId(trimmed);
        if (!string.IsNullOrWhiteSpace(serverDomain) && !string.IsNullOrWhiteSpace(trimmed) && !trimmed.StartsWith('@'))
            return $"@{trimmed}:{serverDomain}";
        return trimmed;
    }

    internal static string? ExtractDomain(string userId)
    {
        var trimmed = userId.Trim();
        var colon = trimmed.IndexOf(':');
        return colon >= 0 && colon + 1 < trimmed.Length ? trimmed[(colon + 1)..] : null;
    }

    internal static string PickInitialSignInInput(string? lastUserId, string? lastHomeserver)
    {
        var userId = lastUserId?.Trim();
        var homeserver = lastHomeserver?.Trim();
        if (!string.IsNullOrEmpty(homeserver) &&
            (string.IsNullOrEmpty(userId) || NeedsExplicitHomeserverUrl(homeserver)))
        {
            return homeserver;
        }
        if (!string.IsNullOrEmpty(userId))
            return userId;
        return homeserver ?? "";
    }

    private static bool NeedsExplicitHomeserverUrl(string homeserver)
        => Uri.TryCreate(homeserver, UriKind.Absolute, out var uri) &&
           (uri.Scheme == Uri.UriSchemeHttp || !uri.IsDefaultPort);

    internal static string SuggestCreateAccountServer(string signInInput)
    {
        var trimmed = signInInput.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return DefaultPublicServer;
        if (trimmed.Contains("://", StringComparison.Ordinal) || TryParseHostPort(trimmed, out _))
            return trimmed;
        if (trimmed.StartsWith('@') || trimmed.Contains(':'))
            return ExtractDomain(trimmed) is { Length: > 0 } domain ? domain : DefaultPublicServer;
        return trimmed;
    }

    internal sealed record ParsedServerInput(string ServerToCheck, string DisplayServer, string? ExplicitServerUrl,
        string? ServerDomain, string? UserId, string? LoginHint);

    internal static bool TryParseSignInInput(string rawInput, out ParsedServerInput parsed, out string? error)
    {
        parsed = null!;
        error = null;
        var input = rawInput.Trim();
        if (string.IsNullOrEmpty(input))
        {
            error = "Enter your Matrix ID or a server name like matrix.org.";
            return false;
        }

        if (input.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out var explicitUri) ||
                explicitUri.Scheme is not ("http" or "https"))
            {
                error = "Enter a valid http or https server URL.";
                return false;
            }
            var normalizedUrl = explicitUri.AbsoluteUri.TrimEnd('/');
            parsed = new ParsedServerInput(normalizedUrl, normalizedUrl, normalizedUrl, null, null, null);
            return true;
        }

        if (input.Any(char.IsWhiteSpace))
        {
            error = "Enter a Matrix ID like @alice:matrix.org, or a server name like matrix.org.";
            return false;
        }

        if (input.StartsWith('@'))
        {
            var colon = input.IndexOf(':');
            if (colon <= 1 || colon + 1 >= input.Length || input.Contains('/'))
            {
                error = "Enter a Matrix ID like @alice:matrix.org, or a server name like matrix.org.";
                return false;
            }
            var domain = input[(colon + 1)..];
            parsed = new ParsedServerInput(domain, domain, null, domain, input, $"mxid:{input}");
            return true;
        }

        if (TryParseHostPort(input, out var httpsUrl))
        {
            parsed = new ParsedServerInput(httpsUrl, httpsUrl, httpsUrl, null, null, null);
            return true;
        }

        if (input.Contains(':'))
        {
            var colon = input.IndexOf(':');
            if (colon == 0 || colon + 1 >= input.Length || input.Contains('/'))
            {
                error = "Enter a Matrix ID like @alice:matrix.org, or a server name like matrix.org.";
                return false;
            }
            var userId = "@" + input;
            var domain = input[(colon + 1)..];
            parsed = new ParsedServerInput(domain, domain, null, domain, userId, $"mxid:{userId}");
            return true;
        }

        if (input.Contains('/'))
        {
            error = "Enter a server name like matrix.org, or a full URL starting with https://.";
            return false;
        }

        parsed = new ParsedServerInput(input, input, null, input, null, null);
        return true;
    }

    internal static bool TryParseCreateAccountServer(string rawInput, out ParsedServerInput parsed, out string? error)
    {
        parsed = null!;
        error = null;
        var input = rawInput.Trim();
        if (string.IsNullOrEmpty(input))
        {
            error = "Enter a server name like matrix.org.";
            return false;
        }
        if (input.StartsWith('@'))
        {
            error = "Enter a server name like matrix.org, without a username.";
            return false;
        }
        if (input.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out var explicitUri) ||
                explicitUri.Scheme is not ("http" or "https"))
            {
                error = "Enter a valid http or https server URL.";
                return false;
            }
            var normalizedUrl = explicitUri.AbsoluteUri.TrimEnd('/');
            parsed = new ParsedServerInput(normalizedUrl, normalizedUrl, normalizedUrl, null, null, null);
            return true;
        }
        if (input.Any(char.IsWhiteSpace))
        {
            error = "Enter a server name like matrix.org.";
            return false;
        }
        if (TryParseHostPort(input, out var httpsUrl))
        {
            parsed = new ParsedServerInput(httpsUrl, httpsUrl, httpsUrl, null, null, null);
            return true;
        }
        if (input.Contains(':') || input.Contains('/'))
        {
            error = "Enter a server name like matrix.org, or a full URL starting with https://.";
            return false;
        }
        parsed = new ParsedServerInput(input, input, null, input, null, null);
        return true;
    }

    private static bool TryParseHostPort(string input, out string httpsUrl)
    {
        httpsUrl = "";
        if (input.Contains('/') || input.Contains('@'))
            return false;
        var colon = input.IndexOf(':');
        if (colon <= 0 || colon != input.LastIndexOf(':') || colon + 1 >= input.Length)
            return false;
        var portSpan = input.AsSpan(colon + 1);
        foreach (var ch in portSpan)
        {
            if (ch is < '0' or > '9')
                return false;
        }
        if (!ushort.TryParse(portSpan, out var port) || port == 0)
            return false;
        if (!Uri.TryCreate($"https://{input}", UriKind.Absolute, out var uri))
            return false;
        httpsUrl = uri.AbsoluteUri.TrimEnd('/');
        return true;
    }

    private async Task ConnectAsync(MatrixLogin login, bool saveLastHomeserver, CancellationToken cancellationToken)
    {
        IsConnecting = true;
        try
        {
            var client = await _connectLegacy(login, cancellationToken);
            // The server may spell the user ID differently, and the stored session is kept under its spelling.
            var settings = _localData.LoadSettings();
            settings.LastUserId = client.CurrentUser.UserId.Full;
            if (saveLastHomeserver)
                settings.LastHomeserver = _explicitServerUrl;
            _localData.SaveSettings(settings);
            Password = "";
            _onConnected(client, RecoveryKeyFile);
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
            _logger.LogWarning(ex, "Could not sign in or resume the session.");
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

    /// <summary>Stops a running server check, browser auth, sign-in, account creation, or resume.</summary>
    [RelayCommand]
    private void Cancel()
    {
        if (ContinueCommand.IsRunning)
            ContinueCommand.Cancel();
        if (ContinueCreateAccountCommand.IsRunning)
            ContinueCreateAccountCommand.Cancel();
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
