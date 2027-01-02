using System.Net;
using System.Text.Json;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Tests;
using JoinRule = RSMatrix.Models.JoinRule;

namespace RSMatrix.Desktop.Tests;

public class RoomManagementTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private static readonly TestRoom General = new("!general:example.org", "General")
    {
        Topic = "Old topic",
        AvatarUrl = "mxc://example.org/old",
        Alias = "#general:example.org",
        RoomVersion = "10",
    };

    private static readonly TestRoom UpgradedRoom = new("!upgraded:example.org", "General")
    {
        RoomVersion = "11",
    };

    [Test]
    public async Task CreateRoomDialog_ValidatesInputAndOpensPublicRoomOnceJoined()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });

        chat.OpenCreateRoomDialog();
        var dialog = chat.CreateRoom!;
        await Assert.That(dialog.CreateCommand.CanExecute(null)).IsFalse();
        await Assert.That(dialog.IsPrivate).IsTrue();

        dialog.Name = " Design ";
        dialog.Topic = " Weekly notes ";
        dialog.IsPublic = true;
        dialog.AliasLocalpart = "#bad:example.org";
        await dialog.CreateCommand.ExecuteAsync(null);
        await Assert.That(dialog.ErrorText).Contains("address name");

        dialog.AliasLocalpart = "design";
        dialog.InviteUsersText = "not-a-user";
        await dialog.CreateCommand.ExecuteAsync(null);
        await Assert.That(dialog.ErrorText).Contains("Matrix IDs");

        var created = new TestRoom("!design:example.org", "Design");
        created.Apply(chat);
        session.RespondOnce("/createRoom", new { room_id = created.RoomId });
        dialog.InviteUsersText = "@alice:example.org, @bob:example.org; @alice:example.org";
        dialog.ListInDirectory = true;
        await dialog.CreateCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(chat.CreateRoom).IsNull();
        var body = JsonSerializer.Deserialize<JsonElement>(session.Context.Requests.Single(r => r.Path.EndsWith("/createRoom")).Body);
        await Assert.That(body.GetProperty("topic").GetString()).IsEqualTo("Weekly notes");
        await Assert.That(body.GetProperty("visibility").GetString()).IsEqualTo("public");
        await Assert.That(body.GetProperty("invite").Deserialize<string[]>()).IsEquivalentTo(["@alice:example.org", "@bob:example.org"]);
        await Assert.That(chat.SelectedConversation).IsNull();
        chat.Join(created);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(created.RoomId);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreateRoomDialog_AskToJoinSupportsAnAddressWithoutRequiringPublicListing(bool isSpace)
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        if (isSpace)
            chat.AskToCreateSpace();
        else
            chat.OpenCreateRoomDialog();
        var dialog = chat.CreateRoom!;
        dialog.IsKnock = true;
        await Assert.That(dialog.ShowAddressOptions).IsTrue();
        await Assert.That(dialog.ListInDirectory).IsFalse();
        await Assert.That(dialog.ShowEncryptionOption).IsEqualTo(!isSpace);
        await Assert.That(dialog.IsEncrypted).IsFalse();
        if (isSpace)
            dialog.ListInDirectory = true;

        dialog.Name = General.Name;
        dialog.AliasLocalpart = "general";
        General.Apply(chat).IsSpace = isSpace;
        session.RespondOnce("/createRoom", new { room_id = General.RoomId });
        await dialog.CreateCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(dialog.ErrorText).IsNull();
        var body = JsonSerializer.Deserialize<JsonElement>(session.Context.Requests.Single(r => r.Path.EndsWith("/createRoom")).Body);
        await Assert.That(body.GetProperty("room_alias_name").GetString()).IsEqualTo("general");
        await Assert.That(body.GetProperty("visibility").GetString()).IsEqualTo(isSpace ? "public" : "private");
        var rules = body.GetProperty("initial_state").EnumerateArray().Single(e => e.GetProperty("type").GetString() == "m.room.join_rules");
        await Assert.That(rules.GetProperty("content").GetProperty("join_rule").GetString()).IsEqualTo("knock");
    }

    [Test]
    public async Task CreateRoomDialog_SwitchingToPrivateAfterAddressConflictIgnoresPublicOptions()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });

        chat.OpenCreateRoomDialog();
        var dialog = chat.CreateRoom!;
        await Assert.That(dialog.ShowEncryptionOption).IsTrue();
        await Assert.That(dialog.IsEncrypted).IsFalse();

        dialog.Name = General.Name;
        dialog.IsPublic = true;
        await Assert.That(dialog.ShowEncryptionOption).IsFalse();
        dialog.AliasLocalpart = "general";
        dialog.ListInDirectory = true;
        session.DelayResponse("/createRoom").SetResult(MatrixTestContext.Json(
            """{"errcode":"M_ROOM_IN_USE","error":"Conflict"}""", HttpStatusCode.BadRequest));
        await dialog.CreateCommand.ExecuteAsync(null);
        await Assert.That(chat.CreateRoom).IsSameReferenceAs(dialog);
        await Assert.That(dialog.ErrorText).Contains("already taken");

        dialog.IsPrivate = true;
        await Assert.That(dialog.ShowEncryptionOption).IsTrue();
        await Assert.That(dialog.IsEncrypted).IsFalse();
        General.Apply(chat);
        session.RespondOnce("/createRoom", new { room_id = General.RoomId });
        await dialog.CreateCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(chat.CreateRoom).IsNull();
        var body = session.Context.Requests.Last(r => r.Path.EndsWith("/createRoom")).Body;
        await Assert.That(body).DoesNotContain("room_alias_name");
        await Assert.That(body).DoesNotContain("public");

        chat.AskToCreateSpace();
        await Assert.That(chat.CreateRoom!.ShowEncryptionOption).IsFalse();
    }

    [Test]
    public async Task RoomSettings_GeneralPage_SavesNameTopicAndPicture()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(General);

        chat.OpenRoomSettings(chat.Rooms.Single());
        var settings = chat.RoomSettings!;
        await Assert.That(settings.SaveGeneralCommand.CanExecute(null)).IsFalse();

        session.Context.Send = (request, token) => request.Method == HttpMethod.Post
            ? Task.FromResult(MatrixTestContext.Json("""{"content_uri":"mxc://example.org/new"}"""))
            : session.EchoStateAsync(request, token);
        settings.RoomName = " Engineering ";
        settings.RoomTopic = " New topic ";
        await settings.ChoosePictureAsync(OnePixelPng);
        await Assert.That(settings.SaveGeneralCommand.CanExecute(null)).IsTrue();

        await settings.SaveGeneralCommand.ExecuteAsync(null);

        var model = settings.Room.Model;
        await Assert.That(model.Name).IsEqualTo("Engineering");
        await Assert.That(model.Topic).IsEqualTo("New topic");
        await Assert.That(model.AvatarUrl).IsEqualTo("mxc://example.org/new");
        await Assert.That(settings.NewPicture).IsNull();

        chat.Apply(new Models.RoomChanged(model, Models.RoomChange.Avatar));
        settings.RemovePictureCommand.Execute(null);
        await Assert.That(settings.HasRoomPicture).IsFalse();
        await Assert.That(settings.SaveGeneralCommand.CanExecute(null)).IsTrue();
        await settings.SaveGeneralCommand.ExecuteAsync(null);
        await Assert.That(model.AvatarUrl).IsNull();
    }

    [Test]
    public async Task RoomSettings_GeneralPage_RespectsPermissions()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(General with
        {
            RestrictedEvents = ["m.room.name", "m.room.topic", "m.room.avatar", "m.room.tombstone"],
        });

        chat.OpenRoomSettings(chat.Rooms.Single());
        var settings = chat.RoomSettings!;

        await Assert.That(settings.CanChangeName).IsFalse();
        await Assert.That(settings.CanChangeTopic).IsFalse();
        await Assert.That(settings.CanChangeAvatar).IsFalse();
        await Assert.That(settings.CanUpgradeRoom).IsFalse();
    }

    [Test]
    public async Task RoomSettings_UpgradeRoom_Confirms_Upgrades_AndOpensReplacement()
    {
        using var session = new DesktopTestContext { Capabilities = new() { RoomVersions = new() { Default = "11", Available = [] } } };
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(General);

        chat.OpenRoomSettings(chat.Rooms.Single());
        var settings = chat.RoomSettings!;
        await Assert.That(settings.CanUpgradeRoom).IsTrue();

        settings.AskToUpgradeRoomCommand.Execute(null);
        await Assert.That(chat.Question?.Title).IsEqualTo("Upgrade General to version 11?");
        var upgradeChoice = chat.Question!.Choices.Single(c => c.Text == "Upgrade room");

        // The SDK already sees the replacement before Desktop processes RoomJoined.
        session.RespondOnce("/upgrade", new { replacement_room = UpgradedRoom.RoomId });
        UpgradedRoom.Apply(chat);
        settings.Room.Model.IsReplaced = true;
        await chat.Question!.AnswerCommand.ExecuteAsync(upgradeChoice).WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(chat.RoomSettings).IsNull();

        chat.Join(UpgradedRoom);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(UpgradedRoom.RoomId);
    }

    [Test]
    public async Task RoomSettings_AccessPage_LoadsAndTogglesDirectoryVisibility_AndRevertsOnError()
    {
        using var session = new DesktopTestContext();
        session.Context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"visibility":"public"}"""));
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(General);

        var settings = new RoomSettingsViewModel(chat, chat.Rooms.Single(), () => { });
        await settings.LoadAsync();
        await Assert.That(settings.IsListedInDirectory).IsTrue();

        await settings.SaveDirectoryListingAsync(false);
        await Assert.That(session.Context.Requests.Last().Body).IsEqualTo("""{"visibility":"private"}""");
        await Assert.That(settings.IsListedInDirectory).IsFalse();

        session.Context.Send = (_, _) => throw new InvalidOperationException("Not allowed");
        await settings.SaveDirectoryListingAsync(true);
        await Assert.That(settings.IsListedInDirectory).IsFalse();
        await Assert.That(settings.DirectoryListingError).Contains("Not allowed");
    }

    [Test]
    public async Task RoomSettings_AddressesPage_LoadsAddsPromotesAndRemovesAliases()
    {
        using var session = new DesktopTestContext();
        session.Context.Send = (request, token) => request.RequestUri!.AbsolutePath.EndsWith("/aliases")
            ? Task.FromResult(MatrixTestContext.Json("""{"aliases":["#general:example.org","#extra:example.org"]}"""))
            : session.EchoStateAsync(request, token);
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(General);

        var settings = new RoomSettingsViewModel(chat, chat.Rooms.Single(), () => { });
        await settings.LoadAsync();

        await Assert.That(settings.CanonicalAlias).IsEqualTo("#general:example.org");
        await Assert.That(settings.LocalAliases.Select(a => a.Address).ToList())
            .IsEquivalentTo(["#general:example.org", "#extra:example.org"]);
        await Assert.That(settings.LocalAliases.Single(a => a.Address == "#general:example.org").IsMain).IsTrue();
        await Assert.That(settings.LocalAliases.Single(a => a.Address == "#extra:example.org").CanMakeMain).IsTrue();

        // Add a local alias.
        settings.NewAliasLocalpart = "team";
        await settings.AddAliasCommand.ExecuteAsync(null);
        await Assert.That(settings.NewAliasLocalpart).IsEqualTo("");
        await Assert.That(settings.LocalAliases.Select(a => a.Address)).Contains("#team:example.org");

        // Promote #team:example.org to main address.
        await settings.SetMainAliasAsync("#team:example.org");
        await Assert.That(settings.Room.Model.CanonicalAlias?.Full).IsEqualTo("#team:example.org");

        // Removing the current main alias clears canonical alias too.
        chat.Apply(new Models.RoomChanged(settings.Room.Model, Models.RoomChange.CanonicalAlias));
        await settings.RemoveAliasAsync("#team:example.org");
        await Assert.That(session.Context.Requests.Any(r => r.Path.EndsWith("/directory/room/%23team%3Aexample.org") && r.Body == "")).IsTrue();
        await Assert.That(settings.Room.Model.CanonicalAlias?.Full).IsNull();
        await Assert.That(settings.LocalAliases.Select(a => a.Address)).DoesNotContain("#team:example.org");
    }

    [Test]
    public async Task EnableEncryption_WarnsOnlyForPublicRooms_AndClosesSearchOnSync()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var dmInfo = new TestRoom("!dm:example.org", "Alice", IsDirect: true);
        var publicInfo = General with { JoinRule = JoinRule.Public };
        chat.Join(dmInfo);
        chat.Join(publicInfo);

        var dm = chat.Rooms.Single(r => r.RoomId == dmInfo.RoomId);
        var publicRoom = chat.Rooms.Single(r => r.RoomId == publicInfo.RoomId);

        // DM via right-click menu: confirms without public-room warning.
        await Assert.That(dm.CanEnableEncryption).IsTrue();
        dm.AskToEnableEncryptionCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.Warning).IsNull();
        await chat.Question!.AnswerCommand.ExecuteAsync(chat.Question.Choices.Single(c => c.Text == "Cancel"));

        // Once encrypted, the option hides and active search on the selected room closes.
        chat.SelectedConversation = dm;
        chat.MainPane.Search.Query = "hello";
        await chat.MainPane.Search.SearchCommand.ExecuteAsync(null);
        await Assert.That(chat.MainPane.Search.IsOpen).IsTrue();
        chat.UpdateRoom(dmInfo with { IsEncrypted = true });
        await Assert.That(dm.CanEnableEncryption).IsFalse();
        await Assert.That(chat.MainPane.Search.IsOpen).IsFalse();

        // Public regular room via Room settings -> General: shows public warning.
        chat.OpenRoomSettings(publicRoom);
        var settings = chat.RoomSettings!;
        await Assert.That(settings.CanEnableEncryption).IsTrue();
        settings.AskToEnableEncryptionCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.Warning).Contains("Anyone can join");
        await chat.Question!.AnswerCommand.ExecuteAsync(chat.Question.Choices.Single(c => c.Text == "Cancel"));
        chat.UpdateRoom(publicInfo with { IsEncrypted = true });
        await Assert.That(settings.CanEnableEncryption).IsFalse();

        // Hidden without permission or on upgraded rooms.
        var noPerm = new TestRoom("!noperm:example.org", "Locked")
        {
            RestrictedEvents = ["m.room.encryption"],
        };
        chat.Join(noPerm);
        await Assert.That(chat.Rooms.Single(r => r.RoomId == noPerm.RoomId).CanEnableEncryption).IsFalse();
        chat.UpdateRoom(noPerm with { RestrictedEvents = [], IsUpgraded = true });
        await Assert.That(chat.Rooms.Single(r => r.RoomId == noPerm.RoomId).CanEnableEncryption).IsFalse();
    }
}
