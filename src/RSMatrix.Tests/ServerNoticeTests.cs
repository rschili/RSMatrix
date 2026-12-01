using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class ServerNoticeTests
{
    private static string Notice(string id)
        => Event(id, "m.room.message", """{"msgtype":"m.server_notice","body":"Limit reached","server_notice_type":"m.server_notice.usage_limit_reached"}""",
            sender: "@notices:example.org");

    private static string JoinedRoom(string roomId, string? tags, params string[] timeline)
    {
        var accountData = tags == null ? "" : "\"account_data\":{\"events\":[{\"type\":\"m.tag\",\"content\":{\"tags\":" + tags + "}}]},";
        return "\"" + roomId + "\":{" + accountData + "\"timeline\":{\"events\":[" + string.Join(",", timeline) + "]}}";
    }

    [Test]
    public async Task ServerNotices_ShowOnlyInTheServerNoticesRoom()
    {
        using var context = new MatrixTestContext();
        await context.Process("{\"next_batch\":\"next\",\"rooms\":{\"join\":{"
            + JoinedRoom("!notices:example.org", """{"m.server_notice":{}}""", Notice("$official"))
            + "," + JoinedRoom("!room:example.org", null, Notice("$fake"), Text("$text", "hi"))
            + "}}}");

        var messages = context.ReadMessages();
        await Assert.That(messages.Select(m => m.Id).ToList()).IsEquivalentTo(new[] { "$official", "$text" });
        await Assert.That(messages.Single(m => m.Id == "$official").Kind).IsEqualTo(MessageKind.Notice);
    }
}
