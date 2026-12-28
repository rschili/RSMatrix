using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class ModerationTests
{
    [Test, MatrixDataSource]
    public async Task Ban_RemovesTheMember_WhoLearnsWhyAndShowsUpAsBanned_UntilUnbanned(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        UserId.TryParse($"@{bobName}:localhost", out var bobId);

        var room = await alice.CreateRoomAsync("Book club", invite: [bobId!], cancellationToken: server.CancellationToken);
        await AcceptInviteAsync(bob, room.RoomId.Full, server.CancellationToken);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId), server.CancellationToken)).Room;
        await ReceiveUpdateAsync<RoomChanged>(alice, c => c.Room == room && c.Change == RoomChange.Members, server.CancellationToken);
        await Assert.That(room.Permissions.CanBan(bobId!)).IsTrue();
        await Assert.That(bobsRoom.Permissions.CanKick(alice.CurrentUser.UserId)).IsFalse();

        await room.BanAsync(bobId!, "Spoilers", server.CancellationToken);

        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && !c.Room.IsJoined, server.CancellationToken);
        await Assert.That(bobsRoom.Removal?.RemovedBy.User.UserId).IsEqualTo(alice.CurrentUser.UserId);
        await Assert.That(bobsRoom.Removal?.Reason).IsEqualTo("Spoilers");
        await Assert.That(bobsRoom.Removal?.IsBanned).IsTrue();

        var ban = (await room.GetBannedUsersAsync(server.CancellationToken)).Single();
        await Assert.That(ban.User.User.UserId).IsEqualTo(bobId!);
        await Assert.That(ban.BannedBy?.User.UserId).IsEqualTo(alice.CurrentUser.UserId);
        await Assert.That(ban.Reason).IsEqualTo("Spoilers");

        await room.UnbanAsync(bobId!, cancellationToken: server.CancellationToken);
        await ReceiveUpdateAsync<RoomChanged>(alice, c => c.Room == room && c.Change == RoomChange.Members
            && room.Users[bobId!].Membership != Membership.Ban, server.CancellationToken);
        await Assert.That(await room.GetBannedUsersAsync(server.CancellationToken)).IsEmpty();
    }

    [Test, MatrixDataSource]
    public async Task Kick_TellsTheMemberWhoRemovedThem(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        UserId.TryParse($"@{bobName}:localhost", out var bobId);

        var room = await alice.CreateRoomAsync("Book club", invite: [bobId!], cancellationToken: server.CancellationToken);
        await AcceptInviteAsync(bob, room.RoomId.Full, server.CancellationToken);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId), server.CancellationToken)).Room;

        await room.KickAsync(bobId!, cancellationToken: server.CancellationToken);

        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && !c.Room.IsJoined, server.CancellationToken);
        await Assert.That(bobsRoom.Removal).IsEqualTo(new RoomRemoval(bobsRoom.Users[alice.CurrentUser.UserId], null, IsBanned: false));
    }

    [Test, MatrixDataSource]
    public async Task IgnoredUser_TheirMessagesStopComing_AndAnotherLoginLearnsOfIt(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var bobsOtherLogin = await server.LoginClientAsync(bobName);
        UserId.TryParse($"@{bobName}:localhost", out var bobId);

        var room = await alice.CreateRoomAsync("Book club", invite: [bobId!], cancellationToken: server.CancellationToken);
        await AcceptInviteAsync(bob, room.RoomId.Full, server.CancellationToken);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId), server.CancellationToken)).Room;
        var hello = await room.SendMessageAsync("Hello");
        await ReceiveAsync(bob, hello, server.CancellationToken);

        await bob.IgnoreUserAsync(alice.CurrentUser.UserId, server.CancellationToken);
        await ReceiveUpdateAsync<IgnoredUsersChanged>(bobsOtherLogin, _ => true, server.CancellationToken);
        await Assert.That(bobsOtherLogin.IgnoredUsers).Contains(alice.CurrentUser.UserId);
        await Assert.That(await bobsRoom.GetMessagesAsync(10, cancellationToken: server.CancellationToken)).IsEmpty();

        await room.SendMessageAsync("Can you hear me?");
        var marker = await bobsRoom.SendMessageAsync("Quiet in here");
        var received = await ReceiveAsync(bob, m => m.Id == marker || m.Sender.User.UserId.Equals(alice.CurrentUser.UserId), server.CancellationToken);
        await Assert.That(received.Id).IsEqualTo(marker);

        await bob.UnignoreUserAsync(alice.CurrentUser.UserId, server.CancellationToken);
        await Assert.That((await bobsRoom.GetMessagesAsync(10, cancellationToken: server.CancellationToken)).Select(m => m.Id)).Contains(hello);
    }

    [Test, MatrixDataSource]
    public async Task MutedUser_TheirMessagesStillArrive_WithoutNotifications_AndAnotherLoginLearnsOfIt(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var bobsOtherLogin = await server.LoginClientAsync(bobName);
        UserId.TryParse($"@{bobName}:localhost", out var bobId);

        var room = await alice.CreateRoomAsync("Bot channel", invite: [bobId!], cancellationToken: server.CancellationToken);
        await AcceptInviteAsync(bob, room.RoomId.Full, server.CancellationToken);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId), server.CancellationToken)).Room;
        await bobsRoom.SetNotificationModeAsync(RoomNotificationMode.AllMessages, server.CancellationToken);

        await bob.NotificationSettings.MuteUserAsync(alice.CurrentUser.UserId, server.CancellationToken);
        await ReceiveUpdateAsync<NotificationSettingsChanged>(bobsOtherLogin,
            _ => bobsOtherLogin.NotificationSettings.MutedUsers.Contains(alice.CurrentUser.UserId),
            server.CancellationToken);
        await Assert.That(bobsOtherLogin.NotificationSettings.MutedUsers).Contains(alice.CurrentUser.UserId);

        var mutedMessage = await room.SendMessageAsync("Noisy bot message");
        await ReceiveAsync(bob, mutedMessage, server.CancellationToken);
        await Assert.That(bobsRoom.NotificationCount).IsEqualTo(0);

        await bob.NotificationSettings.UnmuteUserAsync(alice.CurrentUser.UserId, server.CancellationToken);
        var unmutedMessage = await room.SendMessageAsync("Normal message");
        await ReceiveAsync(bob, unmutedMessage, server.CancellationToken);
        await Assert.That(bobsRoom.NotificationCount).IsGreaterThan(0);
    }
}
