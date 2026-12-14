using System.Text.Json;
using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class PowerLevelsTests
{
    private const string RoomId = "!room:example.org";

    private static string State(string id, string type, string content, string sender = "@alice:example.org", string stateKey = "")
        => Event(id, type, content, sender, extra: $$""","state_key":"{{stateKey}}" """);

    private static string Create(string roomVersion, string sender = "@alice:example.org", string extra = "")
        => State("$create", "m.room.create", $$"""{"room_version":"{{roomVersion}}"{{extra}}}""", sender);

    private static string PowerLevels(string content, string id = "$levels") => State(id, "m.room.power_levels", content);

    private static string Member(string userId) => State($"$m{userId}", "m.room.member", """{"membership":"join"}""", userId, userId);

    private static string RoomSync(string[]? state = null, string[]? timeline = null)
        => $$"""{"next_batch":"next","rooms":{"join":{"{{RoomId}}":{"state":{"events":[{{string.Join(",", state ?? [])}}]},"timeline":{"events":[{{string.Join(",", timeline ?? [])}}]"""
            + "}}}}}";

    private static async Task<MatrixTestContext> SyncedAsync(params string[] state)
    {
        var context = new MatrixTestContext();
        await context.Process(RoomSync(state: state));
        context.ReadUpdates();
        return context;
    }

    [Test]
    public async Task Levels_FillInDefaults_ReadStringValues_AndDropInvalidUserKeys()
    {
        using var context = await SyncedAsync(Create("9"),
            PowerLevels("""{"users":{"@alice:example.org":"100","@bob:example.org":50.5,"not-a-user":99},"kick":"25","events":{"m.room.name":75}}"""));

        var levels = context.Room().PowerLevels;

        await Assert.That(levels.Users.Keys).IsEquivalentTo([UserId.Parse("@alice:example.org")]);
        await Assert.That(levels.GetLevel(UserId.Parse("@alice:example.org"))).IsEqualTo(100);
        await Assert.That(levels.GetLevel(UserId.Parse("@bob:example.org"))).IsEqualTo(0);
        await Assert.That(levels.Kick).IsEqualTo(25);
        await Assert.That(levels.Ban).IsEqualTo(50);
        await Assert.That(levels.StateDefault).IsEqualTo(50);
        await Assert.That(levels.Invite).IsEqualTo(0);
        await Assert.That(levels.Events["m.room.name"]).IsEqualTo(75);
        await Assert.That(levels.Creators).IsEmpty();
    }

    [Test]
    public async Task Roles_FollowTheRoomsOwnThresholds()
    {
        using var context = await SyncedAsync(Create("10"),
            PowerLevels("""{"users":{"@alice:example.org":100,"@bob:example.org":80,"@carol:example.org":20,"@dave:example.org":19},"state_default":20,"events":{"m.room.power_levels":80}}"""),
            Member("@alice:example.org"), Member("@bob:example.org"), Member("@carol:example.org"), Member("@dave:example.org"));

        var users = context.Room().Users;

        await Assert.That(users[UserId.Parse("@alice:example.org")].Role).IsEqualTo(RoomRole.Admin);
        await Assert.That(users[UserId.Parse("@bob:example.org")].Role).IsEqualTo(RoomRole.Admin);
        await Assert.That(users[UserId.Parse("@carol:example.org")].Role).IsEqualTo(RoomRole.Moderator);
        await Assert.That(users[UserId.Parse("@dave:example.org")].Role).IsEqualTo(RoomRole.User);
    }

    [Test]
    public async Task Version12_CreatorsRankAboveEveryLevel()
    {
        using var context = await SyncedAsync(Create("12", extra: ""","additional_creators":["@bob:example.org"]"""),
            PowerLevels("""{"users":{"@bob:example.org":0,"@carol:example.org":100}}"""));

        var levels = context.Room().PowerLevels;

        await Assert.That(levels.Creators).IsEquivalentTo([UserId.Parse("@alice:example.org"), UserId.Parse("@bob:example.org")]);
        await Assert.That(levels.Users.Keys).IsEquivalentTo([UserId.Parse("@carol:example.org")]);
        await Assert.That(levels.GetLevel(UserId.Parse("@bob:example.org"))).IsEqualTo(long.MaxValue);
        await Assert.That(levels.GetRole(UserId.Parse("@bob:example.org"))).IsEqualTo(RoomRole.Creator);
        await Assert.That(levels.GetRole(UserId.Parse("@carol:example.org"))).IsEqualTo(RoomRole.Admin);
    }

    [Test]
    [Arguments("11", "@bot:example.org", 100L, RoomRole.Admin)]
    [Arguments("12", "@bot:example.org", long.MaxValue, RoomRole.Creator)]
    [Arguments("11", "@alice:example.org", 0L, RoomRole.User)]
    public async Task WithoutPowerLevels_TheCreatorLeads(string roomVersion, string creator, long botLevel, RoomRole botRole)
    {
        using var context = await SyncedAsync(Create(roomVersion, creator));

        var room = context.Room();

        await Assert.That(room.PowerLevels.GetLevel(UserId.Parse("@bot:example.org"))).IsEqualTo(botLevel);
        await Assert.That(room.PowerLevels.GetRole(UserId.Parse("@bot:example.org"))).IsEqualTo(botRole);
        await Assert.That(room.Permissions.SendMessages).IsTrue();
        await Assert.That(room.Permissions.ChangePowerLevels).IsEqualTo(botLevel >= 50);
    }

    [Test]
    public async Task Permissions_CompareTheCurrentUsersLevel()
    {
        using var context = await SyncedAsync(Create("10"),
            PowerLevels("""{"users":{"@bot:example.org":50},"invite":50,"redact":50,"events":{"m.room.message":60,"m.room.encryption":100,"m.room.power_levels":100}}"""));

        var permissions = context.Room().Permissions;

        await Assert.That((permissions.SendMessages, permissions.SendReactions, permissions.Invite, permissions.DeleteOthersMessages,
            permissions.EnableEncryption, permissions.ChangePowerLevels, permissions.ChangeHistoryVisibility)).IsEqualTo((false, true, true, true, false, false, true));
    }

    [Test]
    public async Task Permissions_InEncryptedRooms_UseTheLevelOfEncryptedEvents()
    {
        using var context = await SyncedAsync(Create("10"),
            State("$e", "m.room.encryption", """{"algorithm":"m.megolm.v1.aes-sha2"}"""),
            PowerLevels("""{"events":{"m.room.message":60,"m.room.encrypted":0,"m.reaction":60}}"""));

        var permissions = context.Room().Permissions;

        await Assert.That(permissions.SendMessages).IsTrue();
        await Assert.That(permissions.SendReactions).IsTrue();
    }

    [Test]
    public async Task NewPowerLevels_ComeAsRoomChange_ButTheSameEventAgainDoesNot()
    {
        using var context = await SyncedAsync(Create("10"), PowerLevels("""{"users":{"@bot:example.org":100}}"""));
        var room = context.Room();
        await Assert.That(room.Permissions.ChangePowerLevels).IsTrue();

        await context.Process(RoomSync(state: [PowerLevels("""{"users":{"@bot:example.org":100}}""")]));
        await Assert.That(context.ReadUpdates()).IsEmpty();

        await context.Process(RoomSync(timeline: [PowerLevels("""{"users":{"@bot:example.org":0}}""", "$levels2")]));
        var changes = context.ReadUpdates().Select(u => u.Value).OfType<RoomChanged>().Select(c => c.Change).ToList();

        await Assert.That(changes).IsEquivalentTo([RoomChange.PowerLevels]);
        await Assert.That(room.Permissions.ChangePowerLevels).IsFalse();
    }

    [Test]
    public async Task SetPowerLevels_SendsTheEditedCopy_KeepsUnknownFields_AndWaitsForSync()
    {
        using var context = await SyncedAsync(Create("10"),
            PowerLevels("""{"users":{"@bot:example.org":100},"kick":"50","notifications":{"room":50,"org.example.custom":10},"org.example.extra":true}"""));
        var room = context.Room();

        var setting = room.SetPowerLevelsAsync(room.PowerLevels with
        {
            Invite = 50,
            Users = room.PowerLevels.Users.SetItem(UserId.Parse("@alice:example.org"), 50),
        });
        for (var i = 0; i < 100 && context.Requests.Count == 0; i++)
            await Task.Delay(20);
        await Assert.That(setting.IsCompleted).IsFalse();

        var (path, body) = context.Requests.Single();
        await context.Process(RoomSync(timeline: [PowerLevels(body, "$sent")]));
        await setting;

        await Assert.That(path).IsEqualTo("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.power_levels/");
        using var sent = JsonDocument.Parse(body);
        var content = sent.RootElement;
        await Assert.That(content.GetProperty("invite").GetInt64()).IsEqualTo(50);
        await Assert.That(content.GetProperty("kick").GetInt64()).IsEqualTo(50);
        await Assert.That(content.GetProperty("users").GetProperty("@alice:example.org").GetInt64()).IsEqualTo(50);
        await Assert.That(content.GetProperty("users").GetProperty("@bot:example.org").GetInt64()).IsEqualTo(100);
        await Assert.That(content.GetProperty("notifications").GetProperty("org.example.custom").GetInt64()).IsEqualTo(10);
        await Assert.That(content.GetProperty("org.example.extra").GetBoolean()).IsTrue();
        await Assert.That(room.PowerLevels.Invite).IsEqualTo(50);
    }

    [Test]
    public async Task PowerLevels_AndPermissions_CompareByValue()
    {
        using var first = await SyncedAsync(Create("12", "@alice:example.org"),
            PowerLevels("""{"users":{"@bot:example.org":50},"events":{"m.room.name":60},"org.example.a":1}""", "$p1"));
        using var second = await SyncedAsync(Create("12", "@alice:example.org"),
            PowerLevels("""{"users":{"@bot:example.org":50},"events":{"m.room.name":60},"org.example.b":2}""", "$p2"));
        using var different = await SyncedAsync(Create("12", "@alice:example.org"),
            PowerLevels("""{"users":{"@bot:example.org":50,"@bob:example.org":25},"events":{"m.room.name":60}}""", "$p3"));

        await Assert.That(first.Room().PowerLevels).IsEqualTo(second.Room().PowerLevels);
        await Assert.That(first.Room().PowerLevels.GetHashCode()).IsEqualTo(second.Room().PowerLevels.GetHashCode());
        await Assert.That(first.Room().Permissions).IsEqualTo(second.Room().Permissions);
        await Assert.That(first.Room().Permissions.GetHashCode()).IsEqualTo(second.Room().Permissions.GetHashCode());

        await Assert.That(first.Room().PowerLevels).IsNotEqualTo(different.Room().PowerLevels);
        await Assert.That(first.Room().Permissions).IsNotEqualTo(different.Room().Permissions);
    }
}
