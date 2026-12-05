using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class ServerNoticeTests
{
    private static string Notice(string id, string extraContent = "")
        => Event(id, "m.room.message", "{\"msgtype\":\"m.server_notice\",\"body\":\"Limit reached\",\"server_notice_type\":\"m.server_notice.usage_limit_reached\"" + extraContent + "}",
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
            + JoinedRoom("!notices:example.org", """{"m.server_notice":{}}""",
                Notice("$official", ""","limit_type":"monthly_active_user","admin_contact":"mailto:admin@example.org" """))
            + "," + JoinedRoom("!room:example.org", null, Notice("$fake"), Text("$text", "hi"))
            + "}}}");

        var noticeRoom = context.Client.Rooms.Single(r => r.RoomId.Full == "!notices:example.org");
        var normalRoom = context.Client.Rooms.Single(r => r.RoomId.Full == "!room:example.org");
        await Assert.That(noticeRoom.IsServerNoticeRoom).IsTrue();
        await Assert.That(normalRoom.IsServerNoticeRoom).IsFalse();

        var messages = context.ReadMessages();
        await Assert.That(messages.Select(m => m.Id).ToList()).IsEquivalentTo(new[] { "$official", "$text" });

        var official = messages.Single(m => m.Id == "$official");
        await Assert.That(official.Kind).IsEqualTo(MessageKind.ServerNotice);
        await Assert.That(official.ServerNotice).IsEqualTo(new ServerNotice(
            "m.server_notice.usage_limit_reached", "monthly_active_user", "mailto:admin@example.org"));

        var text = messages.Single(m => m.Id == "$text");
        await Assert.That(text.ServerNotice).IsNull();
    }
}
