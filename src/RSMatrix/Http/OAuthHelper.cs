using System.Net;
using System.Net.Http.Json;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using RSMatrix.Models;

namespace RSMatrix.Http;

internal sealed class OAuthServerMetadata
{
    [JsonPropertyName("issuer")]
    public string? Issuer { get; set; }

    [JsonPropertyName("authorization_endpoint")]
    public string? AuthorizationEndpoint { get; set; }

    [JsonPropertyName("token_endpoint")]
    public string? TokenEndpoint { get; set; }

    [JsonPropertyName("revocation_endpoint")]
    public string? RevocationEndpoint { get; set; }

    [JsonPropertyName("registration_endpoint")]
    public string? RegistrationEndpoint { get; set; }

    [JsonPropertyName("device_authorization_endpoint")]
    public string? DeviceAuthorizationEndpoint { get; set; }

    [JsonPropertyName("response_types_supported")]
    public List<string>? ResponseTypesSupported { get; set; }

    [JsonPropertyName("grant_types_supported")]
    public List<string>? GrantTypesSupported { get; set; }

    [JsonPropertyName("response_modes_supported")]
    public List<string>? ResponseModesSupported { get; set; }

    [JsonPropertyName("code_challenge_methods_supported")]
    public List<string>? CodeChallengeMethodsSupported { get; set; }

    [JsonPropertyName("prompt_values_supported")]
    public List<string>? PromptValuesSupported { get; set; }

    [JsonPropertyName("account_management_uri")]
    public string? AccountManagementUri { get; set; }

    [JsonPropertyName("account_management_actions_supported")]
    public List<string>? AccountManagementActionsSupported { get; set; }

    public bool SupportsBrowserLogin =>
        !string.IsNullOrWhiteSpace(AuthorizationEndpoint) &&
        !string.IsNullOrWhiteSpace(TokenEndpoint) &&
        !string.IsNullOrWhiteSpace(RegistrationEndpoint) &&
        ResponseTypesSupported?.Contains("code") == true &&
        GrantTypesSupported?.Contains("authorization_code") == true &&
        GrantTypesSupported?.Contains("refresh_token") == true &&
        CodeChallengeMethodsSupported?.Contains("S256") == true;

    public bool SupportsBrowserAccountCreation =>
        SupportsBrowserLogin && PromptValuesSupported?.Contains("create") == true;

    public bool SupportsDeviceLogin =>
        !string.IsNullOrWhiteSpace(DeviceAuthorizationEndpoint) &&
        !string.IsNullOrWhiteSpace(TokenEndpoint) &&
        !string.IsNullOrWhiteSpace(RegistrationEndpoint) &&
        GrantTypesSupported?.Contains(OAuthHelper.DeviceCodeGrantType) == true &&
        GrantTypesSupported?.Contains("refresh_token") == true;

    public OAuthSession ToSession(string clientId, string? refreshToken) => new()
    {
        ClientId = clientId,
        TokenEndpoint = TokenEndpoint!,
        RevocationEndpoint = RevocationEndpoint,
        RefreshToken = refreshToken,
    };
}

internal sealed class OAuthErrorResponse
{
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("error_description")]
    public string? ErrorDescription { get; set; }

    [JsonPropertyName("error_uri")]
    public string? ErrorUri { get; set; }
}

internal sealed class OAuthClientRegistrationResponse
{
    [JsonPropertyName("client_id")]
    public string? ClientId { get; set; }
}

internal sealed class OAuthTokenResponse
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("token_type")]
    public string? TokenType { get; set; }

    [JsonPropertyName("expires_in")]
    public long? ExpiresIn { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("scope")]
    public string? Scope { get; set; }
}

internal sealed class OAuthDeviceAuthorizationResponse
{
    [JsonPropertyName("device_code")]
    public string? DeviceCode { get; set; }

    [JsonPropertyName("user_code")]
    public string? UserCode { get; set; }

    [JsonPropertyName("verification_uri")]
    public string? VerificationUri { get; set; }

    [JsonPropertyName("verification_uri_complete")]
    public string? VerificationUriComplete { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("interval")]
    public int? Interval { get; set; }
}

/// <summary>Protocol-level OAuth 2.0 operations: metadata discovery, dynamic client registration, PKCE, token exchange/refresh/revocation, and RFC 8628 device flow.</summary>
internal static class OAuthHelper
{
    internal const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";
    private const string DeviceIdAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    private const string PkceAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";

    internal static async Task<OAuthServerMetadata?> FetchServerMetadataAsync(HttpClientParameters http, CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await HttpClientHelper.SendAsync<OAuthServerMetadata>(
                http with { BearerToken = null, TokenRefresher = null },
                "/_matrix/client/v1/auth_metadata",
                cancellationToken: cancellationToken,
                isExpectedError: IsUnsupportedOAuthMetadataError).ConfigureAwait(false);
            // The spec requires both; without them the server answered something else than OAuth metadata.
            if (string.IsNullOrWhiteSpace(metadata.Issuer) || string.IsNullOrWhiteSpace(metadata.TokenEndpoint))
                return null;
            ValidateMetadataUrls(http.BaseUri, metadata);
            return metadata;
        }
        catch (MatrixResponseException ex) when (IsUnsupportedOAuthMetadataError(ex))
        {
            return null;
        }
    }

    private static bool IsUnsupportedOAuthMetadataError(MatrixResponseException ex)
        => ex.IsNotFound
           || ex.ErrorCode == "M_UNRECOGNIZED"
           || ex.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented;

    private static bool IsUnsupportedPasswordLoginError(MatrixResponseException ex)
        => ex.IsNotFound
           || ex.ErrorCode is "M_UNRECOGNIZED" or "M_FORBIDDEN"
           || ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented;

    internal static async Task<ServerAuthOptions> GetAuthOptionsAsync(HttpClientParameters http, string server, CancellationToken cancellationToken)
    {
        var baseUri = await SessionLogin.ResolveHomeserverAsync(http, server, cancellationToken).ConfigureAwait(false);
        http.BaseUri = baseUri;

        var metadata = await FetchServerMetadataAsync(http, cancellationToken).ConfigureAwait(false);
        var supportsPassword = false;
        try
        {
            var flows = await HttpClientHelper.SendAsync<AuthFlowsResponse>(
                http with { BearerToken = null, TokenRefresher = null },
                "/_matrix/client/v3/login",
                cancellationToken: cancellationToken,
                isExpectedError: IsUnsupportedPasswordLoginError).ConfigureAwait(false);
            supportsPassword = flows.Flows?.Any(f => f.Type == "m.login.password") == true;
        }
        catch (MatrixResponseException ex) when (IsUnsupportedPasswordLoginError(ex))
        {
            supportsPassword = false;
        }

        var supportsBrowserLogin = metadata?.SupportsBrowserLogin == true;
        var legacyRegistration = !supportsBrowserLogin && supportsPassword
            ? await RegistrationHelper.ProbeRegistrationAsync(http, cancellationToken).ConfigureAwait(false)
            : null;

        return new ServerAuthOptions(
            new Uri(baseUri),
            SupportsBrowserLogin: supportsBrowserLogin,
            SupportsBrowserAccountCreation: metadata?.SupportsBrowserAccountCreation == true,
            SupportsDeviceLogin: metadata?.SupportsDeviceLogin == true,
            SupportsPasswordLogin: supportsPassword,
            PasswordAccountCreation: legacyRegistration);
    }

    internal static void ValidateClientInfo(OAuthClientInfo clientInfo)
    {
        ArgumentNullException.ThrowIfNull(clientInfo);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientInfo.ClientName, nameof(clientInfo));
        if (clientInfo.ClientUri == null || !clientInfo.ClientUri.IsAbsoluteUri || clientInfo.ClientUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("ClientUri must be an absolute https URL.", nameof(clientInfo));
        if (!string.IsNullOrEmpty(clientInfo.ClientUri.UserInfo))
            throw new ArgumentException("ClientUri must not contain user info.", nameof(clientInfo));
        ValidateOptionalHttpsUri(clientInfo.LogoUri, nameof(clientInfo.LogoUri));
        ValidateOptionalHttpsUri(clientInfo.TermsOfServiceUri, nameof(clientInfo.TermsOfServiceUri));
        ValidateOptionalHttpsUri(clientInfo.PolicyUri, nameof(clientInfo.PolicyUri));
    }

    internal static (Uri RegistrationRedirectUri, string ApplicationType, string ResponseMode) ClassifyRedirectUri(Uri redirectUri)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        if (!redirectUri.IsAbsoluteUri)
            throw new ArgumentException("Redirect URI must be an absolute URI.", nameof(redirectUri));
        if (!string.IsNullOrEmpty(redirectUri.Fragment))
            throw new ArgumentException("Redirect URI must not have a fragment.", nameof(redirectUri));

        if (redirectUri.Scheme == Uri.UriSchemeHttp)
        {
            if (!IsLoopbackHost(redirectUri.Host))
                throw new ArgumentException("HTTP redirect URIs are only allowed on loopback addresses (127.0.0.1, localhost, or ::1).", nameof(redirectUri));
            // RFC 8252 / Matrix spec: register loopback redirect URIs without a port; the server accepts any port at authorization time.
            var builder = new UriBuilder(redirectUri) { Port = -1 };
            return (builder.Uri, "native", "query");
        }

        if (redirectUri.Scheme == Uri.UriSchemeHttps)
        {
            if (!string.IsNullOrEmpty(redirectUri.UserInfo))
                throw new ArgumentException("HTTPS redirect URIs must not contain user info.", nameof(redirectUri));
            return (redirectUri, "web", "fragment");
        }

        // Private-use URI scheme (RFC 8252, e.g. com.example.app:/callback).
        if (!string.IsNullOrEmpty(redirectUri.Host))
            throw new ArgumentException("Custom scheme redirect URIs must not have a hostname/authority component (use 'com.example.app:/callback').", nameof(redirectUri));
        return (redirectUri, "native", "query");
    }

    internal static async Task<string> RegisterClientAsync(HttpClientParameters http, string registrationEndpoint,
        OAuthClientInfo clientInfo, string applicationType, string[] grantTypes, string[]? responseTypes,
        Uri[]? redirectUris, CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["client_name"] = clientInfo.ClientName,
            ["client_uri"] = clientInfo.ClientUri.AbsoluteUri,
            ["application_type"] = applicationType,
            ["token_endpoint_auth_method"] = "none",
            ["grant_types"] = new JsonArray(grantTypes.Select(g => (JsonNode)JsonValue.Create(g)!).ToArray()),
        };
        if (responseTypes != null)
            payload["response_types"] = new JsonArray(responseTypes.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        if (redirectUris != null)
            payload["redirect_uris"] = new JsonArray(redirectUris.Select(u => (JsonNode)JsonValue.Create(u.AbsoluteUri)!).ToArray());
        if (clientInfo.LogoUri != null)
            payload["logo_uri"] = clientInfo.LogoUri.AbsoluteUri;
        if (clientInfo.TermsOfServiceUri != null)
            payload["tos_uri"] = clientInfo.TermsOfServiceUri.AbsoluteUri;
        if (clientInfo.PolicyUri != null)
            payload["policy_uri"] = clientInfo.PolicyUri.AbsoluteUri;

        using var request = new HttpRequestMessage(HttpMethod.Post, registrationEndpoint)
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

        using var response = await http.HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw CreateOAuthException("Dynamic client registration failed", response.StatusCode, body);

        var registration = JsonSerializer.Deserialize<OAuthClientRegistrationResponse>(body);
        if (string.IsNullOrWhiteSpace(registration?.ClientId))
            throw new InvalidOperationException("The OAuth server returned no client_id from dynamic client registration.");
        return registration.ClientId;
    }

    internal static Uri BuildAuthorizationUrl(string authorizationEndpoint, string clientId, Uri redirectUri,
        string deviceId, string state, string responseMode, string codeChallenge, bool createAccount, string? loginHint)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            new("response_type", "code"),
            new("client_id", clientId),
            new("redirect_uri", redirectUri.AbsoluteUri),
            new("scope", BuildScope(deviceId)),
            new("state", state),
            new("response_mode", responseMode),
            new("code_challenge", codeChallenge),
            new("code_challenge_method", "S256"),
        };
        if (createAccount)
            query.Add(new("prompt", "create"));
        if (!string.IsNullOrWhiteSpace(loginHint))
        {
            var trimmedHint = loginHint.Trim();
            if (trimmedHint.StartsWith('@') && trimmedHint.Contains(':'))
                trimmedHint = $"mxid:{trimmedHint}";
            query.Add(new("login_hint", trimmedHint));
        }

        var separator = authorizationEndpoint.Contains('?') ? "&" : "?";
        var encoded = string.Join("&", query.Select(kvp => $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));
        return new Uri($"{authorizationEndpoint}{separator}{encoded}");
    }

    internal static string ParseAuthorizationCallback(Uri callbackUri, string expectedState, string responseMode)
    {
        ArgumentNullException.ThrowIfNull(callbackUri);
        var raw = responseMode == "fragment"
            ? callbackUri.Fragment.TrimStart('#')
            : callbackUri.Query.TrimStart('?');
        // If a caller forwarded query parameters on a fragment callback (or vice versa), fall back to whichever part has params.
        if (string.IsNullOrEmpty(raw))
            raw = (responseMode == "fragment" ? callbackUri.Query : callbackUri.Fragment).TrimStart('?', '#');

        var values = ParseFormUrlEncoded(raw);
        if (!values.TryGetValue("state", out var state) || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(expectedState)))
        {
            throw new InvalidOperationException("The OAuth callback state did not match the login request.");
        }

        if (values.TryGetValue("error", out var error) && !string.IsNullOrEmpty(error))
        {
            values.TryGetValue("error_description", out var description);
            var detail = string.IsNullOrWhiteSpace(description) ? error : $"{error}: {description}";
            throw new InvalidOperationException($"OAuth authorization failed ({detail}).");
        }

        if (!values.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("The OAuth callback did not contain an authorization code.");

        return code;
    }

    internal static async Task<OAuthTokenResponse> ExchangeAuthorizationCodeAsync(HttpClientParameters http,
        string tokenEndpoint, string clientId, Uri redirectUri, string code, string codeVerifier, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["client_id"] = clientId,
            ["code_verifier"] = codeVerifier,
        };
        return await PostTokenFormAsync(http, tokenEndpoint, form, "Token exchange failed", cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<OAuthDeviceAuthorizationResponse> RequestDeviceAuthorizationAsync(HttpClientParameters http,
        string deviceAuthorizationEndpoint, string clientId, string deviceId, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["scope"] = BuildScope(deviceId),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, deviceAuthorizationEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

        using var response = await http.HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw CreateOAuthException("Device authorization request failed", response.StatusCode, body);

        var result = JsonSerializer.Deserialize<OAuthDeviceAuthorizationResponse>(body);
        if (result == null || string.IsNullOrWhiteSpace(result.DeviceCode) ||
            string.IsNullOrWhiteSpace(result.UserCode) || string.IsNullOrWhiteSpace(result.VerificationUri))
        {
            throw new InvalidOperationException("The OAuth server returned an incomplete device authorization response.");
        }
        ValidateEndpointUrl(http.BaseUri, result.VerificationUri, "verification_uri");
        if (!string.IsNullOrWhiteSpace(result.VerificationUriComplete))
            ValidateEndpointUrl(http.BaseUri, result.VerificationUriComplete, "verification_uri_complete");
        return result;
    }

    internal static async Task<OAuthTokenResponse> PollDeviceTokenAsync(HttpClientParameters http, string tokenEndpoint,
        string clientId, string deviceCode, TimeSpan initialInterval, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var interval = initialInterval > TimeSpan.Zero ? initialInterval : TimeSpan.FromSeconds(5);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= expiresAt)
                throw new TimeoutException("The device authorization code expired before it was approved.");

            await http.RetryDelayAsync(interval, cancellationToken).ConfigureAwait(false);

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = DeviceCodeGrantType,
                ["device_code"] = deviceCode,
                ["client_id"] = clientId,
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
            {
                Content = new FormUrlEncodedContent(form),
            };
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

            HttpResponseMessage response;
            try
            {
                response = await http.HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                http.Logger.LogWarning(ex, "Transient network error while polling OAuth device token; will retry.");
                continue;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                http.Logger.LogWarning(ex, "HTTP timeout while polling OAuth device token; will retry.");
                continue;
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return ParseTokenResponse(body);

                if (response.StatusCode == HttpStatusCode.BadRequest)
                {
                    var oauthError = TryParseOAuthError(body);
                    switch (oauthError?.Error)
                    {
                        case "authorization_pending":
                            continue;
                        case "slow_down":
                            interval += TimeSpan.FromSeconds(5);
                            continue;
                        case "expired_token":
                            throw new TimeoutException("The device authorization code expired before it was approved.");
                        case "access_denied":
                            throw new InvalidOperationException("The user denied the device authorization request.");
                    }
                }

                if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
                    continue;

                throw CreateOAuthException("Device token polling failed", response.StatusCode, body);
            }
        }
    }

    /// <summary>
    /// Refreshes an OAuth 2.0 access token. 400 and 401 errors map to <c>M_UNKNOWN_TOKEN</c> with
    /// <c>soft_logout: false</c> so the session ends cleanly; other errors propagate as transient
    /// <see cref="MatrixResponseException"/> (preserving the old refresh token).
    /// </summary>
    internal static async Task<(string AccessToken, string? RefreshToken)> RefreshTokenAsync(HttpClientParameters http,
        OAuthSession oauth, string refreshToken, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = oauth.ClientId,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, oauth.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

        using var response = await http.HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            var token = ParseTokenResponse(body);
            return (token.AccessToken!, token.RefreshToken);
        }

        var oauthError = TryParseOAuthError(body);
        var message = FormatOAuthError("OAuth token refresh failed", response.StatusCode, oauthError);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            throw new MatrixResponseException("M_UNKNOWN_TOKEN", message, HttpStatusCode.Unauthorized, softLogout: false)
            {
                ResponseBody = body,
            };
        }

        throw new MatrixResponseException("M_UNKNOWN", message, response.StatusCode)
        {
            ResponseBody = body,
        };
    }

    /// <summary>
    /// Revokes the session's tokens, which also deletes its device. Returns false when the server has no revocation
    /// endpoint.
    /// </summary>
    internal static async Task<bool> RevokeSessionAsync(HttpClientParameters http, OAuthSession oauth, string? accessToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(oauth.RevocationEndpoint))
            return false;
        // Revoking either token revokes both; the refresh token is the one that lives longer.
        var (token, hint) = oauth.RefreshToken is { Length: > 0 } refreshToken
            ? (refreshToken, "refresh_token")
            : (accessToken, "access_token");
        if (string.IsNullOrEmpty(token))
            return false;
        await RevokeTokenAsync(http, oauth, token, hint, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task RevokeTokenAsync(HttpClientParameters http, OAuthSession oauth, string token,
        string tokenTypeHint, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["token"] = token,
            ["token_type_hint"] = tokenTypeHint,
            ["client_id"] = oauth.ClientId,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, oauth.RevocationEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };

        using var response = await http.HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return;

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        throw CreateOAuthException("OAuth token revocation failed", response.StatusCode, body);
    }

    /// <summary>
    /// The server's account page, with <paramref name="action"/> when the server lists it. Null when the server has no
    /// account page.
    /// </summary>
    internal static Uri? BuildAccountManagementUrl(OAuthServerMetadata? metadata, AccountManagementAction? action, string? deviceId)
    {
        if (action is AccountManagementAction.DeviceView or AccountManagementAction.DeviceDelete && string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("A device ID is required for this account management action.", nameof(deviceId));
        if (metadata?.AccountManagementUri is not { } accountPage ||
            !Uri.TryCreate(accountPage, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("https" or "http"))
            return null;

        var actionName = action switch
        {
            null => null,
            AccountManagementAction.Profile => "org.matrix.profile",
            AccountManagementAction.DevicesList => "org.matrix.devices_list",
            AccountManagementAction.DeviceView => "org.matrix.device_view",
            AccountManagementAction.DeviceDelete => "org.matrix.device_delete",
            AccountManagementAction.AccountDeactivate => "org.matrix.account_deactivate",
            AccountManagementAction.CrossSigningReset => "org.matrix.cross_signing_reset",
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown account management action."),
        };
        if (actionName == null || metadata.AccountManagementActionsSupported?.Contains(actionName) != true)
            return baseUri;

        var parameters = $"action={Uri.EscapeDataString(actionName)}";
        if (!string.IsNullOrWhiteSpace(deviceId))
            parameters += $"&device_id={Uri.EscapeDataString(deviceId)}";
        var builder = new UriBuilder(baseUri);
        var existingQuery = builder.Query.TrimStart('?');
        builder.Query = existingQuery.Length == 0 ? parameters : $"{existingQuery}&{parameters}";
        return new Uri(builder.Uri.AbsoluteUri);
    }

    internal static string BuildScope(string deviceId)
        => $"urn:matrix:client:api:* urn:matrix:client:device:{deviceId}";

    internal static string GenerateDeviceId() => RandomString(DeviceIdAlphabet, 16);

    internal static string GeneratePkceVerifier() => RandomString(PkceAlphabet, 64);

    internal static string GenerateState() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    internal static string ComputePkceChallenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string RandomString(string alphabet, int length)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    private static async Task<OAuthTokenResponse> PostTokenFormAsync(HttpClientParameters http, string tokenEndpoint,
        Dictionary<string, string> form, string context, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));

        using var response = await http.HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw CreateOAuthException(context, response.StatusCode, body);
        return ParseTokenResponse(body);
    }

    private static OAuthTokenResponse ParseTokenResponse(string body)
    {
        var token = JsonSerializer.Deserialize<OAuthTokenResponse>(body);
        if (string.IsNullOrWhiteSpace(token?.AccessToken))
            throw new InvalidOperationException("The OAuth server returned no access_token.");
        return token;
    }

    private static void ValidateMetadataUrls(string homeserverBaseUri, OAuthServerMetadata metadata)
    {
        ValidateEndpointUrl(homeserverBaseUri, metadata.Issuer, "issuer", required: false);
        ValidateEndpointUrl(homeserverBaseUri, metadata.AuthorizationEndpoint, "authorization_endpoint", required: false);
        ValidateEndpointUrl(homeserverBaseUri, metadata.TokenEndpoint, "token_endpoint", required: false);
        ValidateEndpointUrl(homeserverBaseUri, metadata.RevocationEndpoint, "revocation_endpoint", required: false);
        ValidateEndpointUrl(homeserverBaseUri, metadata.RegistrationEndpoint, "registration_endpoint", required: false);
        ValidateEndpointUrl(homeserverBaseUri, metadata.DeviceAuthorizationEndpoint, "device_authorization_endpoint", required: false);
        ValidateEndpointUrl(homeserverBaseUri, metadata.AccountManagementUri, "account_management_uri", required: false);
    }

    internal static void ValidateEndpointUrl(string homeserverBaseUri, string? value, string fieldName, bool required = true)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
                throw new InvalidOperationException($"The OAuth server metadata is missing {fieldName}.");
            return;
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new InvalidOperationException($"The OAuth server metadata contains an invalid URL for {fieldName}: {value}");
        if (homeserverBaseUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && uri.Scheme == Uri.UriSchemeHttp)
            throw new InvalidOperationException($"The OAuth server metadata downgrades {fieldName} to unencrypted HTTP: {value}");
    }

    private static void ValidateOptionalHttpsUri(Uri? uri, string paramName)
    {
        if (uri == null)
            return;
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException($"{paramName} must be an absolute https URL without user info.", paramName);
    }

    private static bool IsLoopbackHost(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
           (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    private static Dictionary<string, string> ParseFormUrlEncoded(string encoded)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(encoded))
            return result;
        foreach (var pair in encoded.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx < 0)
            {
                result[DecodeFormValue(pair)] = "";
            }
            else
            {
                result[DecodeFormValue(pair[..idx])] = DecodeFormValue(pair[(idx + 1)..]);
            }
        }
        return result;
    }

    private static string DecodeFormValue(string value)
        => Uri.UnescapeDataString(value.Replace('+', ' '));

    private static OAuthErrorResponse? TryParseOAuthError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            return JsonSerializer.Deserialize<OAuthErrorResponse>(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static MatrixResponseException CreateOAuthException(string context, HttpStatusCode statusCode, string body)
    {
        var oauthError = TryParseOAuthError(body);
        var message = FormatOAuthError(context, statusCode, oauthError);
        return new MatrixResponseException(oauthError?.Error ?? "M_UNKNOWN", message, statusCode)
        {
            ResponseBody = body,
        };
    }

    private static string FormatOAuthError(string context, HttpStatusCode statusCode, OAuthErrorResponse? oauthError)
    {
        if (string.IsNullOrWhiteSpace(oauthError?.Error))
            return $"{context} (HTTP {(int)statusCode}).";
        return string.IsNullOrWhiteSpace(oauthError.ErrorDescription)
            ? $"{context}: {oauthError.Error} (HTTP {(int)statusCode})."
            : $"{context}: {oauthError.Error} — {oauthError.ErrorDescription} (HTTP {(int)statusCode}).";
    }
}
