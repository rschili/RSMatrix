using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using RSMatrix.Models;

namespace RSMatrix.Http;

/// <summary>
/// Legacy <c>POST /_matrix/client/v3/register</c> discovery and User-Interactive Authentication execution.
/// Supports open registration (<c>m.login.dummy</c>), registration tokens (<c>m.login.registration_token</c>),
/// and server policy acceptance (<c>m.login.terms</c>).
/// </summary>
internal static class RegistrationHelper
{
    internal const string StageDummy = "m.login.dummy";
    internal const string StageRegistrationToken = "m.login.registration_token";
    internal const string StageTerms = "m.login.terms";

    private static readonly HashSet<string> SupportedStages = new(StringComparer.Ordinal)
    {
        StageDummy,
        StageRegistrationToken,
        StageTerms,
    };

    /// <summary>
    /// Probes <c>POST /_matrix/client/v3/register</c> on a legacy homeserver to see whether a supported registration
    /// flow is available. Returns null when registration is disabled or only offers unsupported stages (such as captcha
    /// or email verification).
    /// </summary>
    internal static async Task<LegacyRegistrationOptions?> ProbeRegistrationAsync(HttpClientParameters http,
        CancellationToken cancellationToken)
    {
        try
        {
            await HttpClientHelper.SendAsync<JsonElement>(
                http with { BearerToken = null, TokenRefresher = null },
                "/_matrix/client/v3/register",
                HttpMethod.Post,
                JsonContent.Create(new JsonObject()),
                cancellationToken,
                isExpectedError: static ex => ex.StatusCode is HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound
                    or HttpStatusCode.BadRequest).ConfigureAwait(false);
            // A 200 without auth would mean no UIA stages are required at all, which standard servers don't do for {}.
            return null;
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (!TryParseChallenge(ex.ResponseBody, http.BaseUri, out var challenge))
                return null;
            var flow = SelectFlow(challenge.Flows, challenge.Completed, challenge.PoliciesValid);
            if (flow == null)
                return null;
            var requiresToken = flow.Contains(StageRegistrationToken, StringComparer.Ordinal);
            var policies = flow.Contains(StageTerms, StringComparer.Ordinal)
                ? challenge.Policies
                : [];
            return new LegacyRegistrationOptions(requiresToken, policies);
        }
        catch (MatrixResponseException ex) when (ex.StatusCode is HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound
            or HttpStatusCode.BadRequest)
        {
            return null;
        }
    }

    /// <summary>
    /// Registers a new account on a legacy homeserver, driving the server's supported UIA stages and returning the
    /// resulting login tokens and confirmed user/device IDs.
    /// </summary>
    internal static async Task<LoginResponse> RegisterAsync(HttpClientParameters http, string username, string password,
        string? registrationToken, bool acceptTerms, string? deviceId, string deviceDisplayName,
        CancellationToken cancellationToken)
    {
        var unauthenticated = http with { BearerToken = null, TokenRefresher = null };
        JsonObject? auth = null;
        string? lastSubmittedStage = null;

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var body = new JsonObject
            {
                ["username"] = username,
                ["password"] = password,
                ["initial_device_display_name"] = deviceDisplayName,
                ["refresh_token"] = true,
            };
            if (deviceId != null)
                body["device_id"] = deviceId;
            if (auth != null)
                body["auth"] = auth;

            try
            {
                return await HttpClientHelper.SendAsync<LoginResponse>(
                    unauthenticated,
                    "/_matrix/client/v3/register",
                    HttpMethod.Post,
                    JsonContent.Create(body),
                    cancellationToken,
                    isExpectedError: static ex => ex.StatusCode == HttpStatusCode.Unauthorized).ConfigureAwait(false);
            }
            catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized
                && TryParseChallenge(ex.ResponseBody, http.BaseUri, out var challenge))
            {
                if (!string.IsNullOrEmpty(challenge.ErrorCode) ||
                    (lastSubmittedStage != null && !challenge.Completed.Contains(lastSubmittedStage)))
                {
                    if (lastSubmittedStage == StageRegistrationToken)
                        throw new ArgumentException("The registration token is invalid or expired.", nameof(registrationToken), ex);
                    var detail = !string.IsNullOrWhiteSpace(challenge.Error) ? challenge.Error : challenge.ErrorCode ?? "The server rejected the registration step.";
                    throw new InvalidOperationException(detail, ex);
                }

                var flow = SelectFlow(challenge.Flows, challenge.Completed, challenge.PoliciesValid);
                if (flow == null)
                {
                    throw new InvalidOperationException(
                        "This server requires registration steps that RSMatrix doesn't support (such as a captcha or email verification).", ex);
                }

                var nextStage = flow.FirstOrDefault(stage => !challenge.Completed.Contains(stage));
                if (nextStage == null)
                    throw new InvalidOperationException("The server requested another registration step after all stages were completed.", ex);

                auth = nextStage switch
                {
                    StageRegistrationToken => BuildRegistrationTokenAuth(registrationToken),
                    StageTerms => BuildTermsAuth(acceptTerms),
                    StageDummy => new JsonObject { ["type"] = StageDummy },
                    _ => throw new InvalidOperationException($"Unsupported registration stage '{nextStage}'."),
                };
                if (!string.IsNullOrEmpty(challenge.Session))
                    auth["session"] = challenge.Session;
                lastSubmittedStage = nextStage;
            }
            catch (MatrixResponseException ex)
            {
                throw MapRegistrationError(ex, lastSubmittedStage);
            }
        }

        throw new InvalidOperationException("Registration did not complete after completing all required authentication stages.");
    }

    private static JsonObject BuildRegistrationTokenAuth(string? registrationToken)
    {
        if (string.IsNullOrWhiteSpace(registrationToken))
            throw new ArgumentException("This server requires a registration token.", nameof(registrationToken));
        return new JsonObject
        {
            ["type"] = StageRegistrationToken,
            ["token"] = registrationToken.Trim(),
        };
    }

    private static JsonObject BuildTermsAuth(bool acceptTerms)
    {
        if (!acceptTerms)
            throw new InvalidOperationException("This server requires accepting its terms before creating an account.");
        return new JsonObject { ["type"] = StageTerms };
    }

    private static Exception MapRegistrationError(MatrixResponseException ex, string? lastSubmittedStage) => ex.ErrorCode switch
    {
        "M_USER_IN_USE" => new ArgumentException("That username is already taken.", "username", ex),
        "M_INVALID_USERNAME" => new ArgumentException("That username isn't valid on this server.", "username", ex),
        "M_EXCLUSIVE" => new ArgumentException("That username is reserved by the server.", "username", ex),
        "M_WEAK_PASSWORD" => new ArgumentException(
            string.IsNullOrWhiteSpace(ex.Message) ? "The server rejected the password as too weak." : ex.Message,
            "password", ex),
        "M_FORBIDDEN" when lastSubmittedStage == StageRegistrationToken =>
            new ArgumentException("The registration token is invalid or expired.", "registrationToken", ex),
        "M_FORBIDDEN" => new InvalidOperationException("Registration is not enabled on this server.", ex),
        _ => ex,
    };

    private static IReadOnlyList<string>? SelectFlow(IReadOnlyList<IReadOnlyList<string>> flows, HashSet<string> completed,
        bool policiesValid)
    {
        IReadOnlyList<string>? best = null;
        var bestScore = int.MaxValue;

        foreach (var flow in flows)
        {
            if (flow.Count == 0 || flow.Any(stage => !SupportedStages.Contains(stage)))
                continue;
            if (completed.Any(done => !flow.Contains(done, StringComparer.Ordinal)))
                continue;
            var requiresTerms = flow.Contains(StageTerms, StringComparer.Ordinal);
            if (requiresTerms && !policiesValid)
                continue;

            var requiresToken = flow.Contains(StageRegistrationToken, StringComparer.Ordinal);
            var score = (requiresToken ? 100 : 0) + (requiresTerms ? 10 : 0) + flow.Count;
            if (score < bestScore)
            {
                bestScore = score;
                best = flow;
            }
        }

        return best;
    }

    private static bool TryParseChallenge(string? responseBody, string homeserverBaseUri, out RegistrationChallenge challenge)
    {
        challenge = default;
        if (string.IsNullOrWhiteSpace(responseBody))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("flows", out var flowsElem) ||
                flowsElem.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var flows = new List<IReadOnlyList<string>>();
            foreach (var flowElem in flowsElem.EnumerateArray())
            {
                if (flowElem.ValueKind != JsonValueKind.Object ||
                    !flowElem.TryGetProperty("stages", out var stagesElem) ||
                    stagesElem.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                var stages = new List<string>();
                var valid = true;
                foreach (var stageElem in stagesElem.EnumerateArray())
                {
                    if (stageElem.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(stageElem.GetString()))
                    {
                        valid = false;
                        break;
                    }
                    stages.Add(stageElem.GetString()!);
                }
                if (valid)
                    flows.Add(stages);
            }

            var completed = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("completed", out var completedElem) && completedElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var stageElem in completedElem.EnumerateArray())
                {
                    if (stageElem.ValueKind == JsonValueKind.String && stageElem.GetString() is { Length: > 0 } stage)
                        completed.Add(stage);
                }
            }

            var session = root.TryGetProperty("session", out var sessionElem) && sessionElem.ValueKind == JsonValueKind.String
                ? sessionElem.GetString()
                : null;
            var errcode = root.TryGetProperty("errcode", out var errcodeElem) && errcodeElem.ValueKind == JsonValueKind.String
                ? errcodeElem.GetString()
                : null;
            var error = root.TryGetProperty("error", out var errorElem) && errorElem.ValueKind == JsonValueKind.String
                ? errorElem.GetString()
                : null;

            var policiesValid = TryParsePolicies(root, homeserverBaseUri, out var policies);
            challenge = new RegistrationChallenge(flows, completed, session, errcode, error, policies, policiesValid);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParsePolicies(JsonElement root, string homeserverBaseUri, out IReadOnlyList<RegistrationPolicy> policies)
    {
        policies = [];
        if (!root.TryGetProperty("params", out var paramsElem) || paramsElem.ValueKind != JsonValueKind.Object ||
            !paramsElem.TryGetProperty(StageTerms, out var termsElem) || termsElem.ValueKind != JsonValueKind.Object ||
            !termsElem.TryGetProperty("policies", out var policiesElem) || policiesElem.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var result = new List<RegistrationPolicy>();
        foreach (var policyProp in policiesElem.EnumerateObject())
        {
            var policyObj = policyProp.Value;
            if (policyObj.ValueKind != JsonValueKind.Object ||
                !policyObj.TryGetProperty("version", out var versionElem) ||
                versionElem.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(versionElem.GetString()))
            {
                return false;
            }
            var version = versionElem.GetString()!;

            var translations = new List<(string Language, string Name, Uri Url)>();
            foreach (var langProp in policyObj.EnumerateObject())
            {
                if (string.Equals(langProp.Name, "version", StringComparison.Ordinal))
                    continue;
                if (langProp.Value.ValueKind != JsonValueKind.Object)
                    continue;
                if (!langProp.Value.TryGetProperty("name", out var nameElem) || nameElem.ValueKind != JsonValueKind.String ||
                    !langProp.Value.TryGetProperty("url", out var urlElem) || urlElem.ValueKind != JsonValueKind.String)
                {
                    continue;
                }
                var name = nameElem.GetString()?.Trim();
                var rawUrl = urlElem.GetString()?.Trim();
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(rawUrl))
                    continue;
                if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                    continue;
                if (homeserverBaseUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && uri.Scheme == Uri.UriSchemeHttp)
                    continue;
                translations.Add((langProp.Name.Replace('_', '-'), name, uri));
            }

            if (translations.Count == 0)
                return false;

            var chosen = PickTranslation(translations);
            result.Add(new RegistrationPolicy(chosen.Name, chosen.Url, version));
        }

        if (result.Count == 0)
            return false;

        policies = result;
        return true;
    }

    private static (string Language, string Name, Uri Url) PickTranslation(List<(string Language, string Name, Uri Url)> translations)
    {
        var uiCulture = CultureInfo.CurrentUICulture;
        if (FindLanguage(translations, uiCulture.Name) is { } exact)
            return exact;
        if (FindLanguage(translations, uiCulture.TwoLetterISOLanguageName) is { } twoLetter)
            return twoLetter;
        if (FindLanguage(translations, "en") is { } english)
            return english;
        foreach (var entry in translations)
        {
            if (entry.Language.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return translations[0];
    }

    private static (string Language, string Name, Uri Url)? FindLanguage(
        List<(string Language, string Name, Uri Url)> translations, string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;
        foreach (var entry in translations)
        {
            if (string.Equals(entry.Language, code, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }

    private readonly record struct RegistrationChallenge(
        IReadOnlyList<IReadOnlyList<string>> Flows,
        HashSet<string> Completed,
        string? Session,
        string? ErrorCode,
        string? Error,
        IReadOnlyList<RegistrationPolicy> Policies,
        bool PoliciesValid);
}
