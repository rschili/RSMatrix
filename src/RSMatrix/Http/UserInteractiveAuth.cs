using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RSMatrix.Http;

/// <summary>
/// Requests the server may want the password for, like deleting a device or replacing signing keys. Only a single
/// <c>m.login.password</c> stage is supported.
/// </summary>
internal static class UserInteractiveAuth
{
    /// <param name="send">Sends the request, with the <c>auth</c> object for the body or null for the first try.</param>
    /// <param name="purpose">What the request does, for error messages, like "delete a device".</param>
    /// <exception cref="ArgumentException">The server refused the password.</exception>
    /// <exception cref="InvalidOperationException">The server wants a confirmation other than the password.</exception>
    public static async Task SendWithPasswordAsync(Func<JsonObject?, Task> send, string userId, string password, string purpose)
    {
        string? session;
        try
        {
            await send(null).ConfigureAwait(false);
            return;
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && ex.ResponseBody != null)
        {
            var challenge = JsonSerializer.Deserialize<JsonElement>(ex.ResponseBody);
            var acceptsPassword = challenge.TryGetProperty("flows", out var flows) && flows.ValueKind == JsonValueKind.Array &&
                flows.EnumerateArray().Any(flow => flow.TryGetProperty("stages", out var stages) && stages.ValueKind == JsonValueKind.Array &&
                    stages.GetArrayLength() == 1 && stages[0].GetString() == "m.login.password");
            if (!acceptsPassword)
                throw new InvalidOperationException(
                    $"The server wants a confirmation other than the password to {purpose}, which RSMatrix doesn't support. " +
                    $"Its options: {(flows.ValueKind == JsonValueKind.Array ? flows.GetRawText() : "none")}.", ex);
            session = challenge.TryGetProperty("session", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        var auth = new JsonObject
        {
            ["type"] = "m.login.password",
            ["identifier"] = new JsonObject { ["type"] = "m.id.user", ["user"] = userId },
            ["password"] = password,
            ["session"] = session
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
}
