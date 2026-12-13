using System.Text.Json.Nodes;
﻿using Microsoft.Extensions.Logging;
using RSMatrix.Models;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RSMatrix.Http;
/// <summary>
/// Low level helper methods for Matrix operations
/// </summary>
internal static class MatrixHelper
{
    /// <summary>
    /// Fetches the well-known URI from the server
    /// This is a low level method, it is implicitly called by LoginAsync
    /// </summary>
    public static async Task<WellKnownUriResponse> FetchWellKnownUriAsync(HttpClientParameters parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        return await HttpClientHelper.SendAsync<WellKnownUriResponse>(parameters, "/.well-known/matrix/client",
            cancellationToken: cancellationToken,
            isExpectedError: ex => ex.StatusCode == System.Net.HttpStatusCode.NotFound).ConfigureAwait(false);
    }

    internal static Task<WellKnownSupportResponse> FetchWellKnownSupportAsync(HttpClientParameters parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return HttpClientHelper.SendAsync<WellKnownSupportResponse>(parameters, "/.well-known/matrix/support",
            cancellationToken: cancellationToken,
            isExpectedError: ex => ex.StatusCode == System.Net.HttpStatusCode.NotFound);
    }

    public static async Task<SpecVersionsResponse> FetchSupportedSpecVersionsAsync(HttpClientParameters parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return await HttpClientHelper.SendAsync<SpecVersionsResponse>(parameters, "/_matrix/client/versions",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static async Task<AuthFlowsResponse> FetchSupportedAuthFlowsAsync(HttpClientParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return await HttpClientHelper.SendAsync<AuthFlowsResponse>(parameters, "/_matrix/client/v3/login").ConfigureAwait(false);
    }

    /// <param name="deviceId">Null lets the server create a new device ID.</param>
    /// <param name="deviceDisplayName">Only used when the login creates a new device.</param>
    public static async Task<LoginResponse> PasswordLoginAsync(HttpClientParameters parameters, string userId, string password,
        string? deviceId, string? deviceDisplayName)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentException.ThrowIfNullOrEmpty(userId, nameof(userId));
        ArgumentException.ThrowIfNullOrEmpty(password, nameof(password));
        var request = new LoginRequest
        {
            Identifier = new Identifier
            {
                Type = "m.id.user",
                User = userId
            },
            Password = password,
            DeviceId = deviceId,
            InitialDeviceDisplayName = deviceDisplayName,
            Type = "m.login.password"
        };
        var content = JsonContent.Create(request, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        return await HttpClientHelper.SendAsync<LoginResponse>(parameters, "/_matrix/client/v3/login", HttpMethod.Post, content).ConfigureAwait(false);
    }

    /// <summary>Invalidates the access token and deletes its device.</summary>
    internal static Task LogoutAsync(HttpClientParameters parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return HttpClientHelper.SendAsync(parameters, "/_matrix/client/v3/logout", HttpMethod.Post, cancellationToken: cancellationToken);
    }

    internal static Task<DevicesResponse> GetDevicesAsync(HttpClientParameters parameters, CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync<DevicesResponse>(parameters, "/_matrix/client/v3/devices", cancellationToken: cancellationToken);

    internal static Task PutDeviceDisplayNameAsync(HttpClientParameters parameters, string deviceId, string displayName,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(parameters, DevicePath(deviceId), HttpMethod.Put,
            JsonContent.Create(new JsonObject { ["display_name"] = displayName }), cancellationToken);

    /// <param name="auth">The authentication object, or null for the first try.</param>
    internal static Task DeleteDeviceAsync(HttpClientParameters parameters, string deviceId, JsonObject? auth,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(parameters, DevicePath(deviceId), HttpMethod.Delete,
            JsonContent.Create(auth == null ? new JsonObject() : new JsonObject { ["auth"] = auth }), cancellationToken);

    private static string DevicePath(string deviceId) => $"/_matrix/client/v3/devices/{Uri.EscapeDataString(deviceId)}";

    /// <param name="auth">The authentication object, or null for the first try.</param>
    internal static Task ChangePasswordAsync(HttpClientParameters parameters, string newPassword, bool logoutDevices,
        JsonObject? auth, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["new_password"] = newPassword,
            ["logout_devices"] = logoutDevices,
        };
        if (auth != null)
            body["auth"] = auth;
        return HttpClientHelper.SendAsync(parameters, "/_matrix/client/v3/account/password", HttpMethod.Post,
            JsonContent.Create(body), cancellationToken);
    }

    internal static Task<ThreePidsResponse> GetThreePidsAsync(HttpClientParameters parameters, CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync<ThreePidsResponse>(parameters, "/_matrix/client/v3/account/3pid", cancellationToken: cancellationToken);

    internal static Task<RequestTokenResponse> RequestAddEmailTokenAsync(HttpClientParameters parameters, string email,
        string clientSecret, int sendAttempt, CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync<RequestTokenResponse>(parameters, "/_matrix/client/v3/account/3pid/email/requestToken",
            HttpMethod.Post, JsonContent.Create(new JsonObject
            {
                ["client_secret"] = clientSecret,
                ["email"] = email,
                ["send_attempt"] = sendAttempt,
            }), cancellationToken);

    internal static Task<RequestTokenResponse> RequestPasswordResetEmailTokenAsync(HttpClientParameters parameters, string email,
        string clientSecret, int sendAttempt, CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync<RequestTokenResponse>(parameters, "/_matrix/client/v3/account/password/email/requestToken",
            HttpMethod.Post, JsonContent.Create(new JsonObject
            {
                ["client_secret"] = clientSecret,
                ["email"] = email,
                ["send_attempt"] = sendAttempt,
            }), cancellationToken);

    /// <summary>Posts a verification code to a server-supplied <c>submit_url</c> without sending any bearer token.</summary>
    internal static Task<SubmitTokenResponse> SubmitValidationTokenAsync(HttpClientParameters parameters, Uri submitUrl,
        string sid, string clientSecret, string token, CancellationToken cancellationToken)
    {
        var anonymous = parameters with { BaseUri = "", BearerToken = null };
        return HttpClientHelper.SendAsync<SubmitTokenResponse>(anonymous, submitUrl.AbsoluteUri, HttpMethod.Post,
            JsonContent.Create(new JsonObject
            {
                ["sid"] = sid,
                ["client_secret"] = clientSecret,
                ["token"] = token,
            }), cancellationToken);
    }

    /// <param name="auth">The authentication object, or null for the first try.</param>
    internal static Task AddThreePidAsync(HttpClientParameters parameters, string sid, string clientSecret,
        JsonObject? auth, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["sid"] = sid,
            ["client_secret"] = clientSecret,
        };
        if (auth != null)
            body["auth"] = auth;
        return HttpClientHelper.SendAsync(parameters, "/_matrix/client/v3/account/3pid/add", HttpMethod.Post,
            JsonContent.Create(body), cancellationToken);
    }

    internal static Task DeleteThreePidAsync(HttpClientParameters parameters, string medium, string address,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(parameters, "/_matrix/client/v3/account/3pid/delete", HttpMethod.Post,
            JsonContent.Create(new JsonObject
            {
                ["medium"] = medium,
                ["address"] = address,
            }), cancellationToken);

    /// <param name="auth">The authentication object, or null for the first try.</param>
    internal static Task DeactivateAccountAsync(HttpClientParameters parameters, bool erase, JsonObject? auth,
        CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["erase"] = erase,
        };
        if (auth != null)
            body["auth"] = auth;
        return HttpClientHelper.SendAsync(parameters, "/_matrix/client/v3/account/deactivate", HttpMethod.Post,
            JsonContent.Create(body), cancellationToken);
    }

    internal static async Task<WhoAmIResponse> GetWhoAmIAsync(HttpClientParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return await HttpClientHelper.SendAsync<WhoAmIResponse>(parameters, "/_matrix/client/v3/account/whoami").ConfigureAwait(false);
    }

    public static async Task<CapabilitiesResponse> FetchCapabilitiesAsync(HttpClientParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return await HttpClientHelper.SendAsync<CapabilitiesResponse>(parameters, "/_matrix/client/v3/capabilities").ConfigureAwait(false);
    }

    public static Task<MediaConfigResponse> FetchMediaConfigAsync(HttpClientParameters parameters)
        => HttpClientHelper.SendAsync<MediaConfigResponse>(parameters, "/_matrix/client/v1/media/config");

    public static async Task<FilterResponse> PostFilterAsync(HttpClientParameters parameters, MatrixId user, Filter filter)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(user);
        if (user.Kind != IdKind.User)
            throw new ArgumentException("User must be a user ID", nameof(user));
        ArgumentNullException.ThrowIfNull(filter);
        var content = JsonContent.Create(filter, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        string path = $"/_matrix/client/v3/user/{Uri.EscapeDataString(user.Full)}/filter";
        return await HttpClientHelper.SendAsync<FilterResponse>(parameters, path, HttpMethod.Post, content).ConfigureAwait(false);
    }

    public static async Task<PresenceResponse> GetPresenceAsync(HttpClientParameters parameters, MatrixId user)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(user);
        string path = $"/_matrix/client/v3/presence/{Uri.EscapeDataString(user.Full)}/status";
        return await HttpClientHelper.SendAsync<PresenceResponse>(parameters, path).ConfigureAwait(false);
    }

    public static async Task<ProfileResponse> GetProfileAsync(HttpClientParameters parameters, MatrixId userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(userId);
        var path = $"/_matrix/client/v3/profile/{Uri.EscapeDataString(userId.Full)}";
        return await HttpClientHelper.SendAsync<ProfileResponse>(parameters, path, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <param name="key">A profile field like <c>displayname</c> or <c>avatar_url</c>.</param>
    public static async Task PutProfileFieldAsync(HttpClientParameters parameters, MatrixId userId, string key, string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(userId);
        var content = JsonContent.Create(new JsonObject { [key] = value });
        var path = $"/_matrix/client/v3/profile/{Uri.EscapeDataString(userId.Full)}/{Uri.EscapeDataString(key)}";
        await HttpClientHelper.SendAsync(parameters, path, HttpMethod.Put, content, cancellationToken).ConfigureAwait(false);
    }

    public static async Task DeleteProfileFieldAsync(HttpClientParameters parameters, MatrixId userId, string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(userId);
        var path = $"/_matrix/client/v3/profile/{Uri.EscapeDataString(userId.Full)}/{Uri.EscapeDataString(key)}";
        await HttpClientHelper.SendAsync(parameters, path, HttpMethod.Delete, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static async Task PutPresenceAsync(HttpClientParameters parameters, MatrixId userId, PresenceRequest presence,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(userId);
        ArgumentNullException.ThrowIfNull(presence);

        var content = JsonContent.Create(
            presence, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        string path = $"/_matrix/client/v3/presence/{Uri.EscapeDataString(userId.Full)}/status";
        await HttpClientHelper.SendAsync(parameters, path, HttpMethod.Put, content, cancellationToken).ConfigureAwait(false);
    }

    public static async Task PostReceiptAsync(HttpClientParameters parameters, MatrixId room, string eventId, string? threadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(room);
        ArgumentNullException.ThrowIfNull(eventId);
        var receipt = new ReceiptRequest { ThreadId = threadId };
        var content = JsonContent.Create(
            receipt, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        string path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(room.Full)}/receipt/m.read/{Uri.EscapeDataString(eventId)}";
        await HttpClientHelper.SendAsync(parameters, path, HttpMethod.Post, content, cancellationToken).ConfigureAwait(false);
    }

    public static async Task PostReadMarkersAsync(HttpClientParameters parameters, MatrixId room, string eventId, CancellationToken cancellationToken,
        bool includeRead = true)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(room);
        ArgumentNullException.ThrowIfNull(eventId);
        var request = new ReadMarkerRequest { FullyRead = eventId, Read = includeRead ? eventId : null };
        var content = JsonContent.Create(
            request, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        string path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(room.Full)}/read_markers";
        await HttpClientHelper.SendAsync(parameters, path, HttpMethod.Post, content, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<SyncResponse> GetSyncAsync(HttpClientParameters httpClientParameters, SyncParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(parameters, nameof(parameters));

        var path = HttpParameterHelper.AppendParameters("/_matrix/client/v3/sync", parameters.GetAsParameters());

        return await HttpClientHelper.SendAsync<SyncResponse>(httpClientParameters, path, HttpMethod.Get).ConfigureAwait(false);
    }

    /// <param name="timeout">How long the server shows the user as typing. Ignored when <paramref name="isTyping"/> is false.</param>
    internal static async Task PutTypingAsync(HttpClientParameters httpClientParameters, MatrixId roomId, MatrixId userId, bool isTyping,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentNullException.ThrowIfNull(userId, nameof(userId)); // UserId is provided here, but it only makes sense to provide the current user

        var typingRequest = new TypingRequest { Typing = isTyping, Timeout = isTyping ? (uint)timeout.TotalMilliseconds : null };
        var content = JsonContent.Create(
            typingRequest, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/typing/{Uri.EscapeDataString(userId.Full)}";
        await HttpClientHelper.SendAsync(httpClientParameters, path, HttpMethod.Put, content, cancellationToken).ConfigureAwait(false);
    }

    /// <param name="transactionId">Makes the request idempotent; a new one is made when null.</param>
    internal static async Task<EventIdResponse> PutRoomEventAsync(HttpClientParameters httpClientParameters, MatrixId roomId, string eventType, JsonObject content,
        string? transactionId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentException.ThrowIfNullOrEmpty(eventType, nameof(eventType));
        ArgumentNullException.ThrowIfNull(content, nameof(content));

        var txnId = transactionId ?? httpClientParameters.NextTransactionId();
        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/send/{Uri.EscapeDataString(eventType)}/{Uri.EscapeDataString(txnId)}";
        return await HttpClientHelper.SendAsync<EventIdResponse>(httpClientParameters, path, HttpMethod.Put, JsonContent.Create(content),
            cancellationToken).ConfigureAwait(false);
    }

    internal static Task<EventIdResponse> PutStateEventAsync(HttpClientParameters httpClientParameters, MatrixId roomId, string eventType,
        string stateKey, JsonObject content, CancellationToken cancellationToken)
    {
        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/state/{Uri.EscapeDataString(eventType)}/{Uri.EscapeDataString(stateKey)}";
        return HttpClientHelper.SendAsync<EventIdResponse>(httpClientParameters, path, HttpMethod.Put, JsonContent.Create(content),
            cancellationToken);
    }

    internal static async Task<EventIdResponse> PutRedactionAsync(HttpClientParameters httpClientParameters, MatrixId roomId, string eventId, string? reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentException.ThrowIfNullOrEmpty(eventId, nameof(eventId));

        var txnId = httpClientParameters.NextTransactionId();

        var request = new RedactionRequest { Reason = reason };
        var content = JsonContent.Create(
            request, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/redact/{Uri.EscapeDataString(eventId)}/{txnId}";
        return await HttpClientHelper.SendAsync<EventIdResponse>(httpClientParameters, path, HttpMethod.Put, content, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a room. Only rate-limited requests are retried: after a lost response the room may exist already, and a
    /// retry would create a second one.
    /// </summary>
    internal static Task<RoomIdResponse> PostCreateRoomAsync(HttpClientParameters httpClientParameters, JsonObject content,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync<RoomIdResponse>(httpClientParameters, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            JsonContent.Create(content), cancellationToken);

    internal static Task<RoomAliasesResponse> GetLocalAliasesAsync(HttpClientParameters httpClientParameters, MatrixId roomId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/aliases";
        return HttpClientHelper.SendAsync<RoomAliasesResponse>(httpClientParameters, path, cancellationToken: cancellationToken);
    }

    internal static Task PutRoomAliasAsync(HttpClientParameters httpClientParameters, MatrixId alias, MatrixId roomId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(alias, nameof(alias));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        var path = $"/_matrix/client/v3/directory/room/{Uri.EscapeDataString(alias.Full)}";
        return HttpClientHelper.SendAsync(httpClientParameters, path, HttpMethod.Put,
            JsonContent.Create(new JsonObject { ["room_id"] = roomId.Full }), cancellationToken);
    }

    internal static Task DeleteRoomAliasAsync(HttpClientParameters httpClientParameters, MatrixId alias,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(alias, nameof(alias));
        var path = $"/_matrix/client/v3/directory/room/{Uri.EscapeDataString(alias.Full)}";
        return HttpClientHelper.SendAsync(httpClientParameters, path, HttpMethod.Delete, cancellationToken: cancellationToken);
    }

    internal static Task<DirectoryVisibilityResponse> GetDirectoryVisibilityAsync(HttpClientParameters httpClientParameters,
        MatrixId roomId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        var path = $"/_matrix/client/v3/directory/list/room/{Uri.EscapeDataString(roomId.Full)}";
        return HttpClientHelper.SendAsync<DirectoryVisibilityResponse>(httpClientParameters, path, cancellationToken: cancellationToken);
    }

    internal static Task PutDirectoryVisibilityAsync(HttpClientParameters httpClientParameters, MatrixId roomId, bool isPublic,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        var path = $"/_matrix/client/v3/directory/list/room/{Uri.EscapeDataString(roomId.Full)}";
        return HttpClientHelper.SendAsync(httpClientParameters, path, HttpMethod.Put,
            JsonContent.Create(new JsonObject { ["visibility"] = isPublic ? "public" : "private" }), cancellationToken);
    }

    internal static Task<UpgradeRoomResponse> PostUpgradeRoomAsync(HttpClientParameters httpClientParameters, MatrixId roomId,
        string newVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentException.ThrowIfNullOrWhiteSpace(newVersion);
        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/upgrade";
        return HttpClientHelper.SendAsync<UpgradeRoomResponse>(httpClientParameters, path, HttpMethod.Post,
            JsonContent.Create(new JsonObject { ["new_version"] = newVersion }), cancellationToken);
    }

    /// <summary>Reads the user's account data of a type, or null if there is none.</summary>
    internal static async Task<JsonElement?> GetAccountDataAsync(HttpClientParameters httpClientParameters, MatrixId userId, string type,
        CancellationToken cancellationToken)
    {
        try
        {
            return await HttpClientHelper.SendAsync<JsonElement>(httpClientParameters, AccountDataPath(userId, type), HttpMethod.Get,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_NOT_FOUND")
        {
            return null;
        }
    }

    internal static Task PutAccountDataAsync(HttpClientParameters httpClientParameters, MatrixId userId, string type, JsonObject content,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(httpClientParameters, AccountDataPath(userId, type), HttpMethod.Put, JsonContent.Create(content),
            cancellationToken);

    internal static Task PutRoomTagAsync(HttpClientParameters httpClientParameters, MatrixId userId, MatrixId roomId, string tag,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(httpClientParameters, RoomTagPath(userId, roomId, tag), HttpMethod.Put,
            JsonContent.Create(new JsonObject()), cancellationToken);

    internal static Task DeleteRoomTagAsync(HttpClientParameters httpClientParameters, MatrixId userId, MatrixId roomId, string tag,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(httpClientParameters, RoomTagPath(userId, roomId, tag), HttpMethod.Delete,
            cancellationToken: cancellationToken);

    private static string RoomTagPath(MatrixId userId, MatrixId roomId, string tag)
        => $"/_matrix/client/v3/user/{Uri.EscapeDataString(userId.Full)}/rooms/{Uri.EscapeDataString(roomId.Full)}/tags/{Uri.EscapeDataString(tag)}";

    /// <summary>Creates or replaces one of the user's push rules. A new rule becomes the most important of its kind.</summary>
    internal static Task PutPushRuleAsync(HttpClientParameters httpClientParameters, string kind, string ruleId, JsonObject rule,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(httpClientParameters, PushRulePath(kind, ruleId), HttpMethod.Put, JsonContent.Create(rule),
            cancellationToken);

    /// <summary>Deletes one of the user's push rules. A rule that is gone already counts as deleted.</summary>
    internal static async Task DeletePushRuleAsync(HttpClientParameters httpClientParameters, string kind, string ruleId,
        CancellationToken cancellationToken)
    {
        try
        {
            await HttpClientHelper.SendAsync(httpClientParameters, PushRulePath(kind, ruleId), HttpMethod.Delete,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_NOT_FOUND")
        {
        }
    }

    internal static Task PutPushRuleEnabledAsync(HttpClientParameters httpClientParameters, string kind, string ruleId, bool enabled,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(httpClientParameters, PushRulePath(kind, ruleId) + "/enabled", HttpMethod.Put,
            JsonContent.Create(new JsonObject { ["enabled"] = enabled }), cancellationToken);

    internal static Task PutPushRuleActionsAsync(HttpClientParameters httpClientParameters, string kind, string ruleId, JsonArray actions,
        CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(httpClientParameters, PushRulePath(kind, ruleId) + "/actions", HttpMethod.Put,
            JsonContent.Create(new JsonObject { ["actions"] = actions }), cancellationToken);

    private static string PushRulePath(string kind, string ruleId)
        => $"/_matrix/client/v3/pushrules/global/{kind}/{Uri.EscapeDataString(ruleId)}";

    private static string AccountDataPath(MatrixId userId, string type)
        => $"/_matrix/client/v3/user/{Uri.EscapeDataString(userId.Full)}/account_data/{Uri.EscapeDataString(type)}";

    /// <param name="via">Servers to join through, for a room the user's server isn't in yet.</param>
    internal static async Task<RoomIdResponse> PostJoinRoomAsync(HttpClientParameters httpClientParameters, MatrixId roomIdOrAlias,
        IReadOnlyList<string>? via = null, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomIdOrAlias, nameof(roomIdOrAlias));

        var query = via is { Count: > 0 } ? "?" + string.Join("&", via.Select(server => $"via={Uri.EscapeDataString(server)}")) : "";
        var path = $"/_matrix/client/v3/join/{Uri.EscapeDataString(roomIdOrAlias.Full)}{query}";
        return await HttpClientHelper.SendAsync<RoomIdResponse>(httpClientParameters, path, HttpMethod.Post, MembershipChangeContent(reason),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<RoomIdResponse> PostKnockRoomAsync(HttpClientParameters httpClientParameters, MatrixId roomIdOrAlias,
        IReadOnlyList<string>? via = null, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomIdOrAlias, nameof(roomIdOrAlias));

        var query = via is { Count: > 0 } ? "?" + string.Join("&", via.Select(server => $"via={Uri.EscapeDataString(server)}")) : "";
        var path = $"/_matrix/client/v3/knock/{Uri.EscapeDataString(roomIdOrAlias.Full)}{query}";
        return await HttpClientHelper.SendAsync<RoomIdResponse>(httpClientParameters, path, HttpMethod.Post, MembershipChangeContent(reason),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<RoomSummaryResponse> GetRoomSummaryAsync(HttpClientParameters httpClientParameters, MatrixId roomIdOrAlias,
        IReadOnlyList<string>? via = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomIdOrAlias, nameof(roomIdOrAlias));

        var query = via is { Count: > 0 } ? "?" + string.Join("&", via.Select(server => $"via={Uri.EscapeDataString(server)}")) : "";
        var path = $"/_matrix/client/v1/room_summary/{Uri.EscapeDataString(roomIdOrAlias.Full)}{query}";
        return await HttpClientHelper.SendAsync<RoomSummaryResponse>(httpClientParameters, path, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<PublicRoomsResponse> PostPublicRoomsAsync(HttpClientParameters httpClientParameters, JsonObject request,
        string? server = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(request, nameof(request));

        var path = "/_matrix/client/v3/publicRooms";
        if (!string.IsNullOrWhiteSpace(server))
            path += $"?server={Uri.EscapeDataString(server)}";
        return await HttpClientHelper.SendAsync<PublicRoomsResponse>(httpClientParameters, path, HttpMethod.Post,
            JsonContent.Create(request), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<SpaceHierarchyResponse> GetSpaceHierarchyAsync(HttpClientParameters httpClientParameters, MatrixId spaceId,
        int? maxDepth = null, bool suggestedOnly = false, int? limit = null, string? from = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(spaceId, nameof(spaceId));

        var query = new List<string>();
        if (suggestedOnly)
            query.Add("suggested_only=true");
        if (limit.HasValue)
            query.Add($"limit={limit.Value}");
        if (maxDepth.HasValue)
            query.Add($"max_depth={maxDepth.Value}");
        if (!string.IsNullOrEmpty(from))
            query.Add($"from={Uri.EscapeDataString(from)}");
        var path = $"/_matrix/client/v1/rooms/{Uri.EscapeDataString(spaceId.Full)}/hierarchy";
        if (query.Count > 0)
            path += "?" + string.Join("&", query);
        return await HttpClientHelper.SendAsync<SpaceHierarchyResponse>(httpClientParameters, path, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<ThreadsResponse> GetThreadsAsync(HttpClientParameters httpClientParameters, MatrixId roomId,
        bool participatedOnly, int limit, string? from, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));

        var query = new List<string> { $"limit={limit}" };
        if (participatedOnly)
            query.Add("include=participated");
        if (!string.IsNullOrEmpty(from))
            query.Add($"from={Uri.EscapeDataString(from)}");
        var path = $"/_matrix/client/v1/rooms/{Uri.EscapeDataString(roomId.Full)}/threads?{string.Join("&", query)}";
        return await HttpClientHelper.SendAsync<ThreadsResponse>(httpClientParameters, path, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Changes another user's membership in a room.</summary>
    /// <param name="action">The endpoint: invite, kick, ban or unban.</param>
    internal static Task PostMembershipActionAsync(HttpClientParameters httpClientParameters, MatrixId roomId, string action,
        MatrixId userId, string? reason, CancellationToken cancellationToken)
    {
        var content = new JsonObject { ["user_id"] = userId.Full };
        if (reason != null)
            content["reason"] = reason;
        return HttpClientHelper.SendAsync(httpClientParameters, $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/{action}",
            HttpMethod.Post, JsonContent.Create(content), cancellationToken: cancellationToken);
    }

    /// <summary>Leaves a room, which also rejects an invite or withdraws a knock.</summary>
    internal static async Task PostLeaveRoomAsync(HttpClientParameters httpClientParameters, MatrixId roomId, string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));

        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/leave";
        await HttpClientHelper.SendAsync<JsonElement>(httpClientParameters, path, HttpMethod.Post, MembershipChangeContent(reason),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Forgets a room the user left, so the server can delete it once every member forgot it.</summary>
    internal static Task PostForgetRoomAsync(HttpClientParameters httpClientParameters, MatrixId roomId, CancellationToken cancellationToken)
        => HttpClientHelper.SendAsync(httpClientParameters, $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/forget",
            HttpMethod.Post, JsonContent.Create(new JsonObject()), cancellationToken: cancellationToken);

    private static JsonContent MembershipChangeContent(string? reason) => JsonContent.Create(
        new MembershipChangeRequest { Reason = reason },
        options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

    internal static async Task<RoomMessagesResponse> GetMessagesAsync(HttpClientParameters httpClientParameters, MatrixId roomId, MessagesParameters parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentNullException.ThrowIfNull(parameters, nameof(parameters));

        var path = HttpParameterHelper.AppendParameters(
            $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/messages",
            parameters.GetAsParameters());

        return await HttpClientHelper.SendAsync<RoomMessagesResponse>(httpClientParameters, path, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The room's members, without the ones who left.</summary>
    internal static async Task<RoomMembersResponse> GetMembersAsync(HttpClientParameters httpClientParameters, MatrixId roomId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));

        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/members?not_membership=leave";
        return await HttpClientHelper.SendAsync<RoomMembersResponse>(httpClientParameters, path, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The room's members with a specific membership (like "knock").</summary>
    internal static async Task<RoomMembersResponse> GetMembersByMembershipAsync(HttpClientParameters httpClientParameters, MatrixId roomId,
        string membership, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));

        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/members?membership={Uri.EscapeDataString(membership)}";
        return await HttpClientHelper.SendAsync<RoomMembersResponse>(httpClientParameters, path, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<EventContextResponse> GetEventContextAsync(HttpClientParameters httpClientParameters, MatrixId roomId, string eventId, int limit,
        CancellationToken cancellationToken = default, string? filter = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentException.ThrowIfNullOrEmpty(eventId, nameof(eventId));

        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/context/{Uri.EscapeDataString(eventId)}?limit={limit}";
        if (filter != null)
            path += $"&filter={Uri.EscapeDataString(filter)}";
        return await HttpClientHelper.SendAsync<EventContextResponse>(httpClientParameters, path, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<SearchResponse> SearchAsync(HttpClientParameters httpClientParameters, SearchRequest request, string? nextBatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(request, nameof(request));

        var path = "/_matrix/client/v3/search";
        if (nextBatch != null)
            path += $"?next_batch={Uri.EscapeDataString(nextBatch)}";
        var content = JsonContent.Create(request, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        return await HttpClientHelper.SendAsync<SearchResponse>(httpClientParameters, path, HttpMethod.Post, content, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static Task<RoomEvent> GetRoomEventAsync(HttpClientParameters httpClientParameters, MatrixId roomId, string eventId,
        CancellationToken cancellationToken = default)
        => GetRoomEventAsync<RoomEvent>(httpClientParameters, roomId, eventId, cancellationToken);

    /// <typeparam name="T">A model, or <see cref="JsonElement"/> for the event as the server sent it.</typeparam>
    internal static async Task<T> GetRoomEventAsync<T>(HttpClientParameters httpClientParameters, MatrixId roomId, string eventId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentException.ThrowIfNullOrEmpty(eventId, nameof(eventId));

        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId.Full)}/event/{Uri.EscapeDataString(eventId)}";
        return await HttpClientHelper.SendAsync<T>(httpClientParameters, path, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Events that relate to an event with the given relation type, newest first.</summary>
    internal static async Task<RelationsResponse> GetRelationsAsync(HttpClientParameters httpClientParameters, MatrixId roomId, string eventId, string relType,
        string? from, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClientParameters, nameof(httpClientParameters));
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentException.ThrowIfNullOrEmpty(eventId, nameof(eventId));

        var path = $"/_matrix/client/v1/rooms/{Uri.EscapeDataString(roomId.Full)}/relations/{Uri.EscapeDataString(eventId)}/{Uri.EscapeDataString(relType)}?dir=b&limit={limit}";
        if (from != null)
            path += $"&from={Uri.EscapeDataString(from)}";
        return await HttpClientHelper.SendAsync<RelationsResponse>(httpClientParameters, path, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
