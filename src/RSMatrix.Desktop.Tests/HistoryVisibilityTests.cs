using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using HistoryVisibility = RSMatrix.Models.HistoryVisibility;

namespace RSMatrix.Desktop.Tests;

public class HistoryVisibilityTests
{
    private static readonly TestRoom General = new("!general:example.org", "General");

    private static RoomSettingsViewModel OpenSettings(ChatViewModel chat, TestRoom room)
    {
        chat.Join(room);
        chat.OpenRoomSettings(chat.Rooms.Single());
        return chat.RoomSettings!;
    }

    [Test]
    public async Task Choosing_A_Setting_Saves_It_Right_Away()
    {
        var session = new TestChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var settings = OpenSettings(chat, General);
        await Assert.That(settings.IsSharedHistory).IsTrue();

        session.Context.Send = session.EchoStateAsync;
        settings.IsInvitedHistory = true;
        await WaitUntil(() => !settings.IsSavingHistoryVisibility);

        await Assert.That(settings.Room.Model.HistoryVisibility).IsEqualTo(HistoryVisibility.Invited);
        await Assert.That((settings.IsInvitedHistory, settings.IsSharedHistory)).IsEqualTo((true, false));
        await Assert.That(settings.HistoryVisibilityError).IsNull();
    }

    [Test]
    public async Task A_Refused_Change_Shows_The_Error_And_The_Rooms_Setting()
    {
        var session = new TestChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var settings = OpenSettings(chat, General with { HistoryVisibility = HistoryVisibility.Joined });

        session.Context.Send = (_, _) => throw new InvalidOperationException("Not allowed");
        settings.IsWorldReadableHistory = true;
        await WaitUntil(() => !settings.IsSavingHistoryVisibility);

        await Assert.That(settings.HistoryVisibilityError).IsEqualTo("Saving failed: Not allowed");
        await Assert.That((settings.IsJoinedHistory, settings.IsWorldReadableHistory)).IsEqualTo((true, false));
    }

    [Test]
    public async Task A_Change_From_Another_App_Shows_While_The_Dialog_Is_Open()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var settings = OpenSettings(chat, General);

        chat.UpdateRoom(General with { HistoryVisibility = HistoryVisibility.WorldReadable });

        await Assert.That(settings.IsWorldReadableHistory).IsTrue();
        await Assert.That(settings.Room.IsWorldReadable).IsTrue();
    }

    [Test]
    public async Task Without_The_Right_The_Setting_Cant_Be_Changed()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        var settings = OpenSettings(chat, General with { RestrictedEvents = ["m.room.history_visibility"] });

        await Assert.That(settings.CanChangeHistoryVisibility).IsFalse();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }
}
