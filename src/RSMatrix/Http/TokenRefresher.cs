using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RSMatrix.Models;

namespace RSMatrix.Http;

/// <summary>Metadata kept with an OAuth 2.0 session for refreshing tokens, revoking on logout, and opening account management pages.</summary>
internal sealed record OAuthSessionInfo(
    string ClientId,
    string TokenEndpoint,
    string? RevocationEndpoint,
    string? AccountManagementUri,
    string[]? AccountManagementActions);

/// <summary>
/// Refreshes expired access tokens lazily on <c>401 M_UNKNOWN_TOKEN</c>. At most one refresh runs at a time per client;
/// concurrent callers wait for it and reuse the rotated token.
/// </summary>
internal sealed class TokenRefresher
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile string? _refreshToken;
    private volatile OAuthSessionInfo? _oauth;
    private Action<string, string?>? _onTokensRefreshed;

    /// <summary>The current refresh token, or null when the server did not issue one.</summary>
    public string? RefreshToken => _refreshToken;

    /// <summary>OAuth metadata when this session was created through the OAuth 2.0 API; null for legacy sessions.</summary>
    public OAuthSessionInfo? OAuth => _oauth;

    public bool IsOAuth => _oauth != null;

    /// <summary>Optional OAuth refresh handler, wired up for OAuth 2.0 sessions.</summary>
    internal Func<HttpClientParameters, OAuthSessionInfo, string, CancellationToken, Task<(string AccessToken, string? RefreshToken)>>? OAuthRefreshAsync { get; set; }

    public TokenRefresher(string? refreshToken, OAuthSessionInfo? oauth = null, Action<string, string?>? onTokensRefreshed = null)
    {
        _refreshToken = string.IsNullOrEmpty(refreshToken) ? null : refreshToken;
        _oauth = oauth;
        _onTokensRefreshed = onTokensRefreshed;
    }

    public void SetRefreshToken(string? refreshToken)
        => _refreshToken = string.IsNullOrEmpty(refreshToken) ? null : refreshToken;

    public void UpdateOAuth(OAuthSessionInfo oauth)
        => _oauth = oauth;

    public void SetOnTokensRefreshed(Action<string, string?>? callback)
        => _onTokensRefreshed = callback;

    /// <summary>
    /// Refreshes the access token if it has not already been rotated since <paramref name="failedAccessToken"/> was sent.
    /// Returns false when no refresh token is available.
    /// </summary>
    public async Task<bool> TryRefreshAsync(HttpClientParameters parameters, string failedAccessToken, CancellationToken callerToken)
    {
        if (_refreshToken == null)
            return false;

        await _lock.WaitAsync(callerToken).ConfigureAwait(false);
        try
        {
            // Another request already refreshed the token while we were waiting.
            var currentBearer = parameters.BearerToken;
            if (!string.IsNullOrEmpty(currentBearer) && !string.Equals(currentBearer, failedAccessToken, StringComparison.Ordinal))
                return true;

            var refreshToken = _refreshToken;
            if (refreshToken == null)
                return false;

            // Use the client's lifetime token rather than a single caller's cancellation token so a cancelled caller
            // never abandons a rotated refresh token in flight.
            var refreshCancellation = parameters.CancellationToken;
            string newAccessToken;
            string? newRefreshToken;

            if (_oauth is { } oauth)
            {
                if (OAuthRefreshAsync == null)
                    throw new InvalidOperationException("OAuth token refresh is not configured for this client.");
                try
                {
                    (newAccessToken, newRefreshToken) = await OAuthRefreshAsync(parameters, oauth, refreshToken, refreshCancellation)
                        .ConfigureAwait(false);
                }
                catch (MatrixResponseException ex) when (ex.ErrorCode == "M_UNKNOWN_TOKEN")
                {
                    _refreshToken = null;
                    throw;
                }
            }
            else
            {
                try
                {
                    var response = await RefreshLegacyAsync(parameters, refreshToken, refreshCancellation).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(response.AccessToken))
                        throw new InvalidOperationException("The server returned no access token when refreshing the session.");
                    newAccessToken = response.AccessToken;
                    newRefreshToken = string.IsNullOrEmpty(response.RefreshToken) ? refreshToken : response.RefreshToken;
                }
                catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && ex.ErrorCode == "M_UNKNOWN_TOKEN")
                {
                    _refreshToken = null;
                    throw;
                }
            }

            // Persist the rotated tokens before releasing waiting callers so a crash never loses the new refresh token.
            var effectiveRefreshToken = string.IsNullOrEmpty(newRefreshToken) ? refreshToken : newRefreshToken;
            parameters.BearerToken = newAccessToken;
            _refreshToken = effectiveRefreshToken;
            _onTokensRefreshed?.Invoke(newAccessToken, effectiveRefreshToken);
            parameters.Logger.LogInformation("Refreshed the access token.");
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static Task<RefreshResponse> RefreshLegacyAsync(HttpClientParameters parameters, string refreshToken,
        CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["refresh_token"] = refreshToken };
        // /refresh authenticates via the refresh token in the body, not a bearer token, and must never recursively refresh itself.
        var unauthenticated = parameters with { BearerToken = null, TokenRefresher = null };
        return HttpClientHelper.SendAsync<RefreshResponse>(unauthenticated, "/_matrix/client/v3/refresh",
            HttpMethod.Post, JsonContent.Create(body), cancellationToken);
    }
}
