using System.Collections.Concurrent;
using System.Net;
using RSMatrix.Http;

namespace RSMatrix.Tests;

public class SendOrderTests
{
    private const string Joined = """{"next_batch":"next","rooms":{"join":{"!room:example.org":{}}}}""";

    [Test]
    public async Task Messages_GoOutOneAfterAnother_InTheOrderOfTheCalls()
    {
        using var context = new MatrixTestContext();
        var answers = new ConcurrentDictionary<string, TaskCompletionSource<HttpResponseMessage>>();
        context.Send = async (request, _) =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            return await answers.GetOrAdd(body.Contains("first") ? "first" : body.Contains("second") ? "second" : "third", _ => new()).Task;
        };
        await context.Process(Joined);
        var room = context.Room();

        var first = room.SendMessageAsync("first");
        var second = room.SendMessageAsync("second");
        var third = room.SendMessageAsync("third");
        await WaitUntil(() => context.Requests.Count == 1);
        await Task.Delay(50);
        await Assert.That(context.Requests.Count).IsEqualTo(1);

        answers.GetOrAdd("first", _ => new()).SetResult(MatrixTestContext.Json("""{"errcode":"M_FORBIDDEN","error":"No"}""", HttpStatusCode.Forbidden));
        await Assert.ThrowsAsync<MatrixResponseException>(() => first);
        await WaitUntil(() => context.Requests.Count == 2);
        answers.GetOrAdd("second", _ => new()).SetResult(MatrixTestContext.Json("""{"event_id":"$second"}"""));
        await Assert.That(await second).IsEqualTo("$second");
        await WaitUntil(() => context.Requests.Count == 3);
        answers.GetOrAdd("third", _ => new()).SetResult(MatrixTestContext.Json("""{"event_id":"$third"}"""));
        await Assert.That(await third).IsEqualTo("$third");

        await Assert.That(context.Requests.Select(r => r.Body.Contains("first") ? 1 : r.Body.Contains("second") ? 2 : 3).ToList())
            .IsEquivalentTo([1, 2, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Message_Cancelled_While_Waiting_Is_Not_Sent_And_The_Next_Still_Waits_For_The_Earlier_Ones()
    {
        using var context = new MatrixTestContext();
        var firstAnswer = new TaskCompletionSource<HttpResponseMessage>();
        context.Send = async (request, _) =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            return body.Contains("first") ? await firstAnswer.Task : MatrixTestContext.Json("""{"event_id":"$later"}""");
        };
        await context.Process(Joined);
        var room = context.Room();
        using var cancellation = new CancellationTokenSource();

        var first = room.SendMessageAsync("first");
        var cancelled = room.SendMessageAsync("cancelled", cancellationToken: cancellation.Token);
        var third = room.SendMessageAsync("third");
        await WaitUntil(() => context.Requests.Count == 1);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<TaskCanceledException>(() => cancelled);
        await Task.Delay(50);
        await Assert.That(third.IsCompleted).IsFalse();

        firstAnswer.SetResult(MatrixTestContext.Json("""{"event_id":"$first"}"""));
        await first;
        await Assert.That(await third).IsEqualTo("$later");
        await Assert.That(context.Requests.Any(r => r.Body.Contains("cancelled"))).IsFalse();
    }

    [Test]
    public async Task RedactEvent_WithEmptyEventId_ThrowsArgumentException()
    {
        using var context = new MatrixTestContext();
        await context.Process(Joined);
        var room = context.Room();

        await Assert.ThrowsAsync<ArgumentException>(() => room.RedactEventAsync(""));
    }

    [Test]
    public async Task SendAndRedact_WithEmptyServerEventId_ThrowInvalidOperationException()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"event_id":""}"""));
        await context.Process(Joined);
        var room = context.Room();

        await Assert.ThrowsAsync<InvalidOperationException>(() => room.SendMessageAsync("hello"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => room.RedactEventAsync("$target"));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);
    }
}
