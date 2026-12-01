using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class TypingTests
{
    private static readonly ChatRoomInfo Room = new("!room:example.org", "Room", IsEncrypted: false, IsDirect: false,
        JoinedMemberCount: 5, InvitedMemberCount: 2);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");
    private static readonly ChatUser Carol = new("@carol:example.org", "Carol");
    private static readonly ChatUser Dave = new("@dave:example.org", "Dave");

    [Test]
    public async Task The_Typing_Line_Names_Up_To_Three_People()
    {
        await using var chat = new ChatViewModel(new TypingSession(), _ => { });
        chat.Apply(new RoomJoined(Room, null));
        var room = chat.Rooms.Single();

        chat.Apply(new TypingChanged(Room.RoomId, [Alice]));
        await Assert.That(room.TypingText).IsEqualTo("Alice is typing…");
        chat.Apply(new TypingChanged(Room.RoomId, [Alice, Bob]));
        await Assert.That(room.TypingText).IsEqualTo("Alice and Bob are typing…");
        chat.Apply(new TypingChanged(Room.RoomId, [Alice, Bob, Carol]));
        await Assert.That(room.TypingText).IsEqualTo("Alice, Bob and Carol are typing…");
        chat.Apply(new TypingChanged(Room.RoomId, [Alice, Bob, Carol, Dave]));
        await Assert.That(room.TypingText).IsEqualTo("Several people are typing…");
        chat.Apply(new TypingChanged(Room.RoomId, []));
        await Assert.That(room.TypingText).IsNull();
    }

    [Test]
    public async Task The_Composer_Reports_Typing_Until_It_Is_Empty_Or_Sent()
    {
        var session = new TypingSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(Room, null));
        var room = chat.Rooms.Single();

        room.Draft = "H";
        room.Draft = "Hi";
        room.Draft = " ";
        room.Draft = "Hello";
        await room.SendCommand.ExecuteAsync(null);

        await Assert.That(string.Join(",", session.TypingCalls)).IsEqualTo("True,True,False,True,False");
    }

    [Test]
    public async Task The_Header_Shows_The_Rooms_Member_Count()
    {
        await using var chat = new ChatViewModel(new TypingSession(), _ => { });
        chat.Apply(new RoomJoined(Room, null));
        var room = chat.Rooms.Single();
        await Assert.That(room.JoinedMemberCount).IsEqualTo(5);
        await Assert.That(room.MemberCountToolTip).IsEqualTo("5 members, 2 invited");

        chat.Apply(new RoomUpdated(Room with { JoinedMemberCount = 1, InvitedMemberCount = 0 }));
        await Assert.That(room.MemberCountToolTip).IsEqualTo("1 member");
    }

    /// <summary>Records typing calls; sending succeeds, everything else finds nothing.</summary>
    private sealed class TypingSession : TestChatSession
    {
        public List<bool> TypingCalls { get; } = [];

        public override Task SetTypingAsync(string roomId, bool isTyping, CancellationToken cancellationToken)
        {
            TypingCalls.Add(isTyping);
            return Task.CompletedTask;
        }
    }
}
