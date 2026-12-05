using System.Text.Json;
using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class MessageSearchTests
{
    private const string Room = "!room:example.org";

    private static string SearchResult(string eventJson)
        => $$"""{"rank":0.5,"result":{{eventJson}}}""";

    private static string InRoom(string eventJson, string room = Room)
        => eventJson[..^1] + ",\"room_id\":\"" + room + "\"}";

    private static string SearchPage(string? nextBatch, int? count, params string[] results)
        => "{\"search_categories\":{\"room_events\":{"
            + "\"count\":" + (count?.ToString() ?? "null")
            + ",\"highlights\":[\"deploy\"]"
            + ",\"results\":[" + string.Join(",", results) + "]"
            + (nextBatch == null ? "" : ",\"next_batch\":\"" + nextBatch + "\"")
            + "}}}";

    private static string IgnoredUsers(params string[] userIds)
        => "{\"next_batch\":\"next\",\"account_data\":{\"events\":[{\"type\":\"m.ignored_user_list\",\"content\":{\"ignored_users\":{"
            + string.Join(",", userIds.Select(id => $"\"{id}\":{{}}")) + "}}}]}}";

    private static string TargetWithEdit(string id, string body, string edit)
        => Event(id, "m.room.message", $$"""{"msgtype":"m.text","body":"{{body}}"}""",
            extra: ",\"unsigned\":{\"m.relations\":{\"m.replace\":" + edit + "}}") ;

    [Test]
    public async Task RoomSearch_SendsTheTermOrderLimitAndRoom()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(Text("$joined", "joined")));
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(
            SearchPage(null, 5, SearchResult(InRoom(Text("$match", "deploy now"))))));

        var page = await context.Room().SearchMessagesAsync("deploy", SearchOrder.BestMatch, 7);

        var request = context.Requests.Single();
        await Assert.That(request.Path).IsEqualTo("/_matrix/client/v3/search");
        using var body = JsonDocument.Parse(request.Body);
        var criteria = body.RootElement.GetProperty("search_categories").GetProperty("room_events");
        await Assert.That(criteria.GetProperty("search_term").GetString()).IsEqualTo("deploy");
        await Assert.That(criteria.GetProperty("keys").EnumerateArray().Single().GetString()).IsEqualTo("content.body");
        await Assert.That(criteria.GetProperty("order_by").GetString()).IsEqualTo("rank");
        await Assert.That(criteria.GetProperty("filter").GetProperty("limit").GetInt32()).IsEqualTo(7);
        await Assert.That(criteria.GetProperty("filter").GetProperty("rooms").EnumerateArray().Single().GetString()).IsEqualTo(Room);
        await Assert.That(page.Messages.Single().Id).IsEqualTo("$match");
        await Assert.That(page.TotalEstimate).IsEqualTo(5);
        await Assert.That(page.Highlights).IsEquivalentTo(["deploy"]);
    }

    [Test]
    public async Task Search_NextPage_ReusesTheBodyAndSendsTheNextBatch()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync());
        context.Send = (request, _) => Task.FromResult(MatrixTestContext.Json(
            request.RequestUri!.Query.Contains("next_batch=nb")
                ? SearchPage(null, 2, SearchResult(InRoom(Text("$second", "deploy again"))))
                : SearchPage("nb", 2, SearchResult(InRoom(Text("$first", "deploy"))))));

        var first = await context.Client.SearchMessagesAsync("deploy", [context.Room()], SearchOrder.Newest, 2);
        var second = await first.GetNextAsync();

        await Assert.That(first.HasMore).IsTrue();
        await Assert.That(second.HasMore).IsFalse();
        await Assert.That(first.Messages.Single().Id).IsEqualTo("$first");
        await Assert.That(second.Messages.Single().Id).IsEqualTo("$second");
        await Assert.That(context.Requests[1].Path).IsEqualTo("/_matrix/client/v3/search?next_batch=nb");
        await Assert.That(context.Requests[0].Body).IsEqualTo(context.Requests[1].Body);
    }

    [Test]
    public async Task Search_EmptyResultsWithANextBatch_HasNoMore()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(SearchPage("nb", 5)));

        var page = await context.Client.SearchMessagesAsync("deploy");

        await Assert.That(page.Messages).IsEmpty();
        await Assert.That(page.HasMore).IsFalse();
        await Assert.ThrowsAsync<InvalidOperationException>(() => page.GetNextAsync());
    }

    [Test]
    public async Task Search_SkipsIgnoredDeletedUnknownAndUnjoinedMessages()
    {
        using var context = new MatrixTestContext();
        await context.Process(IgnoredUsers("@ignored:example.org"));
        await context.Process(Sync());
        var unjoinedRoom = context.Room("!unjoined:example.org");
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(SearchPage(null, 5,
            SearchResult(InRoom(Text("$visible", "visible"))),
            SearchResult(InRoom(Text("$ignored", "ignored", sender: "@ignored:example.org"))),
            SearchResult(InRoom(Event("$deleted", "m.room.message", "{}",
                extra: ",\"unsigned\":{\"redacted_because\":{\"type\":\"m.room.redaction\"}}"))),
            SearchResult(InRoom(Text("$unknown", "unknown"), "!unknown:example.org")),
            SearchResult(InRoom(Text("$unjoined", "unjoined"), unjoinedRoom.RoomId.Full)))));

        var page = await context.Client.SearchMessagesAsync("deploy");

        await Assert.That(page.Messages.Select(message => message.Id)).IsEquivalentTo(["$visible"]);
    }

    [Test]
    public async Task Search_EditResults_ReturnTheEditedMessageOnlyOnce()
    {
        using var context = new MatrixTestContext();
        var edit = Edit("$edit", "$target", "new text", ts: 1700000005000);
        await context.Process(Sync(TargetWithEdit("$target", "old text", edit)));
        context.ReadUpdates();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(SearchPage(null, 2,
            SearchResult(InRoom(edit)), SearchResult(InRoom(Text("$target", "old text"))))));

        var page = await context.Client.SearchMessagesAsync("new text");

        var message = page.Messages.Single();
        await Assert.That(message.Id).IsEqualTo("$target");
        await Assert.That(message.Body).IsEqualTo("new text");
        await Assert.That(message.EditedAt).IsEqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1700000005000));
    }

    [Test]
    public async Task Search_EditResult_LoadsTheEditedMessageFromTheServer()
    {
        using var context = new MatrixTestContext();
        var edit = Edit("$edit", "$target", "new text", ts: 1700000005000);
        context.Send = (request, _) => Task.FromResult(MatrixTestContext.Json(
            request.RequestUri!.AbsolutePath.Contains("/search")
                ? SearchPage(null, 1, SearchResult(InRoom(edit)))
                : TargetWithEdit("$target", "old text", edit)));
        await context.Process(Sync());

        var page = await context.Client.SearchMessagesAsync("new text");

        await Assert.That(page.Messages.Single().Id).IsEqualTo("$target");
        await Assert.That(page.Messages.Single().Body).IsEqualTo("new text");
        await Assert.That(context.Requests.Select(request => request.Path)).IsEquivalentTo([
            "/_matrix/client/v3/search",
            "/_matrix/client/v3/rooms/%21room%3Aexample.org/event/%24target"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
