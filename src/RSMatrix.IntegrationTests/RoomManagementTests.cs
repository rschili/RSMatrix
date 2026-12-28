using System.Text.Json.Nodes;
using RSMatrix.Http;
using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class RoomManagementTests
{
    // Minimal valid 1x1 transparent PNG.
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    [Test, MatrixDataSource]
    public async Task RoomDetails_NameTopicAvatar_UpdateAndClear_AndSyncToMembers(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var ct = server.CancellationToken;

        UserId.TryParse($"@{bobName}:localhost", out var bobId);
        var room = await alice.CreateRoomAsync("Initial", invite: [bobId!], cancellationToken: ct);
        await AcceptInviteAsync(bob, room.RoomId.Full, ct);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId) && c.Room.IsJoined, ct)).Room;

        await Assert.That(room.Permissions.ChangeName).IsTrue();
        await Assert.That(room.Permissions.ChangeTopic).IsTrue();
        await Assert.That(room.Permissions.ChangeAvatar).IsTrue();
        await Assert.That(room.Permissions.ChangeCanonicalAlias).IsTrue();
        await Assert.That(room.Permissions.Upgrade).IsTrue();

        await Assert.That(bobsRoom.Permissions.ChangeName).IsFalse();
        await Assert.That(bobsRoom.Permissions.ChangeTopic).IsFalse();
        await Assert.That(bobsRoom.Permissions.ChangeAvatar).IsFalse();
        await Assert.That(bobsRoom.Permissions.ChangeCanonicalAlias).IsFalse();
        await Assert.That(bobsRoom.Permissions.Upgrade).IsFalse();

        await room.SetNameAsync("Design", ct);
        await Assert.That(room.Name).IsEqualTo("Design");
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && c.Change == RoomChange.Name && bobsRoom.Name == "Design", ct);

        await room.SetTopicAsync("Weekly sync", ct);
        await Assert.That(room.Topic).IsEqualTo("Weekly sync");
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && c.Change == RoomChange.Topic && bobsRoom.Topic == "Weekly sync", ct);

        using var png = new MemoryStream(OnePixelPng);
        await room.SetAvatarAsync(png, "image/png", "icon.png", ct);
        await Assert.That(room.AvatarUrl).StartsWith("mxc://");
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && c.Change == RoomChange.Avatar && bobsRoom.AvatarUrl == room.AvatarUrl, ct);

        await room.SetNameAsync(null, ct);
        await Assert.That(room.Name).IsNull();
        await room.SetTopicAsync("", ct);
        await Assert.That(room.Topic).IsNull();
        await room.RemoveAvatarAsync(ct);
        await Assert.That(room.AvatarUrl).IsNull();
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && c.Change == RoomChange.Avatar && bobsRoom.AvatarUrl == null, ct);
    }

    [Test, MatrixDataSource]
    public async Task RoomAliases_AndDirectoryVisibility(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var ct = server.CancellationToken;

        UserId.TryParse($"@{bobName}:localhost", out var bobId);
        var unique = Guid.NewGuid().ToString("N")[..10];
        var room = await alice.CreateRoomAsync($"DirRoom-{unique}", invite: [bobId!], joinRule: JoinRule.Public, listInDirectory: true, cancellationToken: ct);
        await AcceptInviteAsync(bob, room.RoomId.Full, ct);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId) && c.Room.IsJoined, ct)).Room;

        await Assert.That(await room.IsListedInDirectoryAsync(ct)).IsTrue();
        var directory = await bob.BrowseRoomDirectoryAsync(searchTerm: $"DirRoom-{unique}", cancellationToken: ct);
        await Assert.That(directory.Rooms.Select(r => r.RoomId)).Contains(room.RoomId);

        await room.SetListedInDirectoryAsync(false, ct);
        await Assert.That(await room.IsListedInDirectoryAsync(ct)).IsFalse();

        var primary = await room.AddAliasAsync($"main-{unique}", ct);
        var alt = await room.AddAliasAsync($"alt-{unique}", ct);
        var local = await room.GetLocalAliasesAsync(ct);
        await Assert.That(local).Contains(primary);
        await Assert.That(local).Contains(alt);

        await room.SetCanonicalAliasAsync(primary, [alt], ct);
        await Assert.That(room.CanonicalAlias).IsEqualTo(primary);
        await Assert.That(room.AltAliases).IsEquivalentTo([alt]);
        await ReceiveUpdateAsync<RoomChanged>(bob,
            c => c.Room == bobsRoom && c.Change == RoomChange.CanonicalAlias && Equals(bobsRoom.CanonicalAlias, primary), ct);

        await room.SetCanonicalAliasAsync(null, cancellationToken: ct);
        await Assert.That(room.CanonicalAlias).IsNull();
        await Assert.That(room.AltAliases).IsEmpty();

        await room.RemoveAliasAsync(primary, ct);
        await room.RemoveAliasAsync(alt, ct);
        await Assert.That(await room.GetLocalAliasesAsync(ct)).IsEmpty();
    }

    [Test, MatrixDataSource]
    public async Task UpgradeRoom_UpgradesToServerDefaultVersion_AndReplacesOldRoom(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var alice = await server.LoginClientAsync(aliceName);
        var ct = server.CancellationToken;

        var defaultVersion = alice.Capabilities.DefaultRoomVersion;
        await Assert.That(defaultVersion).IsNotNull();
        var olderVersion = defaultVersion == "10" ? "9" : "10";

        // Create a room on an older version directly, then upgrade it via Room.UpgradeAsync.
        var created = await MatrixHelper.PostCreateRoomAsync(alice.HttpClientParameters, new JsonObject
        {
            ["name"] = "Legacy Room",
            ["room_version"] = olderVersion,
        }, ct);
        var oldRoom = (await ReceiveUpdateAsync<RoomChanged>(alice, c => c.Room.RoomId.Full == created.RoomId && c.Room.IsJoined, ct)).Room;
        await Assert.That(oldRoom.RoomVersion).IsEqualTo(olderVersion);

        var upgraded = await oldRoom.UpgradeAsync(defaultVersion!, ct);

        await Assert.That(upgraded.RoomVersion).IsEqualTo(defaultVersion);
        await Assert.That(oldRoom.IsReplaced).IsTrue();
        await Assert.That(oldRoom.ReplacementRoomId).IsEqualTo(upgraded.RoomId);
        await Assert.That(alice.Rooms.Select(r => r.RoomId)).Contains(upgraded.RoomId);
        await Assert.That(alice.Rooms.Select(r => r.RoomId)).DoesNotContain(oldRoom.RoomId);
    }
}
