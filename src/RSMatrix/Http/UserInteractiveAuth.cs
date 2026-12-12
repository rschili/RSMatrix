using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RSMatrix.Http;

/// <summary>
/// Requests the server requires user-interactive authentication for, like deleting a device, replacing signing keys,
/// changing or resetting a password, adding an email, or deactivating an account.
/// </summary>
internal static class UserInteractiveAuth
{
    /// <param name="send">Sends the request, with the <c>auth</c> object for the body or null for the first try.</param>
    /// <param name="purpose">What the request does, for error messages, like "delete a device".</param>
    /// <exception cref="ArgumentException">The server refused the password.</exception>
    /// <exception cref="InvalidOperationException">The server wants a confirmation other than the password.</exception>
    public static async Task SendWithPasswordAsync(Func<JsonObject?, Task> send, string userId, string password, string purpose)
    {
        var session = await StartStageAsync(send, "m.login.password", "the password", purpose).ConfigureAwait(false);
        if (session == null)
            return;

        var auth = new JsonObject
        {
            ["type"] = "m.login.password",
            ["identifier"] = new JsonObject { ["type"] = "m.id.user", ["user"] = userId },
            ["password"] = password,
            ["session"] = session.Value.SessionId
        };
        try
        {
            await send(auth).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && ex.ErrorCode == "M_FORBIDDEN")
        {
            throw new ArgumentException("The password is wrong.", ex);
        }
    }

    /// <summary>Completes a single <c>m.login.email.identity</c> stage (used for password reset by email).</summary>
    /// <exception cref="InvalidOperationException">The server does not offer email-only confirmation for this request.</exception>
    public static async Task SendWithEmailIdentityAsync(Func<JsonObject?, Task> send, string sid, string clientSecret, string purpose)
    {
        var session = await StartStageAsync(send, "m.login.email.identity", "email verification", purpose).ConfigureAwait(false);
        if (session == null)
            return;

        var auth = new JsonObject
        {
            ["type"] = "m.login.email.identity",
            ["threepid_creds"] = new JsonObject
            {
                ["sid"] = sid,
                ["client_secret"] = clientSecret,
            },
            ["session"] = session.Value.SessionId
        };
        await send(auth).ConfigureAwait(false);
    }

    // Returns null when the initial request succeeded without UIA; otherwise returns the challenge's session (which itself may be null).
    private static async Task<ChallengeSession?> StartStageAsync(Func<JsonObject?, Task> send, string stage, string stageDescription, string purpose)
    {
        try
        {
            await send(null).ConfigureAwait(false);
            return null;
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && ex.ResponseBody != null)
        {
            var challenge = JsonSerializer.Deserialize<JsonElement>(ex.ResponseBody);
            var acceptsStage = challenge.TryGetProperty("flows", out var flows) && flows.ValueKind == JsonValueKind.Array &&
                flows.EnumerateArray().Any(flow => flow.TryGetProperty("stages", out var stages) && stages.ValueKind == JsonValueKind.Array &&
                    stages.GetArrayLength() == 1 && stages[0].GetString() == stage);
            if (!acceptsStage)
                throw new InvalidOperationException(
                    $"The server wants a confirmation other than {stageDescription} to {purpose}, which RSMatrix doesn't support. " +
                    $"Its options: {(flows.ValueKind == JsonValueKind.Array ? flows.GetRawText() : "none")}.", ex);
            var session = challenge.TryGetProperty("session", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return new ChallengeSession(session);
        }
    }

    private readonly record struct ChallengeSession(string? SessionId);
}
