using Microsoft.Extensions.Logging;
using RSMatrix.Crypto;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix;

/// <summary>
/// Gets a working session before the client starts: finds the homeserver, logs in with the password, or checks a stored
/// session, and keeps the session file up to date.
/// </summary>
internal static class SessionLogin
{
    /// <summary>Logs in with the password, replacing a session the store held for the user, and starts the client.</summary>
    internal static async Task<MatrixClient> LoginAsync(HttpClientParameters http, CancellationTokenSource lifetime,
        string userId, string password, string? deviceId, string? deviceDisplayName, string? storeDirectory, Uri? homeserver,
        string? recoveryKey, OptionalUpdates optionalUpdates)
    {
        var requestedUserId = ParseUserId(userId);
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (deviceId != null && string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device ID cannot be empty.", nameof(deviceId));
        if (deviceId == null && storeDirectory == null)
            throw new ArgumentException("Without a store directory, the device ID is required. Otherwise every start creates another device on the account.", nameof(deviceId));
        if (homeserver != null && (!homeserver.IsAbsoluteUri || (homeserver.Scheme != Uri.UriSchemeHttps && homeserver.Scheme != Uri.UriSchemeHttp)))
            throw new ArgumentException("The homeserver must be an absolute http or https URL, like https://matrix.example.org.", nameof(homeserver));

        // Fail on a busy store before creating a session on the server.
        var store = storeDirectory != null ? SessionStore.Open(storeDirectory, requestedUserId.Full) : null;
        try
        {
            // Without a session that worked before, a failure here is more likely a wrong configuration
            // than an outage, so it is reported right away instead of retried.
            http.BaseUri = homeserver != null ? ToBaseUri(homeserver) : await DiscoverHomeserverAsync(http, requestedUserId).ConfigureAwait(false);
            var previous = store?.Session;
            var loggedOutPrevious = false;
            // Logged out first only when reusing the same device ID, so the server creates the device anew instead of taking over its keys.
            if (previous != null && deviceId == previous.DeviceId)
            {
                await TryLogOutStoredAsync(http, previous).ConfigureAwait(false);
                loggedOutPrevious = true;
            }

            var login = await PasswordLoginAsync(http, requestedUserId, password, deviceId, deviceDisplayName ?? "RSMatrix", retry: false).ConfigureAwait(false);
            if (!UserId.TryParse(login.UserId, out var confirmedUserId) || confirmedUserId == null)
                throw new InvalidOperationException($"The server confirmed the login with an invalid user ID: {login.UserId}");

            // The server may spell the user ID differently than it was given, for example with other letter cases.
            if (store != null && confirmedUserId.Full != store.UserId)
            {
                store.Dispose();
                store = null;
                try
                {
                    store = SessionStore.Open(storeDirectory!, confirmedUserId.Full);
                }
                catch
                {
                    await TryLogOutAsync(http with { TokenRefresher = null }, login.DeviceId).ConfigureAwait(false);
                    throw;
                }
                previous = store.Session;
                loggedOutPrevious = false;
            }

            if (previous != null && !loggedOutPrevious && previous.DeviceId != login.DeviceId)
                await TryLogOutStoredAsync(http, previous).ConfigureAwait(false);

            EncryptionStore? encryptionStore = null;
            if (store != null)
            {
                encryptionStore = EncryptionStore.Create(store.Directory, confirmedUserId.Full, login.DeviceId);
                store.Save(CreateSessionData(http, confirmedUserId, login.DeviceId, syncToken: null, presence: null));
                AttachTokenPersistence(http, store);
            }
            return await MatrixClient.CreateClientAsync(http, lifetime, confirmedUserId, login.DeviceId, password, recoveryKey, store,
                encryptionStore, syncToken: null, optionalUpdates).ConfigureAwait(false);
        }
        catch
        {
            store?.Dispose();
            throw;
        }
    }

    /// <summary>Registers a new account on a legacy password homeserver, stores the session, and starts the client.</summary>
    internal static async Task<MatrixClient> RegisterAsync(HttpClientParameters http, CancellationTokenSource lifetime,
        string server, string username, string password, string? registrationToken, bool acceptTerms,
        string? deviceId, string? deviceDisplayName, string? storeDirectory, OptionalUpdates optionalUpdates)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrEmpty(password);
        var trimmedUsername = username.Trim();
        if (trimmedUsername.StartsWith('@') || trimmedUsername.Contains(':'))
            throw new ArgumentException("Enter only the username, without '@' or the server name.", nameof(username));
        if (deviceId != null && string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device ID cannot be empty.", nameof(deviceId));

        http.BaseUri = await ResolveHomeserverAsync(http, server, http.CancellationToken).ConfigureAwait(false);
        var effectiveDisplayName = string.IsNullOrWhiteSpace(deviceDisplayName) ? "RSMatrix" : deviceDisplayName.Trim();
        var registered = await RegistrationHelper.RegisterAsync(
            http, trimmedUsername, password, registrationToken, acceptTerms, deviceId, effectiveDisplayName, http.CancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrEmpty(registered.AccessToken) || string.IsNullOrEmpty(registered.DeviceId))
            throw new InvalidOperationException("The server registered the account without returning a session.");
        if (!UserId.TryParse(registered.UserId, out var confirmedUserId) || confirmedUserId == null)
            throw new InvalidOperationException($"The server registered the account with an invalid user ID: {registered.UserId}");

        http.BearerToken = registered.AccessToken;
        if (!string.IsNullOrEmpty(registered.RefreshToken))
            http.TokenRefresher = new TokenRefresher(registered.RefreshToken);
        await UseLoginWellKnownAsync(http, registered.WellKnown).ConfigureAwait(false);

        SessionStore? store = null;
        if (storeDirectory != null)
        {
            try
            {
                store = SessionStore.Open(storeDirectory, confirmedUserId.Full);
            }
            catch
            {
                await TryLogOutAsync(http with { TokenRefresher = null }, registered.DeviceId).ConfigureAwait(false);
                throw;
            }
        }
        try
        {
            var previous = store?.Session;
            if (previous != null && previous.DeviceId != registered.DeviceId)
                await TryLogOutStoredAsync(http, previous).ConfigureAwait(false);

            EncryptionStore? encryptionStore = null;
            if (store != null)
            {
                encryptionStore = EncryptionStore.Create(store.Directory, confirmedUserId.Full, registered.DeviceId);
                store.Save(CreateSessionData(http, confirmedUserId, registered.DeviceId, syncToken: null, presence: null));
                AttachTokenPersistence(http, store);
            }
            http.Logger.LogInformation("Registered account {UserId} with device {DeviceId}", confirmedUserId.Full, registered.DeviceId);
            return await MatrixClient.CreateClientAsync(http, lifetime, confirmedUserId, registered.DeviceId, password,
                recoveryKey: null, store, encryptionStore, syncToken: null, optionalUpdates).ConfigureAwait(false);
        }
        catch
        {
            store?.Dispose();
            throw;
        }
    }

    /// <summary>Starts an OAuth 2.0 Authorization Code + PKCE browser login or account creation flow.</summary>
    internal static async Task<BrowserLogin> StartBrowserLoginAsync(HttpClientParameters http, CancellationTokenSource lifetime,
        string server, Uri redirectUri, OAuthClientInfo clientInfo, bool register, string? loginHint, CancellationToken cancellationToken)
    {
        OAuthHelper.ValidateClientInfo(clientInfo);
        var (registrationRedirectUri, applicationType, responseMode) = OAuthHelper.ClassifyRedirectUri(redirectUri);

        http.BaseUri = await ResolveHomeserverAsync(http, server, cancellationToken).ConfigureAwait(false);
        var metadata = await OAuthHelper.FetchServerMetadataAsync(http, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The homeserver at {http.BaseUri} does not support OAuth 2.0 login.");
        if (!metadata.SupportsBrowserLogin)
            throw new InvalidOperationException($"The homeserver at {http.BaseUri} does not advertise full OAuth 2.0 browser login support.");
        if (register && !metadata.SupportsBrowserAccountCreation)
            throw new InvalidOperationException($"The homeserver at {http.BaseUri} does not support account creation via OAuth 2.0.");

        var clientId = await OAuthHelper.RegisterClientAsync(
            http, metadata.RegistrationEndpoint!, clientInfo, applicationType,
            grantTypes: ["authorization_code", "refresh_token"],
            responseTypes: ["code"],
            redirectUris: [registrationRedirectUri],
            cancellationToken).ConfigureAwait(false);

        var deviceId = OAuthHelper.GenerateDeviceId();
        var state = OAuthHelper.GenerateState();
        var codeVerifier = OAuthHelper.GeneratePkceVerifier();
        var codeChallenge = OAuthHelper.ComputePkceChallenge(codeVerifier);
        var url = OAuthHelper.BuildAuthorizationUrl(
            metadata.AuthorizationEndpoint!, clientId, redirectUri, deviceId, state, responseMode, codeChallenge, register, loginHint);

        return new BrowserLogin(http, lifetime, url, metadata, clientId, redirectUri, deviceId, state, responseMode, codeVerifier);
    }

    /// <summary>Starts an OAuth 2.0 Device Authorization Grant (RFC 8628) flow for headless clients and bots.</summary>
    internal static async Task<DeviceLogin> StartDeviceLoginAsync(HttpClientParameters http, CancellationTokenSource lifetime,
        string server, OAuthClientInfo clientInfo, CancellationToken cancellationToken)
    {
        OAuthHelper.ValidateClientInfo(clientInfo);
        http.BaseUri = await ResolveHomeserverAsync(http, server, cancellationToken).ConfigureAwait(false);
        var metadata = await OAuthHelper.FetchServerMetadataAsync(http, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The homeserver at {http.BaseUri} does not support OAuth 2.0 login.");
        if (!metadata.SupportsDeviceLogin)
            throw new InvalidOperationException($"The homeserver at {http.BaseUri} does not support OAuth 2.0 device authorization login.");

        var clientId = await OAuthHelper.RegisterClientAsync(
            http, metadata.RegistrationEndpoint!, clientInfo, applicationType: "native",
            grantTypes: [OAuthHelper.DeviceCodeGrantType, "refresh_token"],
            responseTypes: null,
            redirectUris: null,
            cancellationToken).ConfigureAwait(false);

        var deviceId = OAuthHelper.GenerateDeviceId();
        var auth = await OAuthHelper.RequestDeviceAuthorizationAsync(
            http, metadata.DeviceAuthorizationEndpoint!, clientId, deviceId, cancellationToken).ConfigureAwait(false);

        var verificationUri = new Uri(auth.VerificationUri!, UriKind.Absolute);
        var verificationUriComplete = !string.IsNullOrWhiteSpace(auth.VerificationUriComplete)
            ? new Uri(auth.VerificationUriComplete, UriKind.Absolute)
            : null;
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(auth.ExpiresIn > 0 ? auth.ExpiresIn : 600);
        var interval = TimeSpan.FromSeconds(auth.Interval is > 0 ? auth.Interval.Value : 5);

        return new DeviceLogin(http, lifetime, metadata, clientId, deviceId, auth.DeviceCode!, auth.UserCode!,
            verificationUri, verificationUriComplete, expiresAt, interval);
    }

    /// <summary>Finishes an OAuth 2.0 login once tokens have been obtained: confirms identity via /whoami, stores the session, and starts the client.</summary>
    internal static async Task<MatrixClient> CompleteOAuthLoginAsync(HttpClientParameters http, CancellationTokenSource lifetime,
        OAuthSessionInfo oauth, string accessToken, string? refreshToken, string requestedDeviceId, string? deviceDisplayName,
        string? storeDirectory, string? recoveryKey, OptionalUpdates optionalUpdates)
    {
        http.BearerToken = accessToken;
        http.TokenRefresher = new TokenRefresher(refreshToken, oauth)
        {
            OAuthRefreshAsync = OAuthHelper.RefreshTokenAsync,
        };

        var whoAmI = await MatrixRetry.ExecuteAsync(http, "Confirming OAuth login identity",
            () => MatrixHelper.GetWhoAmIAsync(http)).ConfigureAwait(false);
        if (!UserId.TryParse(whoAmI.UserId, out var confirmedUserId) || confirmedUserId == null)
            throw new InvalidOperationException($"The server confirmed the OAuth login with an invalid user ID: {whoAmI.UserId}");
        var confirmedDeviceId = string.IsNullOrWhiteSpace(whoAmI.DeviceId) ? requestedDeviceId : whoAmI.DeviceId;

        var effectiveDisplayName = string.IsNullOrWhiteSpace(deviceDisplayName) ? "RSMatrix" : deviceDisplayName.Trim();
        try
        {
            await MatrixHelper.PutDeviceDisplayNameAsync(http, confirmedDeviceId, effectiveDisplayName, http.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            http.Logger.LogWarning(ex, "Could not set initial display name for OAuth device {DeviceId}.", confirmedDeviceId);
        }

        var store = storeDirectory != null ? SessionStore.Open(storeDirectory, confirmedUserId.Full) : null;
        try
        {
            var previous = store?.Session;
            if (previous != null && previous.DeviceId != confirmedDeviceId)
                await TryLogOutStoredAsync(http, previous).ConfigureAwait(false);

            EncryptionStore? encryptionStore = null;
            if (store != null)
            {
                encryptionStore = EncryptionStore.Create(store.Directory, confirmedUserId.Full, confirmedDeviceId);
                store.Save(CreateSessionData(http, confirmedUserId, confirmedDeviceId, syncToken: null, presence: null));
                AttachTokenPersistence(http, store);
            }
            http.Logger.LogInformation("Logged in via OAuth 2.0 as {UserId} with device {DeviceId}", confirmedUserId.Full, confirmedDeviceId);
            return await MatrixClient.CreateClientAsync(http, lifetime, confirmedUserId, confirmedDeviceId, password: null,
                recoveryKey, store, encryptionStore, syncToken: null, optionalUpdates).ConfigureAwait(false);
        }
        catch
        {
            store?.Dispose();
            throw;
        }
    }

    /// <summary>Checks a stored session with the server, logs in again after a soft logout, and starts the client.</summary>
    internal static async Task<MatrixClient> ResumeAsync(HttpClientParameters http, CancellationTokenSource lifetime,
        StoredSession session, string? password, string? recoveryKey, OptionalUpdates optionalUpdates)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrEmpty(password))
            password = null;
        var userId = session.UserId;
        var store = SessionStore.Open(session.StoreDirectory, userId.Full);
        try
        {
            var stored = store.Session;
            if (stored == null || stored.DeviceId != session.DeviceId)
                throw new InvalidOperationException($"The store no longer holds the session of {session.UserId} with device {session.DeviceId}.");
            var deviceId = stored.DeviceId;
            http.BaseUri = stored.Homeserver;
            http.BearerToken = stored.AccessToken;
            var oauth = ReadOAuthSessionInfo(stored);
            if (oauth != null)
            {
                // Best-effort refresh of OAuth server metadata so endpoint changes or new account management actions take effect.
                try
                {
                    var latest = await OAuthHelper.FetchServerMetadataAsync(http, http.CancellationToken).ConfigureAwait(false);
                    if (latest != null && !string.IsNullOrWhiteSpace(latest.TokenEndpoint))
                        oauth = latest.ToSessionInfo(oauth.ClientId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    http.Logger.LogWarning(ex, "Could not refresh OAuth server metadata; using stored endpoints.");
                }
            }
            http.TokenRefresher = new TokenRefresher(stored.RefreshToken, oauth, CreateTokenSaveCallback(store))
            {
                OAuthRefreshAsync = oauth != null ? OAuthHelper.RefreshTokenAsync : null,
            };
            http.Logger.LogInformation("Resuming the stored session at {Url}", http.BaseUri);
            try
            {
                var whoAmI = await MatrixRetry.ExecuteAsync(http, "Checking the stored session",
                    () => MatrixHelper.GetWhoAmIAsync(http)).ConfigureAwait(false);
                if (whoAmI.UserId != userId.Full || (whoAmI.DeviceId != null && whoAmI.DeviceId != deviceId))
                    throw new InvalidOperationException(
                        $"The stored session belongs to {whoAmI.UserId} with device {whoAmI.DeviceId}, not {userId.Full} with device {deviceId}.");
            }
            catch (MatrixResponseException ex) when (ex.ErrorCode == "M_UNKNOWN_TOKEN")
            {
                http.BearerToken = null;
                ThrowIfSessionEnded(ex, store);
                if (oauth != null)
                {
                    store.Delete();
                    throw new SessionEndedException("The server ended this OAuth session. Sign in again to create a new device.", ex);
                }
                if (password == null)
                    throw new PasswordRequiredException("The server ended the stored session, so logging in again needs the password. Resume with the password.", ex);
                http.Logger.LogWarning("The server ended the stored session but allows logging in again (soft logout). Logging in with the same device.");
                await PasswordLoginAsync(http, userId, password, deviceId, deviceDisplayName: null, retry: true).ConfigureAwait(false);
            }
            store.Save(CreateSessionData(http, userId, deviceId, stored.SyncToken, stored.Presence));
            var encryptionStore = EncryptionStore.Open(store.Directory, userId.Full, deviceId);
            return await MatrixClient.CreateClientAsync(http, lifetime, userId, deviceId, password, recoveryKey, store, encryptionStore,
                stored.SyncToken, optionalUpdates).ConfigureAwait(false);
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    private static MatrixId ParseUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("User ID cannot be null or empty.", nameof(userId));
        if (!UserId.TryParse(userId, out var parsedUserId) || parsedUserId == null)
            throw new ArgumentException("The user id seems invalid, it should look like: '@user:example.org'.", nameof(userId));
        return parsedUserId;
    }

    /// <summary>
    /// Throws <see cref="SessionEndedException"/> if the server deleted the device, after discarding the stored session
    /// and encryption keys, as the spec requires.
    /// </summary>
    internal static void ThrowIfSessionEnded(MatrixResponseException error, SessionStore? store)
    {
        if (error.SoftLogout)
            return;
        store?.Delete();
        throw new SessionEndedException("The server logged out this device and deleted it. Log in again, which creates a new device.", error);
    }

    private static string ToBaseUri(Uri homeserver) => homeserver.AbsoluteUri.TrimEnd('/');

    /// <summary>
    /// Accepts either an explicit http/https homeserver URL or a server domain (like "example.org"), which is resolved
    /// through <c>/.well-known/matrix/client</c>.
    /// </summary>
    internal static Task<string> ResolveHomeserverAsync(HttpClientParameters http, string server,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        var trimmed = server.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var explicitUri) ||
                (explicitUri.Scheme != Uri.UriSchemeHttps && explicitUri.Scheme != Uri.UriSchemeHttp))
                throw new ArgumentException("The homeserver must be an absolute http or https URL, like https://matrix.example.org.", nameof(server));
            return Task.FromResult(ToBaseUri(explicitUri));
        }
        return DiscoverHomeserverAsync(http, trimmed, nameof(server), cancellationToken);
    }

    internal static string? TryGetWellKnownHostUri(string domain)
    {
        if (!Uri.TryCreate($"https://{domain}", UriKind.Absolute, out var serverName))
            return null;
        return new UriBuilder(Uri.UriSchemeHttps, serverName.Host).Uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>
    /// Finds the homeserver through the .well-known file on the user ID's host. Without that file, the host itself is
    /// tried. Either way, the address must answer /versions like a homeserver.
    /// </summary>
    private static Task<string> DiscoverHomeserverAsync(HttpClientParameters http, MatrixId userId)
        => DiscoverHomeserverAsync(http, userId.Domain.ToString(), nameof(userId), CancellationToken.None);

    private static async Task<string> DiscoverHomeserverAsync(HttpClientParameters http, string domain, string paramName,
        CancellationToken cancellationToken)
    {
        var logger = http.Logger;
        var hostUri = TryGetWellKnownHostUri(domain)
            ?? throw new ArgumentException($"The server '{domain}' isn't a valid host name.", paramName);
        logger.LogInformation("Looking up the homeserver of {Host}", hostUri);
        http.BaseUri = hostUri;

        string baseUri;
        try
        {
            var wellKnown = await MatrixHelper.FetchWellKnownUriAsync(http, cancellationToken).ConfigureAwait(false);
            baseUri = wellKnown.HomeServer?.BaseUrl?.TrimEnd('/') ?? "";
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            logger.LogInformation("{Host} has no .well-known file, trying the host itself as homeserver.", hostUri);
            baseUri = hostUri;
        }
        catch (Exception ex) when (ex is MatrixResponseException { IsTransient: false } or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"The .well-known file of {hostUri} is broken, so the homeserver can't be found. Enter its address.", ex);
        }

        if (!Uri.TryCreate(baseUri, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("https" or "http"))
            throw new InvalidOperationException($"The .well-known file of {hostUri} names no valid homeserver address. Enter its address.");
        if (IsDowngrade(hostUri, parsed))
            throw new InvalidOperationException($"The .well-known file of {hostUri} names the unencrypted address {baseUri}. " +
                "If that is intended, enter it as the homeserver address.");

        logger.LogInformation("Checking the homeserver at {BaseUrl}", baseUri);
        http.BaseUri = baseUri;
        try
        {
            var versions = await MatrixHelper.FetchSupportedSpecVersionsAsync(http, cancellationToken).ConfigureAwait(false);
            if (versions.Versions is not { Count: > 0 })
                throw new InvalidOperationException($"{baseUri} lists no Matrix versions.");
        }
        catch (Exception ex) when (ex is MatrixResponseException { IsTransient: false } or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"{baseUri} doesn't answer like a Matrix homeserver. Enter the homeserver's address.", ex);
        }
        return baseUri;
    }

    /// <summary>
    /// Logs in with the password and sets the new access token. Transient failures are only retried
    /// when <paramref name="retry"/> is set, i.e. when this server and these credentials worked before.
    /// </summary>
    internal static async Task<LoginResponse> PasswordLoginAsync(HttpClientParameters http, MatrixId userId, string password,
        string? deviceId, string? deviceDisplayName, bool retry)
    {
        var logger = http.Logger;
        Task<T> SendAsync<T>(string operation, Func<Task<T>> action)
            => retry ? MatrixRetry.ExecuteAsync(http, operation, action) : action();

        var authFlows = await SendAsync("Fetching login flows",
            () => MatrixHelper.FetchSupportedAuthFlowsAsync(http)).ConfigureAwait(false);
        var authFlowsList = authFlows.Flows.Select(f => f.Type).ToList();
        if (!authFlowsList.Contains("m.login.password"))
        {
            logger.LogError("The server does not support password based authentication. Supported types: {Types}", string.Join(", ", authFlowsList));
            throw new InvalidOperationException("The server does not support password based authentication.");
        }

        var loginResponse = await SendAsync("Logging in",
            () => MatrixHelper.PasswordLoginAsync(http, userId.Full, password, deviceId, deviceDisplayName)).ConfigureAwait(false);
        if (string.IsNullOrEmpty(loginResponse.AccessToken) || string.IsNullOrEmpty(loginResponse.DeviceId))
        {
            logger.LogError("Failed to login to server.");
            throw new InvalidOperationException("Failed to login to server.");
        }
        http.BearerToken = loginResponse.AccessToken;
        if (http.TokenRefresher != null)
            http.TokenRefresher.SetRefreshToken(loginResponse.RefreshToken);
        else if (!string.IsNullOrEmpty(loginResponse.RefreshToken))
            http.TokenRefresher = new TokenRefresher(loginResponse.RefreshToken);
        logger.LogInformation("Logged in as {UserId} with device {DeviceId}", loginResponse.UserId, loginResponse.DeviceId);
        await UseLoginWellKnownAsync(http, loginResponse.WellKnown).ConfigureAwait(false);
        return loginResponse;
    }

    /// <summary>
    /// Switches to the homeserver address the login response names, if it differs and answers /versions. Otherwise
    /// the client stays at the address it logged in at.
    /// </summary>
    private static async Task UseLoginWellKnownAsync(HttpClientParameters http, WellKnownUriResponse? wellKnown)
    {
        if (wellKnown?.HomeServer?.BaseUrl is not { } baseUrl)
            return;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("https" or "http"))
        {
            http.Logger.LogWarning("The login response names an invalid homeserver address {BaseUrl}, staying at {Current}.", baseUrl, http.BaseUri);
            return;
        }
        var baseUri = ToBaseUri(parsed);
        if (string.Equals(baseUri, http.BaseUri, StringComparison.OrdinalIgnoreCase))
            return;
        if (IsDowngrade(http.BaseUri, parsed))
        {
            http.Logger.LogWarning("The login response names the unencrypted homeserver address {BaseUrl}. Staying at {Current}.",
                baseUri, http.BaseUri);
            return;
        }
        try
        {
            var versions = await MatrixHelper.FetchSupportedSpecVersionsAsync(http with { BaseUri = baseUri, BearerToken = null }).ConfigureAwait(false);
            if (versions.Versions is not { Count: > 0 })
                throw new InvalidOperationException($"{baseUri} lists no Matrix versions.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            http.Logger.LogWarning(ex, "The login response names the homeserver address {BaseUrl}, which doesn't answer like a homeserver. Staying at {Current}.",
                baseUri, http.BaseUri);
            return;
        }
        http.Logger.LogInformation("The login response moves the homeserver from {Current} to {BaseUrl}.", http.BaseUri, baseUri);
        http.BaseUri = baseUri;
    }

    /// <summary>Whether moving from <paramref name="current"/> to <paramref name="next"/> would drop TLS.</summary>
    private static bool IsDowngrade(string current, Uri next)
        => current.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && next.Scheme == Uri.UriSchemeHttp;

    /// <summary>Logs out a previously stored session (legacy or OAuth) when replacing it with a new login. Failures are only logged.</summary>
    private static async Task TryLogOutStoredAsync(HttpClientParameters http, SessionData previous)
    {
        try
        {
            var previousOAuth = ReadOAuthSessionInfo(previous);
            if (previousOAuth != null && !string.IsNullOrWhiteSpace(previousOAuth.RevocationEndpoint))
            {
                var hasRefresh = !string.IsNullOrWhiteSpace(previous.RefreshToken);
                var token = hasRefresh ? previous.RefreshToken! : previous.AccessToken;
                var hint = hasRefresh ? "refresh_token" : "access_token";
                await OAuthHelper.RevokeTokenAsync(http with { BearerToken = null, TokenRefresher = null },
                    previousOAuth, token, hint, http.CancellationToken).ConfigureAwait(false);
                http.Logger.LogInformation("Revoked OAuth token for previous device {DeviceId}.", previous.DeviceId);
            }
            else
            {
                await TryLogOutAsync(http with { BaseUri = previous.Homeserver, BearerToken = previous.AccessToken, TokenRefresher = null },
                    previous.DeviceId).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!http.CancellationToken.IsCancellationRequested)
        {
            http.Logger.LogWarning(ex, "Could not log out previous device {DeviceId}.", previous.DeviceId);
        }
    }

    /// <summary>Logs out a device we no longer use, so devices don't pile up on the account. Failures are only logged.</summary>
    private static async Task TryLogOutAsync(HttpClientParameters http, string deviceId)
    {
        try
        {
            await MatrixHelper.LogoutAsync(http).ConfigureAwait(false);
            http.Logger.LogInformation("Logged out device {DeviceId}.", deviceId);
        }
        catch (Exception ex) when (!http.CancellationToken.IsCancellationRequested)
        {
            http.Logger.LogWarning(ex, "Could not log out device {DeviceId}.", deviceId);
        }
    }

    internal static void AttachTokenPersistence(HttpClientParameters http, SessionStore store)
    {
        if (http.TokenRefresher != null)
            http.TokenRefresher.SetOnTokensRefreshed(CreateTokenSaveCallback(store));
        else
            http.TokenRefresher = new TokenRefresher(refreshToken: null, onTokensRefreshed: CreateTokenSaveCallback(store));
    }

    internal static Action<string, string?> CreateTokenSaveCallback(SessionStore store) => (accessToken, refreshToken) =>
        store.Update(existing => new SessionData
        {
            UserId = existing.UserId,
            DeviceId = existing.DeviceId,
            Homeserver = existing.Homeserver,
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            SyncToken = existing.SyncToken,
            Presence = existing.Presence,
            AuthMode = existing.AuthMode,
            OAuthClientId = existing.OAuthClientId,
            OAuthTokenEndpoint = existing.OAuthTokenEndpoint,
            OAuthRevocationEndpoint = existing.OAuthRevocationEndpoint,
            OAuthAccountManagementUri = existing.OAuthAccountManagementUri,
            OAuthAccountManagementActions = existing.OAuthAccountManagementActions,
        });

    internal static OAuthSessionInfo? ReadOAuthSessionInfo(SessionData session)
    {
        if (!string.Equals(session.AuthMode, "oauth", StringComparison.Ordinal))
            return null;
        if (string.IsNullOrWhiteSpace(session.OAuthClientId) || string.IsNullOrWhiteSpace(session.OAuthTokenEndpoint))
            throw new InvalidOperationException($"The stored OAuth session of {session.UserId} is missing its client ID or token endpoint.");
        return new OAuthSessionInfo(
            session.OAuthClientId,
            session.OAuthTokenEndpoint,
            session.OAuthRevocationEndpoint,
            session.OAuthAccountManagementUri,
            session.OAuthAccountManagementActions);
    }

    internal static SessionData CreateSessionData(HttpClientParameters http, MatrixId userId, string deviceId, string? syncToken,
        string? presence)
    {
        var refresher = http.TokenRefresher;
        var oauth = refresher?.OAuth;
        return new SessionData
        {
            UserId = userId.Full,
            DeviceId = deviceId,
            Homeserver = http.BaseUri,
            AccessToken = http.BearerToken!,
            RefreshToken = refresher?.RefreshToken,
            SyncToken = syncToken,
            Presence = presence,
            AuthMode = oauth != null ? "oauth" : null,
            OAuthClientId = oauth?.ClientId,
            OAuthTokenEndpoint = oauth?.TokenEndpoint,
            OAuthRevocationEndpoint = oauth?.RevocationEndpoint,
            OAuthAccountManagementUri = oauth?.AccountManagementUri,
            OAuthAccountManagementActions = oauth?.AccountManagementActions,
        };
    }
}
