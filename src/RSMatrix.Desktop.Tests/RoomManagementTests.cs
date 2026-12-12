using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class RoomManagementTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private static readonly ChatRoomInfo General = new("!general:example.org", "General", IsEncrypted: false, IsDirect: false)
    {
        ExplicitName = "General",
        Topic = "Old topic",
        RoomAvatarUrl = "mxc://example.org/old",
        Alias = "#general:example.org",
        RoomVersion = "10",
    };

    private static readonly ChatRoomInfo UpgradedRoom = new("!upgraded:example.org", "General", IsEncrypted: false, IsDirect: false)
    {
        ExplicitName = "General",
        RoomVersion = "11",
    };

    [Test]
    public async Task CreateRoomDialog_CreatesPublicRoomWithOptions_AndValidatesInput()
    {
        var session = new RoomManagementSession();
        await using var chat = new ChatViewModel(session, _ => { });

        chat.AskToCreateRoomCommand.Execute(null);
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
        await Assert.That(session.CreatedRequest.InviteUserIds).IsEquivalentTo(["@alice:example.org", "@bob:example.org"]);
    }

    [Test]
    public async Task CreateRoomDialog_KeepsDialogOpenOnServerError()
    {
        var session = new RoomManagementSession { FailCreate = new InvalidOperationException("That room address is already taken.") };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.AskToCreateRoomCommand.Execute(null);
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
        chat.Apply(new RoomJoined(General, null));

        chat.OpenRoomSettings(chat.Rooms.Single());
        var settings = chat.RoomSettings!;
        await Assert.That(settings.SaveGeneralCommand.CanExecute(null)).IsFalse();

        settings.RoomName = " Engineering ";
        settings.RoomTopic = " New topic ";
        await settings.ChoosePictureAsync(OnePixelPng);
        await Assert.That(settings.SaveGeneralCommand.CanExecute(null)).IsTrue();

        await settings.SaveGeneralCommand.ExecuteAsync(null);

        await Assert.That(session.SavedName).IsEqualTo("Engineering");
        await Assert.That(session.SavedTopic).IsEqualTo("New topic");
        await Assert.That(session.SavedAvatar).IsNotNull();
        await Assert.That(settings.NewPicture).IsNull();

        // Removing existing picture enables Save and calls RemoveRoomAvatarAsync.
        settings.RemovePictureCommand.Execute(null);
        await Assert.That(settings.HasRoomPicture).IsFalse();
        await Assert.That(settings.SaveGeneralCommand.CanExecute(null)).IsTrue();
        await settings.SaveGeneralCommand.ExecuteAsync(null);
        await Assert.That(session.AvatarRemoved).IsTrue();
    }

    [Test]
    public async Task RoomSettings_GeneralPage_RespectsPermissions()
    {
        var session = new RoomManagementSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General with
        {
            Permissions = ChatRoomPermissions.All with { ChangeName = false, ChangeTopic = false, ChangeAvatar = false, Upgrade = false },
        }, null));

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
        chat.Apply(new RoomJoined(General, null));

        chat.OpenRoomSettings(chat.Rooms.Single());
        var settings = chat.RoomSettings!;
        await Assert.That(settings.CanUpgradeRoom).IsTrue();

        settings.AskToUpgradeRoomCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        var upgradeChoice = chat.Question!.Choices.Single(c => c.Text == "Upgrade room");
        await chat.AnswerCommand.ExecuteAsync(upgradeChoice);

        await Assert.That(session.UpgradedToVersion).IsEqualTo("11");
        await Assert.That(chat.RoomSettings).IsNull();

        chat.Apply(new RoomJoined(UpgradedRoom, null));
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(UpgradedRoom.RoomId);
    }

    [Test]
    public async Task RoomSettings_AccessPage_LoadsAndTogglesDirectoryVisibility_AndRevertsOnError()
    {
        var session = new RoomManagementSession { ListedInDirectory = true };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));

        var settings = new RoomSettingsViewModel(chat, chat.Rooms.Single(), () => { });
        await settings.LoadAsync();
        await Assert.That(settings.IsListedInDirectory).IsTrue();

        await settings.SaveDirectoryListingAsync(false);
        await Assert.That(session.ListedInDirectory).IsFalse();
        await Assert.That(settings.IsListedInDirectory).IsFalse();

        session.FailDirectory = new InvalidOperationException("Not allowed");
        await settings.SaveDirectoryListingAsync(true);
        await Assert.That(settings.IsListedInDirectory).IsFalse();
        await Assert.That(settings.DirectoryListingError).Contains("Not allowed");
    }

    [Test]
    public async Task RoomSettings_AddressesPage_LoadsAddsPromotesAndRemovesAliases()
    {
        var session = new RoomManagementSession
        {
            LocalAliases = ["#general:example.org", "#extra:example.org"],
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));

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
        await Assert.That(session.CanonicalAliasSet).IsEqualTo("#team:example.org");

        // Removing the current main alias clears canonical alias too.
        chat.Apply(new RoomUpdated(General with { Alias = "#team:example.org" }));
        await settings.RemoveAliasAsync("#team:example.org");
        await Assert.That(session.RemovedAliases).Contains("#team:example.org");
        await Assert.That(session.CanonicalAliasSet).IsNull();
        await Assert.That(settings.LocalAliases.Select(a => a.Address)).DoesNotContain("#team:example.org");
    }

    private sealed class RoomManagementSession : TestChatSession
    {
        public string? ServerDefaultVersion { get; set; }
        public CreateRoomRequest? CreatedRequest { get; private set; }
        public Exception? FailCreate { get; set; }
        public string? SavedName { get; private set; }
        public string? SavedTopic { get; private set; }
        public EncodedImage? SavedAvatar { get; private set; }
        public bool AvatarRemoved { get; private set; }
        public bool ListedInDirectory { get; set; }
        public Exception? FailDirectory { get; set; }
        public List<string> LocalAliases { get; set; } = [];
        public List<string> RemovedAliases { get; } = [];
        public string? CanonicalAliasSet { get; private set; }
        public string? UpgradedToVersion { get; private set; }

        public override string? DefaultRoomVersion => ServerDefaultVersion;

        public override Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken)
        {
            if (FailCreate != null)
                return Task.FromException<string>(FailCreate);
            CreatedRequest = request;
            return Task.FromResult("!created:example.org");
        }

        public override Task SetRoomNameAsync(string roomId, string? name, CancellationToken cancellationToken)
        {
            SavedName = name;
            return Task.CompletedTask;
        }

        public override Task SetRoomTopicAsync(string roomId, string? topic, CancellationToken cancellationToken)
        {
            SavedTopic = topic;
            return Task.CompletedTask;
        }

        public override Task SetRoomAvatarAsync(string roomId, EncodedImage picture, CancellationToken cancellationToken)
        {
            SavedAvatar = picture;
            return Task.CompletedTask;
        }

        public override Task RemoveRoomAvatarAsync(string roomId, CancellationToken cancellationToken)
        {
            AvatarRemoved = true;
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<string>> GetRoomLocalAliasesAsync(string roomId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([.. LocalAliases]);

        public override Task<string> AddRoomAliasAsync(string roomId, string localpart, CancellationToken cancellationToken)
        {
            var alias = $"#{localpart}:{ServerDomain}";
            LocalAliases.Add(alias);
            return Task.FromResult(alias);
        }

        public override Task RemoveRoomAliasAsync(string roomId, string alias, CancellationToken cancellationToken)
        {
            RemovedAliases.Add(alias);
            LocalAliases.Remove(alias);
            return Task.CompletedTask;
        }

        public override Task SetRoomCanonicalAliasAsync(string roomId, string? alias, IReadOnlyList<string> altAliases, CancellationToken cancellationToken)
        {
            CanonicalAliasSet = alias;
            return Task.CompletedTask;
        }

        public override Task<bool> IsRoomListedInDirectoryAsync(string roomId, CancellationToken cancellationToken)
            => Task.FromResult(ListedInDirectory);

        public override Task SetRoomListedInDirectoryAsync(string roomId, bool listed, CancellationToken cancellationToken)
        {
            if (FailDirectory != null)
                return Task.FromException(FailDirectory);
            ListedInDirectory = listed;
            return Task.CompletedTask;
        }

        public override Task<string> UpgradeRoomAsync(string roomId, string newVersion, CancellationToken cancellationToken)
        {
            UpgradedToVersion = newVersion;
            return Task.FromResult(UpgradedRoom.RoomId);
        }
    }
}
