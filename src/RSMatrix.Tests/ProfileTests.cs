using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class ProfileTests
{
    private const string Me = "@bot:example.org";

    private static string OwnMember(string id, string displayName)
        => Event(id, "m.room.member", $$"""{"membership":"join","displayname":"{{displayName}}"}""", Me, extra: $$""","state_key":"{{Me}}" """);

    private static string Sync(params string[] timeline)
        => $$"""{"next_batch":"next","rooms":{"join":{"!room:example.org":{"timeline":{"events":[""" + string.Join(",", timeline) + "]}}}}}";

    private static void ServeProfile(MatrixTestContext context, string displayName)
        => context.Send = (request, _) => Task.FromResult(MatrixTestContext.Json(request.RequestUri!.AbsolutePath.Contains("/profile/")
            ? $$"""{"displayname":"{{displayName}}"}"""
            : "{}"));

    [Test]
    public async Task GetUser_UpdatesTheKnownProfileWithoutChangingRoomNames()
    {
        using var context = new MatrixTestContext();
        var id = UserId.Parse("@alice:example.org");
        var user = context.Client.GetOrAddUser(id);
        var member = context.Client.GetOrAddUser(user, context.Room());
        member.RoomName = "Alice here";
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"displayname":"Alice","avatar_url":"mxc://example.org/a"}"""));

        await Assert.That(await context.Client.GetUserAsync(id)).IsSameReferenceAs(user);
        await Assert.That(context.Requests.Single().Path).IsEqualTo("/_matrix/client/v3/profile/%40alice%3Aexample.org");
        await Assert.That(context.Client.GetKnownUser(id)?.ProfileName).IsEqualTo("Alice");
        await Assert.That(user.AvatarUrl).IsEqualTo("mxc://example.org/a");
        await Assert.That(member.DisplayName).IsEqualTo("Alice here");
    }

    [Test]
    public async Task GetUser_DistinguishesAnEmptyProfileFromAMissingOne()
    {
        using var context = new MatrixTestContext();
        var id = UserId.Parse("@alice:example.org");
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Unknown"}""", System.Net.HttpStatusCode.NotFound));
        await Assert.That(await context.Client.GetUserAsync(id)).IsNull();
        await Assert.That(context.Client.GetKnownUser(id)).IsNull();

        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        var user = await context.Client.GetUserAsync(id);
        await Assert.That(user).IsNotNull();
        await Assert.That(user!.ProfileName).IsNull();
    }

    [Test]
    public async Task SetAvatar_UploadsThePicture_AndPutsItsUriIntoTheProfile()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) => Task.FromResult(MatrixTestContext.Json(request.RequestUri!.AbsolutePath.Contains("/upload")
            ? """{"content_uri":"mxc://example.org/me"}"""
            : "{}"));

        await context.Client.SetAvatarAsync(new MemoryStream([1, 2, 3]), "image/png", "me.png");

        await Assert.That(context.Requests[0].Path).StartsWith("/_matrix/media/v3/upload");
        await Assert.That(context.Requests[1].Path).IsEqualTo("/_matrix/client/v3/profile/%40bot%3Aexample.org/avatar_url");
        await Assert.That(context.Requests[1].Body).IsEqualTo("""{"avatar_url":"mxc://example.org/me"}""");
        await Assert.That(context.Client.CurrentUser.AvatarUrl).IsEqualTo("mxc://example.org/me");
    }

    [Test]
    public async Task RemoveAvatar_DeletesTheProfileField()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        context.Client.CurrentUser.AvatarUrl = "mxc://example.org/me";

        await context.Client.RemoveAvatarAsync();

        await Assert.That(context.Requests.Single().Path).IsEqualTo("/_matrix/client/v3/profile/%40bot%3Aexample.org/avatar_url");
        await Assert.That(context.Client.CurrentUser.AvatarUrl).IsNull();
    }

    [Test]
    public async Task OwnMemberEventChange_ReadsTheProfileAgain_AndReportsWhatChanged()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(OwnMember("$m1", "Bot")));
        context.ReadUpdates();
        ServeProfile(context, "Robot");

        await context.Process(Sync(OwnMember("$m2", "Robot")));

        var change = context.ReadUpdates().Select(u => u.Value).OfType<ProfileChanged>().Single();
        await Assert.That(change.User.DisplayName).IsEqualTo("Robot");
        await Assert.That(context.Requests.Single().Path).IsEqualTo("/_matrix/client/v3/profile/%40bot%3Aexample.org");
    }

    [Test]
    public async Task NameForOneRoom_LeavesTheProfileAlone()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(OwnMember("$m1", "Bot")));
        context.ReadUpdates();
        context.Client.CurrentUser.ProfileName = "Bot";
        ServeProfile(context, "Bot");

        await context.Process(Sync(OwnMember("$m2", "Bot in here")));

        await Assert.That(context.ReadUpdates().Select(u => u.Value).OfType<ProfileChanged>()).IsEmpty();
        await Assert.That(context.Client.CurrentUser.DisplayName).IsEqualTo("Bot");
    }
}
