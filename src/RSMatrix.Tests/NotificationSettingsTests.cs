using RSMatrix.Models;

namespace RSMatrix.Tests;

public class NotificationSettingsTests
{
    private const string RoomId = "!room:example.org";
    private const string Rules = "/_matrix/client/v3/pushrules/global/";

    private static string Sync(string? globalRules)
    {
        var accountData = globalRules == null ? "" :
            $"\"account_data\":{{\"events\":[{{\"type\":\"m.push_rules\",\"content\":{{\"global\":{globalRules}}}}}]}},";
        return "{\"next_batch\":\"next\"," + accountData + "\"rooms\":{\"join\":{\"" + RoomId + "\":{}}}}";
    }

    private static string Override(string ruleId, bool enabled, string actions, string? roomId = null)
    {
        var conditions = roomId == null ? "[]" : $"[{{\"kind\":\"event_match\",\"key\":\"room_id\",\"pattern\":\"{roomId}\"}}]";
        return $"{{\"rule_id\":\"{ruleId}\",\"default\":{(ruleId.StartsWith('.') ? "true" : "false")},\"enabled\":{(enabled ? "true" : "false")},\"conditions\":{conditions},\"actions\":{actions}}}";
    }

    private static string RoomRule(string roomId, string actions)
        => $"{{\"rule_id\":\"{roomId}\",\"default\":false,\"enabled\":true,\"actions\":{actions}}}";

    private static string Underride(string ruleId, bool enabled, string actions)
        => $"{{\"rule_id\":\"{ruleId}\",\"default\":true,\"enabled\":{(enabled ? "true" : "false")},\"conditions\":[],\"actions\":{actions}}}";

    private static string ServerDefaults(string overrides = "", string rooms = "", string underrides = "")
    {
        var master = Override(".m.rule.master", false, "[]");
        var notices = Override(".m.rule.suppress_notices", true, "[]");
        var defaultUnderrides = string.Join(",",
            Underride(".m.rule.room_one_to_one", true, """["notify",{"set_tweak":"sound","value":"default"}]"""),
            Underride(".m.rule.message", true, """["notify"]"""));
        return $"{{\"override\":[{string.Join(",", new[] { master, notices, overrides }.Where(r => r.Length > 0))}]," +
               $"\"room\":[{rooms}],\"underride\":[{(underrides.Length > 0 ? underrides : defaultUnderrides)}]}}";
    }

    [Test]
    public async Task WithoutPushRules_TheServerDefaultsApply()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(null));

        await Assert.That(context.Client.NotificationSettings.Enabled).IsTrue();
        await Assert.That(context.Client.NotificationSettings.BotMessagesNotify).IsFalse();
        await Assert.That(context.Room().NotificationMode).IsEqualTo(RoomNotificationMode.Default);
        await Assert.That(context.Room().DefaultNotificationMode).IsEqualTo(RoomNotificationMode.AllMessages);
    }

    [Test]
    public async Task FirstSync_ReadsTheSettings_WithoutUpdates()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(ServerDefaults()));

        await Assert.That(context.ReadUpdates().Select(u => u.Value).OfType<NotificationSettingsChanged>()).IsEmpty();
        await Assert.That(context.Client.NotificationSettings.Enabled).IsTrue();
        await Assert.That(context.Client.NotificationSettings.BotMessagesNotify).IsFalse();
        await Assert.That(context.Room().NotificationMode).IsEqualTo(RoomNotificationMode.Default);
    }

    [Test]
    public async Task RoomModes_AreReadLikeElementWritesThem()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(ServerDefaults(
            overrides: Override("!muted:example.org", true, "[]", "!muted:example.org"),
            rooms: string.Join(",",
                RoomRule("!all:example.org", """["notify",{"set_tweak":"sound","value":"default"}]"""),
                RoomRule("!mentions:example.org", "[]")))));

        await Assert.That(context.Room("!muted:example.org").NotificationMode).IsEqualTo(RoomNotificationMode.Mute);
        await Assert.That(context.Room("!all:example.org").NotificationMode).IsEqualTo(RoomNotificationMode.AllMessages);
        await Assert.That(context.Room("!mentions:example.org").NotificationMode).IsEqualTo(RoomNotificationMode.MentionsOnly);
        await Assert.That(context.Room().NotificationMode).IsEqualTo(RoomNotificationMode.Default);
    }

    [Test]
    public async Task DefaultMode_FollowsTheUnderrideRuleForTheKindOfRoom()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(ServerDefaults(underrides: string.Join(",",
            Underride(".m.rule.room_one_to_one", true, """["notify",{"set_tweak":"sound","value":"default"}]"""),
            Underride(".m.rule.message", true, "[]")))));
        var room = context.Room();

        await Assert.That(room.DefaultNotificationMode).IsEqualTo(RoomNotificationMode.MentionsOnly);
        room.JoinedMemberCount = 2;
        await Assert.That(room.DefaultNotificationMode).IsEqualTo(RoomNotificationMode.AllMessages);
    }

    [Test]
    public async Task AccountSwitch_AndBotMessages_FollowTheirRules()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(ServerDefaults()));

        await context.Process(Sync($"{{\"override\":[{Override(".m.rule.master", true, "[]")},{Override(".m.rule.suppress_notices", false, "[]")}]}}"));

        await Assert.That(context.Client.NotificationSettings.Enabled).IsFalse();
        await Assert.That(context.Client.NotificationSettings.BotMessagesNotify).IsTrue();
        await Assert.That(context.ReadUpdates().Select(u => u.Value).OfType<NotificationSettingsChanged>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task NoisyBotMessages_Notify()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync($"{{\"override\":[{Override(".m.rule.suppress_notices", true, """["notify",{"set_tweak":"sound","value":"default"}]""")}]}}"));

        await Assert.That(context.Client.NotificationSettings.BotMessagesNotify).IsTrue();
    }

    [Test]
    public async Task SetNotificationMode_WritesTheNewRule_DeletesTheOldOne_AndReturnsOnceSynced()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        await context.Process(Sync(ServerDefaults(rooms: RoomRule(RoomId, "[]"))));
        var room = context.Room();

        var setting = room.SetNotificationModeAsync(RoomNotificationMode.Mute);
        await WaitUntil(() => context.Requests.Count == 2);
        await Assert.That(setting.IsCompleted).IsFalse();
        await context.Process(Sync(ServerDefaults(overrides: Override(RoomId, true, "[]", RoomId))));
        await setting;

        await Assert.That(context.Requests.Select(r => (r.Path, r.Body)).ToList()).IsEquivalentTo(new[]
        {
            (Rules + "override/%21room%3Aexample.org",
                """{"conditions":[{"kind":"event_match","key":"room_id","pattern":"!room:example.org"}],"actions":[]}"""),
            (Rules + "room/%21room%3Aexample.org", ""),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.NotificationMode).IsEqualTo(RoomNotificationMode.Mute);
    }

    [Test]
    public async Task SetNotificationMode_AllMessages_AsksForASound()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        await context.Process(Sync(ServerDefaults()));

        var setting = context.Room().SetNotificationModeAsync(RoomNotificationMode.AllMessages);
        await WaitUntil(() => context.Requests.Count == 1);
        await context.Process(Sync(ServerDefaults(rooms: RoomRule(RoomId, """["notify",{"set_tweak":"sound","value":"default"}]"""))));
        await setting;

        await Assert.That(context.Requests.Single()).IsEqualTo((Rules + "room/%21room%3Aexample.org",
            """{"actions":["notify",{"set_tweak":"sound","value":"default"}]}"""));
    }

    [Test]
    public async Task SetNotificationMode_Default_DeletesAllRulesOfTheRoom()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        await context.Process(Sync(ServerDefaults(overrides: Override(RoomId, true, "[]", RoomId), rooms: RoomRule(RoomId, "[]"))));

        var setting = context.Room().SetNotificationModeAsync(RoomNotificationMode.Default);
        await WaitUntil(() => context.Requests.Count == 2);
        await context.Process(Sync(ServerDefaults()));
        await setting;

        await Assert.That(context.Requests.Select(r => (r.Path, r.Body)).ToList()).IsEquivalentTo(new[]
        {
            (Rules + "override/%21room%3Aexample.org", ""),
            (Rules + "room/%21room%3Aexample.org", ""),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task SetNotificationMode_ToTheCurrentMode_SendsNothing()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(ServerDefaults()));

        await context.Room().SetNotificationModeAsync(RoomNotificationMode.Default);

        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task SetEnabled_TurnsOnTheMasterRule()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        await context.Process(Sync(ServerDefaults()));

        var setting = context.Client.NotificationSettings.SetEnabledAsync(false);
        await WaitUntil(() => context.Requests.Count == 1);
        await context.Process(Sync($"{{\"override\":[{Override(".m.rule.master", true, "[]")}]}}"));
        await setting;

        await Assert.That(context.Requests.Single()).IsEqualTo((Rules + "override/.m.rule.master/enabled", """{"enabled":true}"""));
    }

    [Test]
    public async Task SetBotMessagesNotify_Off_FromNoisy_ClearsTheActionsAndEnablesTheRule()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        await context.Process(Sync($"{{\"override\":[{Override(".m.rule.suppress_notices", true, """["notify"]""")}]}}"));

        var setting = context.Client.NotificationSettings.SetBotMessagesNotifyAsync(false);
        await WaitUntil(() => context.Requests.Count == 2);
        await context.Process(Sync($"{{\"override\":[{Override(".m.rule.suppress_notices", true, "[]")}]}}"));
        await setting;

        await Assert.That(context.Requests.Select(r => (r.Path, r.Body)).ToList()).IsEquivalentTo(new[]
        {
            (Rules + "override/.m.rule.suppress_notices/actions", """{"actions":[]}"""),
            (Rules + "override/.m.rule.suppress_notices/enabled", """{"enabled":true}"""),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }
}
