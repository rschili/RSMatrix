using Microsoft.Extensions.Logging;

namespace RSMatrix.Http;

/// <summary>
/// Refreshes the access token of an OAuth 2.0 session on <c>401 M_UNKNOWN_TOKEN</c>. At most one refresh runs at a time
/// per client; requests that fail meanwhile wait for it and use the new token.
/// </summary>
internal sealed class TokenRefresher(OAuthSession session)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile OAuthSession _session = session;

    public OAuthSession Session => _session;

    /// <summary>Keeps new tokens in the session file. Null without a store directory.</summary>
    public SessionStore? Store { get; set; }

    /// <summary>
    /// Refreshes the access token unless another request did so since <paramref name="failedAccessToken"/> was sent.
    /// Returns false when there is no refresh token.
    /// </summary>
    public async Task<bool> TryRefreshAsync(HttpClientParameters parameters, string failedAccessToken, CancellationToken callerToken)
    {
        if (_session.RefreshToken == null)
            return false;

        await _lock.WaitAsync(callerToken).ConfigureAwait(false);
        try
        {
            var currentBearer = parameters.BearerToken;
            if (!string.IsNullOrEmpty(currentBearer) && !string.Equals(currentBearer, failedAccessToken, StringComparison.Ordinal))
                return true;

            var session = _session;
            if (session.RefreshToken is not { } refreshToken)
                return false;

            string accessToken;
            string? newRefreshToken;
            try
            {
                // The client's lifetime token, so a cancelled caller never abandons a new refresh token in flight.
                (accessToken, newRefreshToken) = await OAuthHelper.RefreshTokenAsync(parameters, session, refreshToken,
                    parameters.CancellationToken).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex) when (ex.ErrorCode == "M_UNKNOWN_TOKEN")
            {
                _session = session with { RefreshToken = null };
                throw;
            }

            var refreshed = session with { RefreshToken = string.IsNullOrEmpty(newRefreshToken) ? refreshToken : newRefreshToken };
            // Saved before waiting requests continue, so a crash never loses the new refresh token.
            Store?.Update(stored => stored with { AccessToken = accessToken, OAuth = refreshed });
            _session = refreshed;
            parameters.BearerToken = accessToken;
            parameters.Logger.LogInformation("Refreshed the access token.");
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }
}
