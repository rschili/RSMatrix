using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class TransactionIdTests
{
    [Test]
    public async Task Send_UsesTheGivenTransactionId_AndMakesOneWithout()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) => Task.FromResult(MatrixTestContext.Json(request.RequestUri!.AbsolutePath.Contains("/upload")
            ? """{"content_uri":"mxc://example.org/file"}""" : """{"event_id":"$sent"}"""));
        await context.Process(Sync());
        var room = context.Room();

        await room.SendMessageAsync("Hello", transactionId: "local-1");
        await room.SendMessageAsync("Hello again");
        using var file = new MemoryStream([1, 2, 3]);
        await room.SendFileAsync(file, "text/plain", "notes.txt", transactionId: "local-2");

        var sendPaths = context.Requests.Select(r => Uri.UnescapeDataString(r.Path)).Where(p => p.Contains("/send/")).ToList();
        await Assert.That(sendPaths[0]).EndsWith("/send/m.room.message/local-1");
        await Assert.That(sendPaths[1]).DoesNotEndWith("/local-1");
        await Assert.That(sendPaths[2]).EndsWith("/send/m.room.message/local-2");
    }

    [Test]
    public async Task Message_CarriesTheTransactionIdTheServerReportsBack_AlsoAfterAnEdit()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync());

        await context.Process(Sync(
            Event("$mine", "m.room.message", """{"msgtype":"m.text","body":"Hello"}""", sender: "@bot:example.org",
                extra: ""","unsigned":{"transaction_id":"local-1"}"""),
            Text("$alice", "Hi")));
        var messages = context.ReadMessages();

        await Assert.That(messages.Single(m => m.Id == "$mine").TransactionId).IsEqualTo("local-1");
        await Assert.That(messages.Single(m => m.Id == "$alice").TransactionId).IsNull();

        await context.Process(Sync(Edit("$edit", "$mine", "Hello there", sender: "@bot:example.org")));
        var edited = context.ReadUpdates().Select(u => u.Value).OfType<MessageChanged>().Single().Message!;
        await Assert.That(edited.Body).IsEqualTo("Hello there");
        await Assert.That(edited.TransactionId).IsEqualTo("local-1");
    }
}
