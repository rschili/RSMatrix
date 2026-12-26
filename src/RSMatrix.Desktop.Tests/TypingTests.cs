using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class TypingTests
{
    private static readonly TestRoom Room = new("!room:example.org", "Room", JoinedMemberCount: 5, InvitedMemberCount: 2);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");
    private static readonly ChatUser Carol = new("@carol:example.org", "Carol");
    private static readonly ChatUser Dave = new("@dave:example.org", "Dave");

    [Test]
    public async Task The_Typing_Line_Names_Up_To_Three_People()
    {
        await Assert.That(ChatViewModel.FormatTyping([Alice])).IsEqualTo("Alice is typing…");
        await Assert.That(ChatViewModel.FormatTyping([Alice, Bob])).IsEqualTo("Alice and Bob are typing…");
        await Assert.That(ChatViewModel.FormatTyping([Alice, Bob, Carol])).IsEqualTo("Alice, Bob and Carol are typing…");
        await Assert.That(ChatViewModel.FormatTyping([Alice, Bob, Carol, Dave])).IsEqualTo("Several people are typing…");
        await Assert.That(ChatViewModel.FormatTyping([])).IsNull();
    }

    [Test]
    public async Task The_Composer_Reports_Typing_Until_It_Is_Empty_Or_Sent()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room);
        var room = chat.Rooms.Single();

        room.Draft = "H";
        room.Draft = "Hi";
        room.Draft = " ";
        room.Draft = "Hello";
        await room.SendCommand.ExecuteAsync(null);

        room.EditLastMessage();
        room.Draft = "Edited";
        var typing = session.Context.Requests.Where(r => r.Path.Contains("/typing/"));
        await Assert.That(typing.Select(r => r.Body.Contains("true")))
            .IsEquivalentTo([true, false, true, false], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Header_Shows_The_Rooms_Member_Count()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room);
        var room = chat.Rooms.Single();
        await Assert.That(room.JoinedMemberCount).IsEqualTo(5);
        await Assert.That(room.MemberCountToolTip).IsEqualTo("5 members, 2 invited");

        chat.UpdateRoom(Room with { JoinedMemberCount = 1, InvitedMemberCount = 0 });
        await Assert.That(room.MemberCountToolTip).IsEqualTo("1 member");
    }
}
