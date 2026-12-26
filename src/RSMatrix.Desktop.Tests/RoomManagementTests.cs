using RSMatrix.Desktop.Chat;
using RSMatrix.Tests;
using RSMatrix.Desktop.ViewModels;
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
    public async Task CreateRoomDialog_CreatesPublicRoomWithOptions_AndValidatesInput()
    {
        var session = new RoomManagementSession();
        await using var chat = new ChatViewModel(session, _ => { });

        chat.OpenCreateRoomDialog();
        var dialog = chat.CreateRoom!;
        await Assert.That(dialog.CreateCommand.CanExecute(null)).IsFalse();
        await Assert.That(dialog.IsPrivate).IsTrue();

        dialog.Name = " Design ";
        dialog.Topic = " Weekly notes ";
        dialog.IsPublic = true;
        dialog.AliasLocalpart = "#bad:example.org";
        await dialog.CreateCommand.ExecuteAsync(null);
        await Assert.That(dialog.ErrorText).IsNotNull();
        await Assert.That(session.CreatedRequest).IsNull();

        dialog.AliasLocalpart = "design";
        dialog.InviteUsersText = "not-a-user";
        await dialog.CreateCommand.ExecuteAsync(null);
        await Assert.That(dialog.ErrorText).IsNotNull();
        await Assert.That(session.CreatedRequest).IsNull();

        dialog.InviteUsersText = "@alice:example.org, @bob:example.org";
        dialog.ListInDirectory = true;
        await dialog.CreateCommand.ExecuteAsync(null);

        await Assert.That(chat.CreateRoom).IsNull();
        await Assert.That(session.CreatedRequest).IsNotNull();
        await Assert.That(session.CreatedRequest!.Name).IsEqualTo("Design");
        await Assert.That(session.CreatedRequest.Topic).IsEqualTo("Weekly notes");
        await Assert.That(session.CreatedRequest.IsPublic).IsTrue();
        await Assert.That(session.CreatedRequest.AliasLocalpart).IsEqualTo("design");
        await Assert.That(session.CreatedRequest.ListInDirectory).IsTrue();
        await Assert.That(session.CreatedRequest.IsEncrypted).IsFalse();
        await Assert.That(session.CreatedRequest.InviteUserIds).IsEquivalentTo(["@alice:example.org", "@bob:example.org"]);
    }

    [Test]
    public async Task CreateRoomDialog_EncryptionDefaultsOnForPrivateRooms_AndHidesForPublicAndSpaces()
    {
        var session = new RoomManagementSession();
        await using var chat = new ChatViewModel(session, _ => { });

        chat.OpenCreateRoomDialog();
        var dialog = chat.CreateRoom!;
        await Assert.That(dialog.ShowEncryptionOption).IsTrue();
        await Assert.That(dialog.IsEncrypted).IsTrue();

        dialog.IsPublic = true;
        await Assert.That(dialog.ShowEncryptionOption).IsFalse();
        dialog.IsPrivate = true;
        await Assert.That(dialog.ShowEncryptionOption).IsTrue();

        dialog.Name = "Secret";
        await dialog.CreateCommand.ExecuteAsync(null);
        await Assert.That(session.CreatedRequest!.IsEncrypted).IsTrue();

        // Can opt out for a private room.
        chat.OpenCreateRoomDialog();
        dialog = chat.CreateRoom!;
        dialog.Name = "Plain";
        dialog.IsEncrypted = false;
        await dialog.CreateCommand.ExecuteAsync(null);
        await Assert.That(session.CreatedRequest!.IsEncrypted).IsFalse();

        // Spaces never show encryption.
        chat.AskToCreateSpace();
        await Assert.That(chat.CreateRoom!.ShowEncryptionOption).IsFalse();
    }

    [Test]
    public async Task CreateRoomDialog_KeepsDialogOpenOnServerError()
    {
        var session = new RoomManagementSession { FailCreate = new InvalidOperationException("That room address is already taken.") };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.OpenCreateRoomDialog();
        var dialog = chat.CreateRoom!;
        dialog.Name = "Design";
        dialog.IsPublic = true;
        dialog.AliasLocalpart = "design";
        await dialog.CreateCommand.ExecuteAsync(null);

        await Assert.That(chat.CreateRoom).IsSameReferenceAs(dialog);
        await Assert.That(dialog.ErrorText).Contains("already taken");
    }

    [Test]
    public async Task RoomSettings_GeneralPage_SavesNameTopicAndPicture()
    {
        var session = new RoomManagementSession();
        await using var chat = new ChatViewModel(session, _ => { });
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

        chat.Apply(new RoomUpdated(model, Models.RoomChange.Avatar));
        settings.RemovePictureCommand.Execute(null);
        await Assert.That(settings.HasRoomPicture).IsFalse();
        await Assert.That(settings.SaveGeneralCommand.CanExecute(null)).IsTrue();
        await settings.SaveGeneralCommand.ExecuteAsync(null);
        await Assert.That(model.AvatarUrl).IsNull();
    }

    [Test]
    public async Task RoomSettings_GeneralPage_RespectsPermissions()
    {
        var session = new RoomManagementSession();
        await using var chat = new ChatViewModel(session, _ => { });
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
        var session = new RoomManagementSession { ServerDefaultVersion = "11" };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(General);

        chat.OpenRoomSettings(chat.Rooms.Single());
        var settings = chat.RoomSettings!;
        await Assert.That(settings.CanUpgradeRoom).IsTrue();

        settings.AskToUpgradeRoomCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        var upgradeChoice = chat.Question!.Choices.Single(c => c.Text == "Upgrade room");
        await chat.AnswerCommand.ExecuteAsync(upgradeChoice);

        await Assert.That(session.UpgradedToVersion).IsEqualTo("11");
        await Assert.That(chat.RoomSettings).IsNull();

        chat.Join(UpgradedRoom);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(UpgradedRoom.RoomId);
    }

    [Test]
    public async Task RoomSettings_AccessPage_LoadsAndTogglesDirectoryVisibility_AndRevertsOnError()
    {
        var session = new TestChatSession();
        session.Context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"visibility":"public"}"""));
        await using var chat = new ChatViewModel(session, _ => { });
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
        var session = new TestChatSession();
        session.Context.Send = (request, token) => request.RequestUri!.AbsolutePath.EndsWith("/aliases")
            ? Task.FromResult(MatrixTestContext.Json("""{"aliases":["#general:example.org","#extra:example.org"]}"""))
            : session.EchoStateAsync(request, token);
        await using var chat = new ChatViewModel(session, _ => { });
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
        chat.Apply(new RoomUpdated(settings.Room.Model, Models.RoomChange.CanonicalAlias));
        await settings.RemoveAliasAsync("#team:example.org");
        await Assert.That(session.Context.Requests.Any(r => r.Path.EndsWith("/directory/room/%23team%3Aexample.org") && r.Body == "")).IsTrue();
        await Assert.That(settings.Room.Model.CanonicalAlias?.Full).IsNull();
        await Assert.That(settings.LocalAliases.Select(a => a.Address)).DoesNotContain("#team:example.org");
    }

    [Test]
    public async Task EnableEncryption_WorksForDmAndRegularRoom_WarnsOnPublic_AndClosesSearch()
    {
        var session = new RoomManagementSession();
        await using var chat = new ChatViewModel(session, _ => { });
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
        var confirmDm = chat.Question.Choices.Single(c => c.Text == "Enable encryption");
        await chat.AnswerCommand.ExecuteAsync(confirmDm);
        await Assert.That(session.EncryptedRoomIds).Contains(dmInfo.RoomId);

        // Once encrypted, the option hides and active search on the selected room closes.
        chat.SelectedSidebarEntry = dm;
        chat.Search.Query = "hello";
        await chat.Search.SearchCommand.ExecuteAsync(null);
        await Assert.That(chat.Search.IsOpen).IsTrue();
        chat.UpdateRoom(dmInfo with { IsEncrypted = true });
        await Assert.That(dm.CanEnableEncryption).IsFalse();
        await Assert.That(chat.Search.IsOpen).IsFalse();

        // Public regular room via Room settings -> General: shows public warning and surfaces errors.
        chat.OpenRoomSettings(publicRoom);
        var settings = chat.RoomSettings!;
        await Assert.That(settings.CanEnableEncryption).IsTrue();
        settings.AskToEnableEncryptionCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.Warning).Contains("Anyone can join");
        session.FailEnableEncryption = new InvalidOperationException("Not allowed");
        var confirmPublic = chat.Question.Choices.Single(c => c.Text == "Enable encryption");
        await chat.AnswerCommand.ExecuteAsync(confirmPublic);
        await Assert.That(settings.GeneralError).Contains("Not allowed");

        // Succeeds on retry and hides once the room updates.
        session.FailEnableEncryption = null;
        settings.AskToEnableEncryptionCommand.Execute(null);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.Text == "Enable encryption"));
        await Assert.That(session.EncryptedRoomIds).Contains(publicInfo.RoomId);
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

    private sealed class RoomManagementSession : TestChatSession
    {
        public string? ServerDefaultVersion { get; set; }
        public CreateRoomRequest? CreatedRequest { get; private set; }
        public Exception? FailCreate { get; set; }
        public string? UpgradedToVersion { get; private set; }
        public List<string> EncryptedRoomIds { get; } = [];
        public Exception? FailEnableEncryption { get; set; }

        public override string? DefaultRoomVersion => ServerDefaultVersion;

        public override Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken)
        {
            if (FailCreate != null)
                return Task.FromException<string>(FailCreate);
            CreatedRequest = request;
            return Task.FromResult("!created:example.org");
        }

        public override Task<string> UpgradeRoomAsync(string roomId, string newVersion, CancellationToken cancellationToken)
        {
            UpgradedToVersion = newVersion;
            return Task.FromResult(UpgradedRoom.RoomId);
        }

        public override Task EnableEncryptionAsync(string roomId, CancellationToken cancellationToken)
        {
            if (FailEnableEncryption != null)
                return Task.FromException(FailEnableEncryption);
            EncryptedRoomIds.Add(roomId);
            return Task.CompletedTask;
        }
    }
}
