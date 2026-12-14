using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using RSMatrix.Http;

namespace RSMatrix.Models;

/// <summary>
/// Which of a room's messages notify the user. Stored as push rules in the user's account, the same way Element and
/// Element X store them, so all their apps and devices share it.
/// </summary>
public enum RoomNotificationMode
{
    /// <summary>The room has no setting of its own and follows the account's default, see <see cref="Room.DefaultNotificationMode"/>.</summary>
    Default,

    /// <summary>Every message notifies, with a sound.</summary>
    AllMessages,

    /// <summary>Only messages that mention the user notify, and keywords the user set up in other apps.</summary>
    MentionsOnly,

    /// <summary>Nothing from the room notifies, mentions included.</summary>
    Mute,
}

/// <summary>
/// The user's notification settings for the whole account, from their push rules. The server applies them to
/// <see cref="Room.NotificationCount"/> and to pushes to phones; how an app alerts the user is up to the app. Changes,
/// also those from other apps, come as <see cref="NotificationSettingsChanged"/>.
/// </summary>
public sealed class NotificationSettings
{
    private readonly MatrixClient _client;

    internal NotificationSettings(MatrixClient client) => _client = client;

    /// <summary>
    /// False when the user turned off notifications for the account (the master push rule): on all devices, and the server
    /// counts no notifications then.
    /// </summary>
    public bool Enabled => !_client.PushRules.IsMasterEnabled;

    /// <summary>Whether messages from bots (notices) notify like other messages. Off by default.</summary>
    public bool BotMessagesNotify => _client.PushRules.BotMessagesNotify;

    /// <summary>
    /// Users whose messages stay visible without notifying, counting as unread or triggering mentions, on all devices.
    /// Stored as override push rules on the sender.
    /// </summary>
    public IReadOnlySet<MatrixId> MutedUsers => _client.PushRules.MutedUserIds;

    /// <summary>Turns notifications for the account on or off. Returns once the sync has the change.</summary>
    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (Enabled == enabled)
            return;
        await MatrixHelper.PutPushRuleEnabledAsync(_client.HttpClientParameters, "override", PushRules.MasterRuleId, !enabled,
            cancellationToken).ConfigureAwait(false);
        await _client.WaitForSyncAsync(() => Enabled == enabled, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets whether messages from bots notify like other messages. Returns once the sync has the change.</summary>
    public async Task SetBotMessagesNotifyAsync(bool notify, CancellationToken cancellationToken = default)
    {
        if (BotMessagesNotify == notify)
            return;
        var parameters = _client.HttpClientParameters;
        // Element's "noisy" setting keeps the rule enabled with actions that notify; those go back to none.
        if (!notify && _client.PushRules.Find("override", PushRules.SuppressNoticesRuleId) is { Notifies: true })
            await MatrixHelper.PutPushRuleActionsAsync(parameters, "override", PushRules.SuppressNoticesRuleId, [], cancellationToken)
                .ConfigureAwait(false);
        await MatrixHelper.PutPushRuleEnabledAsync(parameters, "override", PushRules.SuppressNoticesRuleId, !notify, cancellationToken)
            .ConfigureAwait(false);
        await _client.WaitForSyncAsync(() => BotMessagesNotify == notify, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops messages from <paramref name="userId"/> from notifying, counting as unread or triggering mentions on all
    /// devices, while keeping their messages visible. Returns once the sync has the change.
    /// </summary>
    public async Task MuteUserAsync(MatrixId userId, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        if (_client.CurrentUser?.UserId.Equals(userId) == true)
            throw new ArgumentException("Users can't mute themselves.", nameof(userId));
        var oldRules = _client.PushRules.GetSenderMuteRules(userId.Full).ToList();
        if (_client.PushRules.HasOverrideSenderMute(userId.Full) && oldRules.All(rule => rule == ("override", userId.Full)))
            return;
        var parameters = _client.HttpClientParameters;
        var rule = new JsonObject
        {
            ["conditions"] = new JsonArray(new JsonObject { ["kind"] = "event_match", ["key"] = "sender", ["pattern"] = userId.Full }),
            ["actions"] = new JsonArray(),
        };
        await MatrixHelper.PutPushRuleAsync(parameters, "override", userId.Full, rule, cancellationToken).ConfigureAwait(false);
        if (_client.PushRules.Find("override", userId.Full) is { IsEnabled: false })
            await MatrixHelper.PutPushRuleEnabledAsync(parameters, "override", userId.Full, true, cancellationToken).ConfigureAwait(false);
        foreach (var (kind, ruleId) in oldRules.Where(old => old != ("override", userId.Full)))
            await MatrixHelper.DeletePushRuleAsync(parameters, kind, ruleId, cancellationToken).ConfigureAwait(false);
        await _client.WaitForSyncAsync(() => _client.PushRules.HasOverrideSenderMute(userId.Full), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lets messages from <paramref name="userId"/> notify again. Returns once the sync has the change.</summary>
    public async Task UnmuteUserAsync(MatrixId userId, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        var oldRules = _client.PushRules.GetSenderMuteRules(userId.Full).ToList();
        if (oldRules.Count == 0)
            return;
        var parameters = _client.HttpClientParameters;
        foreach (var (kind, ruleId) in oldRules)
            await MatrixHelper.DeletePushRuleAsync(parameters, kind, ruleId, cancellationToken).ConfigureAwait(false);
        await _client.WaitForSyncAsync(() => !MutedUsers.Contains(userId), cancellationToken).ConfigureAwait(false);
    }
}

/// <param name="RoomId">The room matched by a rule whose only condition is on room_id, or null.</param>
/// <param name="SenderId">The sender matched by a rule whose only condition is on sender, or null.</param>
internal sealed record PushRule(string Id, bool IsEnabled, bool Notifies, string? RoomId = null, string? SenderId = null, int ConditionCount = 0);

/// <summary>
/// The user's push rules from the m.push_rules account data, as far as the notification settings need them. A rule the
/// server didn't send counts as the spec's server default.
/// </summary>
internal sealed class PushRules
{
    internal const string MasterRuleId = ".m.rule.master";
    internal const string SuppressNoticesRuleId = ".m.rule.suppress_notices";

    private readonly ImmutableDictionary<string, ImmutableArray<PushRule>> _rulesByKind;

    private PushRules(ImmutableDictionary<string, ImmutableArray<PushRule>> rulesByKind)
    {
        _rulesByKind = rulesByKind;
        MutedUserIds = ReadMutedUsers();
    }

    public static PushRules Empty { get; } = new(ImmutableDictionary<string, ImmutableArray<PushRule>>.Empty);

    public ImmutableHashSet<MatrixId> MutedUserIds { get; }

    /// <summary>Reads the content of m.push_rules. Rules it can't read are skipped.</summary>
    public static PushRules Read(JsonElement? content)
    {
        var rulesByKind = ImmutableDictionary.CreateBuilder<string, ImmutableArray<PushRule>>(StringComparer.Ordinal);
        if (content is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("global", out var global) &&
            global.ValueKind == JsonValueKind.Object)
        {
            foreach (var kind in global.EnumerateObject())
            {
                if (kind.Value.ValueKind == JsonValueKind.Array)
                    rulesByKind[kind.Name] = [.. kind.Value.EnumerateArray().Select(ReadRule).OfType<PushRule>()];
            }
        }
        return new PushRules(rulesByKind.ToImmutable());
    }

    private static PushRule? ReadRule(JsonElement rule)
    {
        if (rule.ValueKind != JsonValueKind.Object || !rule.TryGetProperty("rule_id", out var id) || id.ValueKind != JsonValueKind.String)
            return null;
        var isEnabled = !rule.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False;
        var notifies = rule.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array &&
            actions.EnumerateArray().Any(action => action.ValueKind == JsonValueKind.String && action.GetString() == "notify");
        string? roomId = null;
        string? senderId = null;
        var conditionCount = 0;
        if (rule.TryGetProperty("conditions", out var conditions) && conditions.ValueKind == JsonValueKind.Array)
        {
            var list = conditions.EnumerateArray().ToList();
            conditionCount = list.Count;
            if (list.Count == 1)
            {
                roomId = ReadPropertyCondition(list[0], "room_id");
                senderId = ReadPropertyCondition(list[0], "sender");
            }
        }
        return new PushRule(id.GetString()!, isEnabled, notifies, roomId, senderId, conditionCount);
    }

    private static string? ReadPropertyCondition(JsonElement condition, string propertyKey)
    {
        if (condition.ValueKind != JsonValueKind.Object ||
            !condition.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
            !condition.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String || key.GetString() != propertyKey)
            return null;
        return kind.GetString() switch
        {
            "event_match" when condition.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.String
                => pattern.GetString(),
            "event_property_is" when condition.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String
                => value.GetString(),
            _ => null,
        };
    }

    private ImmutableHashSet<MatrixId> ReadMutedUsers()
    {
        var ids = ImmutableHashSet.CreateBuilder<MatrixId>();
        foreach (var rule in Rules("override"))
        {
            if (rule.IsEnabled && !rule.Notifies && rule.SenderId is { } sender && UserId.TryParse(sender, out var userId) && userId != null)
                ids.Add(userId);
        }
        foreach (var rule in Rules("sender"))
        {
            if (rule.IsEnabled && !rule.Notifies && UserId.TryParse(rule.Id, out var userId) && userId != null)
                ids.Add(userId);
        }
        return ids.ToImmutable();
    }

    public bool HasOverrideSenderMute(string userId)
        => Rules("override").Any(rule => rule.IsEnabled && !rule.Notifies && rule.SenderId == userId);

    /// <summary>The rules that mute a user: sender-only override rules and the sender rule.</summary>
    public IEnumerable<(string Kind, string RuleId)> GetSenderMuteRules(string userId)
    {
        foreach (var rule in Rules("override").Where(rule => rule.Id == userId || (!rule.Notifies && rule.SenderId == userId)))
            yield return ("override", rule.Id);
        if (Find("sender", userId) is { Notifies: false })
            yield return ("sender", userId);
    }

    private ImmutableArray<PushRule> Rules(string kind) => _rulesByKind.GetValueOrDefault(kind, []);

    public PushRule? Find(string kind, string ruleId) => Rules(kind).FirstOrDefault(rule => rule.Id == ruleId);

    /// <summary>Off by default.</summary>
    public bool IsMasterEnabled => Find("override", MasterRuleId)?.IsEnabled ?? false;

    /// <summary>The rule that suppresses notices is enabled without notifying by default.</summary>
    public bool BotMessagesNotify => Find("override", SuppressNoticesRuleId) is { } rule && (!rule.IsEnabled || rule.Notifies);

    /// <summary>Read like matrix-rust-sdk does, so the result matches Element X.</summary>
    public RoomNotificationMode GetRoomMode(string roomId)
    {
        if (Rules("override").Any(rule => rule.IsEnabled && !rule.Notifies && rule.RoomId == roomId))
            return RoomNotificationMode.Mute;
        if (Find("room", roomId) is { IsEnabled: true } roomRule)
            return roomRule.Notifies ? RoomNotificationMode.AllMessages : RoomNotificationMode.MentionsOnly;
        return RoomNotificationMode.Default;
    }

    /// <summary>
    /// What <see cref="RoomNotificationMode.Default"/> means for a room: the server default rule for its kind of room
    /// notifies (<see cref="RoomNotificationMode.AllMessages"/>), or not (<see cref="RoomNotificationMode.MentionsOnly"/>).
    /// </summary>
    public RoomNotificationMode GetDefaultMode(bool isEncrypted, bool isOneToOne)
    {
        var ruleId = (isEncrypted, isOneToOne) switch
        {
            (true, true) => ".m.rule.encrypted_room_one_to_one",
            (true, false) => ".m.rule.encrypted",
            (false, true) => ".m.rule.room_one_to_one",
            (false, false) => ".m.rule.message",
        };
        var notifies = Find("underride", ruleId) is not { } rule || (rule.IsEnabled && rule.Notifies);
        return notifies ? RoomNotificationMode.AllMessages : RoomNotificationMode.MentionsOnly;
    }

    /// <summary>The rules that set a room's mode: single-condition overrides and underrides for the room, and its room rule.</summary>
    public IEnumerable<(string Kind, string RuleId)> GetRoomRules(string roomId)
    {
        foreach (var kind in new[] { "override", "underride" })
        {
            foreach (var rule in Rules(kind).Where(rule => rule.RoomId == roomId || (rule.Id == roomId && rule.ConditionCount <= 1)))
                yield return (kind, rule.Id);
        }
        if (Find("room", roomId) != null)
            yield return ("room", roomId);
    }

    /// <summary>Writes the rule that gives a room its mode and deletes the room's other rules.</summary>
    public static async Task SetRoomModeAsync(MatrixClient client, string roomId, RoomNotificationMode mode, CancellationToken cancellationToken)
    {
        var parameters = client.HttpClientParameters;
        var oldRules = client.PushRules.GetRoomRules(roomId).ToList();
        var (newKind, newRule) = mode switch
        {
            RoomNotificationMode.AllMessages => ("room", new JsonObject
            {
                ["actions"] = new JsonArray("notify", new JsonObject { ["set_tweak"] = "sound", ["value"] = "default" }),
            }),
            RoomNotificationMode.MentionsOnly => ("room", new JsonObject { ["actions"] = new JsonArray() }),
            RoomNotificationMode.Mute => ("override", new JsonObject
            {
                ["conditions"] = new JsonArray(new JsonObject { ["kind"] = "event_match", ["key"] = "room_id", ["pattern"] = roomId }),
                ["actions"] = new JsonArray(),
            }),
            _ => ((string?)null, (JsonObject?)null),
        };
        if (newKind != null && newRule != null)
        {
            await MatrixHelper.PutPushRuleAsync(parameters, newKind, roomId, newRule, cancellationToken).ConfigureAwait(false);
            if (client.PushRules.Find(newKind, roomId) is { IsEnabled: false })
                await MatrixHelper.PutPushRuleEnabledAsync(parameters, newKind, roomId, true, cancellationToken).ConfigureAwait(false);
        }
        foreach (var (kind, ruleId) in oldRules.Where(old => old != (newKind, roomId)))
            await MatrixHelper.DeletePushRuleAsync(parameters, kind, ruleId, cancellationToken).ConfigureAwait(false);
    }
}
