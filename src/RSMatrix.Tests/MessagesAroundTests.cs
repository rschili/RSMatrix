using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class MessagesAroundTests
{
    private const string Room = "!room:example.org";

    private static string[] Texts(int from, int count)
        => Enumerable.Range(from, count).Select(i => Text($"$m{i}", $"m{i}")).ToArray();

    private static string Ids(IEnumerable<RSMatrix.Models.Message> messages)
        => string.Join(",", messages.Select(message => message.Id));

    private static string ContextPage(string start, string end, string target, string[] before, string[] after)
        => "{\"start\":\"" + start + "\",\"end\":\"" + end + "\",\"event\":" + target
            + ",\"events_before\":[" + string.Join(",", before)
            + "],\"events_after\":[" + string.Join(",", after) + "]}";

    private static string ContextEnd(string? end)
        => end == null ? "{}" : "{\"end\":\"" + end + "\"}";

    private static string MessagesPage(string? end, params string[] events)
        => "{\"start\":\"start\""
            + (end == null ? "" : ",\"end\":\"" + end + "\"")
            + ",\"chunk\":[" + string.Join(",", events) + "]}";

    private static void Serve(MatrixTestContext context, params (string PathPart, string Response)[] responses)
        => context.Send = (request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            var response = responses.FirstOrDefault(item => path.Contains(item.PathPart)).Response
                ?? throw new InvalidOperationException($"Unexpected request {path}");
            return Task.FromResult(MatrixTestContext.Json(response));
        };

    [Test]
    public async Task Around_UsesTheCache_WithTheTargetAndAboutHalfOnEachSide()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(Texts(1, 5)));
        var room = context.Room();

        var messages = await room.GetMessagesAroundAsync("$m3", 5);

        await Assert.That(Ids(messages)).IsEqualTo("$m1,$m2,$m3,$m4,$m5");
        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task Around_ServerResult_IsOldestFirst_AndContinuesWithItsTokens()
    {
        using var context = new MatrixTestContext();
        Serve(context,
            ("context/%24target?limit=5", ContextPage("start", "end", Text("$target", "three"),
                [Text("$two", "two"), Text("$one", "one")], [Text("$four", "four"), Text("$five", "five")])),
            ("dir=b&from=start", MessagesPage(null, Text("$zero", "zero"))),
            ("dir=f&from=end", MessagesPage(null, Text("$six", "six"))));
        var room = context.Room();

        var around = await room.GetMessagesAroundAsync("$target", 5);
        var older = await room.GetMessagesAsync(1, before: around[0]);
        var newer = await room.GetNewerMessagesAsync(1, around[^1]);

        await Assert.That(Ids(around)).IsEqualTo("$one,$two,$target,$four,$five");
        await Assert.That(Ids(older)).IsEqualTo("$zero");
        await Assert.That(Ids(newer)).IsEqualTo("$six");
        await Assert.That(context.Requests[0].Path).Contains("/context/%24target?limit=5&filter=");
        await Assert.That(context.Requests[1].Path).Contains("/messages?dir=b&from=start&limit=1&filter=");
        await Assert.That(context.Requests[2].Path).Contains("/messages?dir=f&from=end&limit=1&filter=");
    }

    [Test]
    public async Task Newer_FromACachedMessage_UsesTheCacheAndStopsAtTheNewestMessage()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(Texts(1, 5)));
        var room = context.Room();
        var after = (await room.GetMessageAsync("$m2"))!;

        var messages = await room.GetNewerMessagesAsync(5, after);

        await Assert.That(Ids(messages)).IsEqualTo("$m3,$m4,$m5");
        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task Newer_FromAnUnknownId_UsesTheContextEnd_ThenJoinsTheCache()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(Texts(3, 3)));
        Serve(context,
            ("context/%24old?limit=0", ContextEnd("end")),
            ("dir=f&from=end", MessagesPage("next", Text("$new", "new"), Text("$m3", "three"))));
        var room = context.Room();

        var messages = await room.GetNewerMessagesAsync(3, "$old");

        await Assert.That(Ids(messages)).IsEqualTo("$new,$m3,$m4");
        await Assert.That(context.Requests[0].Path).IsEqualTo(
            "/_matrix/client/v3/rooms/%21room%3Aexample.org/context/%24old?limit=0");
        await Assert.That(context.Requests[1].Path).Contains("/messages?dir=f&from=end&limit=3&filter=");
    }

    [Test]
    public async Task Newer_SkipsAnUnreadablePageWhileTheTokenAdvances()
    {
        using var context = new MatrixTestContext();
        Serve(context,
            ("context/%24old?limit=0", ContextEnd("end")),
            ("dir=f&from=end", MessagesPage("next", "{}")),
            ("dir=f&from=next", MessagesPage("next", Text("$new", "new"))));

        var messages = await context.Room().GetNewerMessagesAsync(3, "$old");

        await Assert.That(Ids(messages)).IsEqualTo("$new");
        await Assert.That(context.Requests.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Newer_FromAnUnknownId_StopsWhenTheServerReturnsFewerMessages()
    {
        using var context = new MatrixTestContext();
        Serve(context,
            ("context/%24old?limit=0", ContextEnd("end")),
            ("dir=f&from=end", MessagesPage(null, Text("$new", "new"))));

        var messages = await context.Room().GetNewerMessagesAsync(3, "$old");

        await Assert.That(Ids(messages)).IsEqualTo("$new");
        await Assert.That(context.Requests.Count).IsEqualTo(2);
    }
}
