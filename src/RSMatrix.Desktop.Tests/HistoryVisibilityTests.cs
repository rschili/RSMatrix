using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class HistoryVisibilityTests
{
    private static readonly ChatRoomInfo General = new("!general:example.org", "General", IsEncrypted: false, IsDirect: false);

    private static RoomSettingsViewModel OpenSettings(ChatViewModel chat, ChatRoomInfo room)
    {
        chat.Apply(new RoomJoined(room, null));
        chat.OpenRoomSettings(chat.Rooms.Single());
        return chat.RoomSettings!;
    }

    [Test]
    public async Task Choosing_A_Setting_Saves_It_Right_Away()
    {
        var session = new HistorySession();
        await using var chat = new ChatViewModel(session, _ => { });
        var settings = OpenSettings(chat, General);
        await Assert.That(settings.IsSharedHistory).IsTrue();

        settings.IsInvitedHistory = true;
        await WaitUntil(() => !settings.IsSavingHistoryVisibility);

        await Assert.That(session.Saved).IsEquivalentTo([ChatHistoryVisibility.Invited]);
        await Assert.That((settings.IsInvitedHistory, settings.IsSharedHistory)).IsEqualTo((true, false));
        await Assert.That(settings.HistoryVisibilityError).IsNull();
    }

    [Test]
    public async Task A_Refused_Change_Shows_The_Error_And_The_Rooms_Setting()
    {
        var session = new HistorySession { Failure = new InvalidOperationException("Not allowed") };
        await using var chat = new ChatViewModel(session, _ => { });
        var settings = OpenSettings(chat, General with { HistoryVisibility = ChatHistoryVisibility.Joined });

        settings.IsWorldReadableHistory = true;
        await WaitUntil(() => !settings.IsSavingHistoryVisibility);

        await Assert.That(settings.HistoryVisibilityError).IsEqualTo("Saving failed: Not allowed");
        await Assert.That((settings.IsJoinedHistory, settings.IsWorldReadableHistory)).IsEqualTo((true, false));
    }

    [Test]
    public async Task A_Change_From_Another_App_Shows_While_The_Dialog_Is_Open()
    {
        await using var chat = new ChatViewModel(new HistorySession(), _ => { });
        var settings = OpenSettings(chat, General);

        chat.Apply(new RoomUpdated(General with { HistoryVisibility = ChatHistoryVisibility.WorldReadable }));

        await Assert.That(settings.IsWorldReadableHistory).IsTrue();
        await Assert.That(settings.Room.IsWorldReadable).IsTrue();
    }

    [Test]
    public async Task Without_The_Right_The_Setting_Cant_Be_Changed()
    {
        await using var chat = new ChatViewModel(new HistorySession(), _ => { });
        var settings = OpenSettings(chat, General with { Permissions = ChatRoomPermissions.All with { ChangeHistoryVisibility = false } });

        await Assert.That(settings.CanChangeHistoryVisibility).IsFalse();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }

    private sealed class HistorySession : TestChatSession
    {
        public List<ChatHistoryVisibility> Saved { get; } = [];
        public Exception? Failure { get; init; }

        public override Task SetHistoryVisibilityAsync(string roomId, ChatHistoryVisibility visibility, CancellationToken cancellationToken)
        {
            if (Failure != null)
                return Task.FromException(Failure);
            Saved.Add(visibility);
            return Task.CompletedTask;
        }
    }
}
