using RSMatrix.Models;

namespace RSMatrix.Tests;

public class RoomTagTests
{
    private static string Sync(params (string RoomId, string? TagsContent)[] rooms)
    {
        var joined = rooms.Select(room => room.TagsContent == null
            ? $"\"{room.RoomId}\":{{}}"
            : $"\"{room.RoomId}\":{{\"account_data\":{{\"events\":[{{\"type\":\"m.tag\",\"content\":{room.TagsContent}}}]}}}}");
        return "{\"next_batch\":\"next\",\"rooms\":{\"join\":{" + string.Join(",", joined) + "}}}";
    }

    [Test]
    public async Task FirstSync_ReadsPriorityFromTags_WithoutUpdates()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(
            ("!fav:example.org", """{"tags":{"m.favourite":{"order":0.5},"u.work":{}}}"""),
            ("!low:example.org", """{"tags":{"m.lowpriority":{}}}"""),
            ("!both:example.org", """{"tags":{"m.lowpriority":{},"m.favourite":{}}}"""),
            ("!broken:example.org", """{"tags":["m.favourite"]}"""),
            ("!plain:example.org", null)));

        await Assert.That(context.ReadUpdates()).IsEmpty();
        await Assert.That(context.Room("!fav:example.org").Priority).IsEqualTo(RoomPriority.Favourite);
        await Assert.That(context.Room("!low:example.org").Priority).IsEqualTo(RoomPriority.Low);
        await Assert.That(context.Room("!both:example.org").Priority).IsEqualTo(RoomPriority.Favourite);
        await Assert.That(context.Room("!broken:example.org").Priority).IsEqualTo(RoomPriority.Normal);
        await Assert.That(context.Room("!plain:example.org").Priority).IsEqualTo(RoomPriority.Normal);
    }

    [Test]
    public async Task ChangedTags_ReportPriority_OnlyWhenItChanged()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(("!room:example.org", null)));

        await context.Process(Sync(("!room:example.org", """{"tags":{"m.favourite":{}}}""")));
        await context.Process(Sync(("!room:example.org", """{"tags":{"m.favourite":{},"u.work":{}}}""")));
        await context.Process(Sync(("!room:example.org", """{"tags":{}}""")));

        var room = context.Room();
        await Assert.That(room.Priority).IsEqualTo(RoomPriority.Normal);
        await Assert.That(context.ReadUpdates().Select(u => u.Value).ToList()).IsEquivalentTo(new object[]
        {
            new RoomChanged(room, RoomChange.Priority),
            new RoomChanged(room, RoomChange.Priority),
        });
    }

    [Test]
    public async Task ServerNoticeTag_ChangesWithoutChangingPriority()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(("!room:example.org", null)));
        await context.Process(Sync(("!room:example.org", """{"tags":{"m.server_notice":{}}}""")));

        await Assert.That(context.Room().IsServerNoticeRoom).IsTrue();
        await Assert.That(context.ReadUpdates().Single().Value).IsEqualTo(new RoomChanged(context.Room(), RoomChange.ServerNotice));
    }

    [Test]
    public async Task SetPriority_SwapsTheTags_AndReturnsOnceSynced()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        await context.Process(Sync(("!room:example.org", """{"tags":{"m.lowpriority":{}}}""")));
        var room = context.Room();

        var setting = room.SetPriorityAsync(RoomPriority.Favourite);
        await WaitUntil(() => context.Requests.Count == 2);
        await Assert.That(setting.IsCompleted).IsFalse();
        await context.Process(Sync(("!room:example.org", """{"tags":{"m.favourite":{}}}""")));
        await setting;

        const string Tags = "/_matrix/client/v3/user/%40bot%3Aexample.org/rooms/%21room%3Aexample.org/tags/";
        await Assert.That(context.Requests.Select(r => (r.Path, r.Body)).ToList()).IsEquivalentTo(new[]
        {
            (Tags + "m.favourite", "{}"),
            (Tags + "m.lowpriority", ""),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.Priority).IsEqualTo(RoomPriority.Favourite);
    }

    [Test]
    public async Task SetPriority_ToTheCurrentValue_SendsNothing()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(("!room:example.org", """{"tags":{"m.favourite":{}}}""")));

        await context.Room().SetPriorityAsync(RoomPriority.Favourite);

        await Assert.That(context.Requests).IsEmpty();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }
}
