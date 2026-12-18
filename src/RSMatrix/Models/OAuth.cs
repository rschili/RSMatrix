using Microsoft.Extensions.Logging;
using RSMatrix.Http;

namespace RSMatrix.Models;

/// <summary>A policy document (such as Terms of Service or a Privacy Policy) the server requires accepting during legacy registration.</summary>
/// <param name="Name">Human-readable document name in the best available language.</param>
/// <param name="Url">Web URL where the user can read the policy document.</param>
/// <param name="Version">Policy version identifier reported by the server.</param>
public sealed record RegistrationPolicy(string Name, Uri Url, string Version);

/// <summary>Legacy <c>/register</c> account creation requirements advertised by a password homeserver.</summary>
/// <param name="RequiresToken">True when registering requires a pre-shared registration token (<c>m.login.registration_token</c>).</param>
/// <param name="Policies">Policy documents the user must accept (<c>m.login.terms</c>), or empty if none are required.</param>
public sealed record LegacyRegistrationOptions(
    bool RequiresToken,
    IReadOnlyList<RegistrationPolicy> Policies);

/// <summary>Authentication capabilities advertised by a Matrix homeserver.</summary>
/// <param name="Homeserver">The resolved base URL of the homeserver.</param>
/// <param name="SupportsBrowserLogin">True when the server supports the OAuth 2.0 Authorization Code flow with PKCE.</param>
/// <param name="SupportsAccountCreation">True when the server supports creating new accounts via OAuth 2.0 (<c>prompt=create</c>).</param>
/// <param name="SupportsDeviceLogin">True when the server supports the OAuth 2.0 Device Authorization Grant (RFC 8628) for headless clients and bots.</param>
/// <param name="SupportsPasswordLogin">True when the server supports legacy <c>m.login.password</c> login.</param>
/// <param name="AccountManagementUri">Optional web URL where users manage their account on OAuth 2.0 servers.</param>
/// <param name="LegacyRegistration">Legacy <c>/register</c> options on password servers when a supported registration flow is available, or null.</param>
public sealed record ServerAuthOptions(
    Uri Homeserver,
    bool SupportsBrowserLogin,
    bool SupportsAccountCreation,
    bool SupportsDeviceLogin,
    bool SupportsPasswordLogin,
    Uri? AccountManagementUri,
    LegacyRegistrationOptions? LegacyRegistration = null);

/// <summary>Account management actions that an OAuth 2.0 homeserver may support via deep links.</summary>
public enum AccountManagementAction
{
    /// <summary>View or edit the user's profile and account settings.</summary>
    Profile,
    /// <summary>List the user's active devices.</summary>
    DevicesList,
    /// <summary>View details of a specific device (requires <c>deviceId</c>).</summary>
    DeviceView,
    /// <summary>Delete or sign out a specific device (requires <c>deviceId</c>).</summary>
    DeviceDelete,
    /// <summary>Deactivate the user's account.</summary>
    AccountDeactivate,
    /// <summary>Reset the user's cross-signing identity.</summary>
    CrossSigningReset,
}

/// <summary>
/// Tracks an in-progress encryption key reset started by <see cref="MatrixClient.StartEncryptionResetAsync"/>.
/// When <see cref="ApprovalUrl"/> is non-null, open it in the user's browser so they can approve the reset while
/// <see cref="CompleteAsync"/> polls for completion. Dispose when finished or cancelled.
/// </summary>
public sealed class EncryptionReset : IDisposable
{
    private readonly Func<CancellationToken, Task<string>> _complete;
    private int _completedOrDisposed;

    internal EncryptionReset(Uri? approvalUrl, Func<CancellationToken, Task<string>> complete)
    {
        ApprovalUrl = approvalUrl;
        _complete = complete;
    }

    /// <summary>
    /// The OAuth account management URL where the user approves replacing the account's encryption keys,
    /// or null if the server already accepted the new keys without interactive approval.
    /// </summary>
    public Uri? ApprovalUrl { get; }

    /// <summary>
    /// Waits for the user to approve the reset (when <see cref="ApprovalUrl"/> is set), stores the new keys and
    /// verifies this device, and returns the new recovery key.
    /// </summary>
    public Task<string> CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _completedOrDisposed, 1) != 0)
            throw new ObjectDisposedException(nameof(EncryptionReset));
        return _complete(cancellationToken);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _completedOrDisposed, 1);
    }
}

/// <summary>Public client metadata registered dynamically with a Matrix OAuth 2.0 authorization server.</summary>
/// <param name="ClientName">Human-readable application name shown to the user during authorization.</param>
/// <param name="ClientUri">Public <c>https://</c> web page identifying this client (for example, the project homepage).</param>
/// <param name="LogoUri">Optional <c>https://</c> URL to the client's logo.</param>
/// <param name="TermsOfServiceUri">Optional <c>https://</c> URL to the client's terms of service.</param>
/// <param name="PolicyUri">Optional <c>https://</c> URL to the client's privacy policy.</param>
public sealed record OAuthClientInfo(
    string ClientName,
    Uri ClientUri,
    Uri? LogoUri = null,
    Uri? TermsOfServiceUri = null,
    Uri? PolicyUri = null);

/// <summary>
/// Tracks an in-progress OAuth 2.0 browser login or account creation started by <see cref="MatrixClient.StartBrowserLoginAsync"/>.
/// Open <see cref="Url"/> in the user's browser and pass the redirected callback URI to <see cref="CompleteAsync"/>.
/// Dispose when finished or cancelled.
/// </summary>
public sealed class BrowserLogin : IDisposable
{
    private readonly HttpClientParameters _http;
    private readonly CancellationTokenSource _lifetime;
    private readonly OAuthServerMetadata _metadata;
    private readonly string _clientId;
    private readonly Uri _redirectUri;
    private readonly string _deviceId;
    private readonly string _state;
    private readonly string _responseMode;
    private readonly string _codeVerifier;
    private int _completedOrDisposed;

    internal BrowserLogin(HttpClientParameters http, CancellationTokenSource lifetime, Uri url,
        OAuthServerMetadata metadata, string clientId, Uri redirectUri, string deviceId,
        string state, string responseMode, string codeVerifier)
    {
        _http = http;
        _lifetime = lifetime;
        Url = url;
        _metadata = metadata;
        _clientId = clientId;
        _redirectUri = redirectUri;
        _deviceId = deviceId;
        _state = state;
        _responseMode = responseMode;
        _codeVerifier = codeVerifier;
    }

    /// <summary>The authorization URL to open in the user's web browser.</summary>
    public Uri Url { get; }

    /// <summary>
    /// Completes the login with the redirected callback URI received from the browser, starts syncing, and returns the
    /// connected <see cref="MatrixClient"/>.
    /// </summary>
    public async Task<MatrixClient> CompleteAsync(Uri callbackUri, string? storeDirectory = null,
        string? deviceDisplayName = null, string? recoveryKey = null, OptionalUpdates optionalUpdates = OptionalUpdates.All,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callbackUri);
        if (Interlocked.Exchange(ref _completedOrDisposed, 1) != 0)
            throw new ObjectDisposedException(nameof(BrowserLogin));

        try
        {
            var code = OAuthHelper.ParseAuthorizationCallback(callbackUri, _state, _responseMode);
            using var cancelRegistration = cancellationToken.Register(
                static state => ((CancellationTokenSource)state!).Cancel(), _lifetime);
            var token = await OAuthHelper.ExchangeAuthorizationCodeAsync(
                _http, _metadata.TokenEndpoint!, _clientId, _redirectUri, code, _codeVerifier, _lifetime.Token)
                .ConfigureAwait(false);
            return await SessionLogin.CompleteOAuthLoginAsync(
                _http, _lifetime, _metadata.ToSessionInfo(_clientId), token.AccessToken!, token.RefreshToken,
                _deviceId, deviceDisplayName, storeDirectory, recoveryKey, optionalUpdates)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException and not ArgumentException)
                _http.Logger.LogError(ex, "Completing OAuth browser login failed.");
            _http.IsDisposed = true;
            _http.HttpClient.Dispose();
            _lifetime.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _completedOrDisposed, 1) != 0)
            return;
        _http.IsDisposed = true;
        _http.HttpClient.Dispose();
        _lifetime.Dispose();
    }
}

/// <summary>
/// Tracks an in-progress OAuth 2.0 Device Authorization Grant (RFC 8628) started by <see cref="MatrixClient.StartDeviceLoginAsync"/>.
/// Present <see cref="VerificationUri"/> and <see cref="UserCode"/> to the user, then await <see cref="CompleteAsync"/>
/// while the SDK polls the authorization server until the user approves. Dispose when finished or cancelled.
/// </summary>
public sealed class DeviceLogin : IDisposable
{
    private readonly HttpClientParameters _http;
    private readonly CancellationTokenSource _lifetime;
    private readonly OAuthServerMetadata _metadata;
    private readonly string _clientId;
    private readonly string _deviceId;
    private readonly string _deviceCode;
    private readonly TimeSpan _interval;
    private int _completedOrDisposed;

    internal DeviceLogin(HttpClientParameters http, CancellationTokenSource lifetime,
        OAuthServerMetadata metadata, string clientId, string deviceId, string deviceCode,
        string userCode, Uri verificationUri, Uri? verificationUriComplete, DateTimeOffset expiresAt, TimeSpan interval)
    {
        _http = http;
        _lifetime = lifetime;
        _metadata = metadata;
        _clientId = clientId;
        _deviceId = deviceId;
        _deviceCode = deviceCode;
        UserCode = userCode;
        VerificationUri = verificationUri;
        VerificationUriComplete = verificationUriComplete;
        ExpiresAt = expiresAt;
        _interval = interval;
    }

    /// <summary>The URL the user opens in a browser on any device to approve this login.</summary>
    public Uri VerificationUri { get; }

    /// <summary>Optional URL with <see cref="UserCode"/> pre-filled, when provided by the server.</summary>
    public Uri? VerificationUriComplete { get; }

    /// <summary>The short code the user enters at <see cref="VerificationUri"/>.</summary>
    public string UserCode { get; }

    /// <summary>When this device authorization request expires.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>
    /// Polls the authorization server until the user approves, starts syncing, and returns the connected <see cref="MatrixClient"/>.
    /// </summary>
    public async Task<MatrixClient> CompleteAsync(string? storeDirectory = null,
        string? deviceDisplayName = null, string? recoveryKey = null, OptionalUpdates optionalUpdates = OptionalUpdates.All,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _completedOrDisposed, 1) != 0)
            throw new ObjectDisposedException(nameof(DeviceLogin));

        try
        {
            using var cancelRegistration = cancellationToken.Register(
                static state => ((CancellationTokenSource)state!).Cancel(), _lifetime);
            var token = await OAuthHelper.PollDeviceTokenAsync(
                _http, _metadata.TokenEndpoint!, _clientId, _deviceCode, _interval, ExpiresAt, _lifetime.Token)
                .ConfigureAwait(false);
            return await SessionLogin.CompleteOAuthLoginAsync(
                _http, _lifetime, _metadata.ToSessionInfo(_clientId), token.AccessToken!, token.RefreshToken,
                _deviceId, deviceDisplayName, storeDirectory, recoveryKey, optionalUpdates)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException and not ArgumentException)
                _http.Logger.LogError(ex, "Completing OAuth device login failed.");
            _http.IsDisposed = true;
            _http.HttpClient.Dispose();
            _lifetime.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _completedOrDisposed, 1) != 0)
            return;
        _http.IsDisposed = true;
        _http.HttpClient.Dispose();
        _lifetime.Dispose();
    }
}
