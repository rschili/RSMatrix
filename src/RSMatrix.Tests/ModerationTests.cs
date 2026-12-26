using System.Text.Json;
using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class ModerationTests
{
    private const string RoomId = "!room:example.org";

    private static MatrixId User(string id) => UserId.TryParse(id, out var userId) ? userId! : throw new ArgumentException(id);

    private static string State(string id, string type, string content, string sender = "@alice:example.org", string stateKey = "")
        => Event(id, type, content, sender, extra: $$""","state_key":"{{stateKey}}" """);

    private static string Member(string userId, string membership = "join", string? sender = null, string reason = "")
        => State($"$m{userId}{membership}", "m.room.member",
            $$"""{"membership":"{{membership}}"{{(reason == "" ? "" : $",\"reason\":\"{reason}\"")}}}""", sender ?? userId, userId);

    private static string RoomSync(params string[] state)
        => $$"""{"next_batch":"next","rooms":{"join":{"{{RoomId}}":{"state":{"events":[""" + string.Join(",", state) + "]}}}}}";

    private static string IgnoredUsers(params string[] userIds)
        => """{"next_batch":"next","account_data":{"events":[{"type":"m.ignored_user_list","content":{"ignored_users":{"""
            + string.Join(",", userIds.Select(id => $"\"{id}\":{{}}")) + "}}}]}}";

    [Test]
    public async Task KickBanAndUnban_PostToTheRoom()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        var room = context.Room(RoomId);

        await room.KickAsync(User("@carol:example.org"), "Off topic");
        await room.BanAsync(User("@dave:example.org"), "Spam");
        await room.UnbanAsync(User("@dave:example.org"));

        await Assert.That(context.Requests.Select(r => r.Path).ToList()).IsEquivalentTo([
            "/_matrix/client/v3/rooms/%21room%3Aexample.org/kick",
            "/_matrix/client/v3/rooms/%21room%3Aexample.org/ban",
            "/_matrix/client/v3/rooms/%21room%3Aexample.org/unban"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(context.Requests[0].Body).IsEqualTo("""{"user_id":"@carol:example.org","reason":"Off topic"}""");
        await Assert.That(context.Requests[2].Body).IsEqualTo("""{"user_id":"@dave:example.org"}""");
    }

    [Test]
    public async Task KickingAndBanning_NeedTheRoomsLevel_AndAHigherLevelThanTheMember()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(
            State("$create", "m.room.create", """{"room_version":"10"}"""),
            State("$levels", "m.room.power_levels",
                """{"users":{"@bot:example.org":50,"@mod:example.org":50,"@admin:example.org":100},"kick":50,"ban":60}""")));

        var permissions = context.Room(RoomId).Permissions;

        await Assert.That(permissions.CanKick(User("@carol:example.org"))).IsTrue();
        await Assert.That(permissions.CanKick(User("@mod:example.org"))).IsFalse();
        await Assert.That(permissions.CanKick(User("@admin:example.org"))).IsFalse();
        await Assert.That(permissions.CanKick(User("@bot:example.org"))).IsFalse();
        await Assert.That(permissions.CanBan(User("@carol:example.org"))).IsFalse();
        await Assert.That(permissions.CanUnban(User("@carol:example.org"))).IsFalse();
    }

    [Test]
    public async Task Creators_CanRemoveEveryoneElse_ButNotEachOther()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(
            State("$create", "m.room.create", """{"room_version":"12","additional_creators":["@alice:example.org"]}""", sender: "@bot:example.org"),
            State("$levels", "m.room.power_levels", """{"users":{"@admin:example.org":100}}""", sender: "@bot:example.org")));

        var permissions = context.Room(RoomId).Permissions;

        await Assert.That(permissions.CanBan(User("@admin:example.org"))).IsTrue();
        await Assert.That(permissions.CanUnban(User("@admin:example.org"))).IsTrue();
        await Assert.That(permissions.CanKick(User("@alice:example.org"))).IsFalse();
    }

    [Test]
    public async Task ConcurrentMemberLists_LoadOnceAndFollowSync()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(Member("@alice:example.org")));
        var room = context.Room();
        var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Send = async (_, token) =>
        {
            await respond.Task.WaitAsync(token);
            return MatrixTestContext.Json($$"""
                {"chunk":[{{Member("@alice:example.org")}},{{Member("@erin:example.org", "ban", "@alice:example.org")}},
                 {{Member("@bob:example.org", "knock", reason: "Hello")}}]}
                """);
        };

        var members = room.GetMembersAsync();
        var bans = room.GetBannedUsersAsync();
        var requests = room.GetJoinRequestsAsync();
        using var cancelled = new CancellationTokenSource();
        var waiting = room.GetMembersAsync(cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        respond.SetResult();

        await Assert.That((await members).Single().User.UserId.Full).IsEqualTo("@alice:example.org");
        await Assert.That((await bans).Single().User.User.UserId.Full).IsEqualTo("@erin:example.org");
        var request = (await requests).Single();
        await Assert.That(request.Reason).IsEqualTo("Hello");
        await Assert.That(context.Client.GetKnownUser(User("@bob:example.org"))).IsSameReferenceAs(request.From.User);
        await context.Process(RoomSync(Member("@erin:example.org", "leave"), Member("@bob:example.org", "join")));
        await Assert.That(await room.GetJoinRequestsAsync()).IsEmpty();
        await Assert.That(await room.GetBannedUsersAsync()).IsEmpty();
        await Assert.That(context.Requests.Count(r => r.Path.Contains("/members"))).IsEqualTo(1);
    }

    [Test]
    public async Task CancelledMemberLoad_LetsTheNextCallerRetry()
    {
        using var context = new MatrixTestContext();
        var room = context.Room();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Send = async (_, token) =>
        {
            if (started.TrySetResult())
                await Task.Delay(Timeout.Infinite, token);
            return MatrixTestContext.Json($$"""{"chunk":[{{Member("@alice:example.org")}}]}""");
        };

        using var cancelled = new CancellationTokenSource();
        var first = room.GetBannedUsersAsync(cancelled.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = room.GetMembersAsync();
        cancelled.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        var members = await second.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(members.Single().User.UserId.Full).IsEqualTo("@alice:example.org");
    }

    [Test]
    public async Task BannedUsers_ComeWithWhoBannedThemAndWhy()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(Member("@alice:example.org")));
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json($$"""
            {"chunk":[{{Member("@alice:example.org")}},{{Member("@erin:example.org", "ban", "@alice:example.org", "Spam")}},
             {{Member("@dave:example.org", "invite", "@alice:example.org")}}]}
            """));

        var bans = await context.Room(RoomId).GetBannedUsersAsync();

        var ban = bans.Single();
        await Assert.That(ban.User.User.UserId.Full).IsEqualTo("@erin:example.org");
        await Assert.That(ban.BannedBy!.User.UserId.Full).IsEqualTo("@alice:example.org");
        await Assert.That(ban.Reason).IsEqualTo("Spam");
    }

    [Test]
    public async Task BeingBanned_TellsWhoAndWhy_AndLeavingByOneselfDoesNot()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(Member("@bot:example.org")));
        await context.Process("""{"next_batch":"2","rooms":{"join":{"!other:example.org":{}}}}""");
        var room = context.Room(RoomId);
        var other = context.Room("!other:example.org");

        await context.Process("""{"next_batch":"3","rooms":{"leave":{"""
            + $"\"{RoomId}\":{{\"timeline\":{{\"events\":[{Member("@bot:example.org", "ban", "@alice:example.org", "Spam")}]}}}},"
            + $"\"!other:example.org\":{{\"timeline\":{{\"events\":[{Member("@bot:example.org", "leave")}]}}}}"
            + "}}}");

        await Assert.That(room.IsJoined).IsFalse();
        await Assert.That(room.Removal).IsEqualTo(new RoomRemoval(room.Users[UserId.Parse("@alice:example.org")], "Spam", IsBanned: true));
        await Assert.That(other.IsJoined).IsFalse();
        await Assert.That(other.Removal).IsNull();
    }

    [Test]
    public async Task IgnoredUsers_ComeFromAccountData_AndChangesFromOtherAppsAreReported()
    {
        using var context = new MatrixTestContext();
        await context.Process(IgnoredUsers("@spam:example.org"));
        await Assert.That(context.Client.IgnoredUsers).IsEquivalentTo([User("@spam:example.org")]);
        await Assert.That(context.ReadUpdates()).IsEmpty();

        await context.Process(IgnoredUsers("@spam:example.org", "@troll:example.org"));

        await Assert.That(context.Client.IgnoredUsers.Count).IsEqualTo(2);
        await Assert.That(context.ReadUpdates().Select(u => u.Value).OfType<IgnoredUsersChanged>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Ignoring_KeepsOtherEntries_AndTheSyncEchoIsNoChange()
    {
        using var context = new MatrixTestContext();
        await context.Process("""{"next_batch":"1"}""");
        context.Send = (request, _) => Task.FromResult(MatrixTestContext.Json(request.Method == HttpMethod.Get
            ? """{"ignored_users":{"@spam:example.org":{}},"org.example.extra":true}""" : "{}"));

        await context.Client.IgnoreUserAsync(User("@troll:example.org"));

        var (path, body) = context.Requests[^1];
        await Assert.That(path).IsEqualTo("/_matrix/client/v3/user/%40bot%3Aexample.org/account_data/m.ignored_user_list");
        using var sent = JsonDocument.Parse(body);
        await Assert.That(sent.RootElement.GetProperty("ignored_users").EnumerateObject().Select(p => p.Name))
            .IsEquivalentTo(["@spam:example.org", "@troll:example.org"]);
        await Assert.That(sent.RootElement.GetProperty("org.example.extra").GetBoolean()).IsTrue();
        await Assert.That(context.Client.IgnoredUsers.Count).IsEqualTo(2);

        await context.Process(IgnoredUsers("@spam:example.org", "@troll:example.org"));
        await Assert.That(context.ReadUpdates()).IsEmpty();
        await Assert.ThrowsAsync<ArgumentException>(() => context.Client.IgnoreUserAsync(User("@bot:example.org")));
    }

    [Test]
    public async Task IgnoredUsers_MessagesAndReactionsTheClientHolds_DisappearAndComeBack()
    {
        using var context = new MatrixTestContext();
        await context.Process("""{"next_batch":"1"}""");
        await context.Process(Sync(
            Text("$hello", "Hello"),
            Text("$spam", "Buy now", sender: "@spam:example.org"),
            Reaction("$like", "$hello", "👍", sender: "@spam:example.org"),
            Reaction("$ok", "$hello", "👍", sender: "@bob:example.org")));
        context.ReadUpdates();
        var room = context.Room(RoomId);
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));

        await context.Client.IgnoreUserAsync(User("@spam:example.org"));

        await Assert.That((await room.GetMessagesAsync(10)).Select(m => m.Id)).IsEquivalentTo(["$hello"]);
        await Assert.That(room.LatestMessage!.Id).IsEqualTo("$hello");
        await Assert.That((await room.GetMessageAsync("$hello"))!.Reactions.Single().Users.Count).IsEqualTo(1);
        await Assert.That(await room.GetMessageAsync("$spam")).IsNull();

        await context.Process(Sync(Text("$more", "More spam", sender: "@spam:example.org")));
        await Assert.That(context.ReadMessages()).IsEmpty();

        await context.Client.UnignoreUserAsync(User("@spam:example.org"));

        await Assert.That((await room.GetMessagesAsync(10)).Select(m => m.Id)).IsEquivalentTo(["$hello", "$spam"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That((await room.GetMessageAsync("$hello"))!.Reactions.Single().Users.Count).IsEqualTo(2);
    }
}
