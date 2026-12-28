using RSMatrix.Models;
using TUnit.Assertions.Enums;

namespace RSMatrix.IntegrationTests;

public class SearchTests
{
    [Test, MatrixDataSource]
    public async Task Search_FindsMessagesAndEdits_AndJumpingThereWalksForwardToTheNewest(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var token = server.CancellationToken;
        var aliceName = await server.RegisterUserAsync("alice");
        var alice = await server.LoginClientAsync(aliceName);
        var room = await alice.CreateRoomAsync("Ops", cancellationToken: token);

        var editedId = await room.SendMessageAsync("The rollout script failed");
        await room.EditMessageAsync(editedId, "The deploy script works now", cancellationToken: token);
        List<string> sentIds = [editedId];
        for (var i = 0; i < 40; i++)
            sentIds.Add(await room.SendMessageAsync($"Filler {i}"));
        var secondId = await room.SendMessageAsync("Second deploy done");
        sentIds.Add(secondId);
        for (var i = 0; i < 10; i++)
            sentIds.Add(await room.SendMessageAsync($"Later {i}"));

        // A new login holds only the newest messages, so the first ones are far back.
        var newLogin = await server.LoginClientAsync(aliceName);
        var newRoom = newLogin.Rooms.Single(r => r.RoomId.Equals(room.RoomId));

        var page = await newRoom.SearchMessagesAsync("deploy", cancellationToken: token);
        await Assert.That(page.Messages.Select(m => m.Id)).IsEquivalentTo([secondId, editedId], CollectionOrdering.Matching);
        await Assert.That(page.Messages[1].Body).IsEqualTo("The deploy script works now");
        await Assert.That(page.Highlights).Contains("deploy");

        var around = await newRoom.GetMessagesAroundAsync(editedId, 10, token);
        await Assert.That(around.Select(m => m.Id)).Contains(editedId);
        List<Message> loaded = [.. around];
        while (true)
        {
            var newer = await newRoom.GetNewerMessagesAsync(10, loaded[^1], token);
            loaded.AddRange(newer);
            if (newer.Count < 10)
                break;
        }
        await Assert.That(loaded.Select(m => m.Id).SkipWhile(id => id != editedId)).IsEquivalentTo(sentIds, CollectionOrdering.Matching);
    }
}
