using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class PowerLevelsTests
{
    private static readonly ChatRoomInfo General = new("!general:example.org", "General", IsEncrypted: false, IsDirect: false);
    private static readonly ChatUser Me = new("@me:example.org", "Me");
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");
    private static readonly ChatUser Carol = new("@carol:example.org", "Carol");
    private static readonly ChatUser Creator = new("@creator:example.org", "Creator");

    [Test]
    public async Task PermissionsPage_OrdersMembers_LocksCreatorsAndPeers_AndSavesRoleChanges()
    {
        var session = new PowerLevelsSession
        {
            Members =
            [
                new(Bob, IsInvited: false, Role: ChatRole.User),
                new(Alice, IsInvited: false, Role: ChatRole.Moderator),
                new(Carol, IsInvited: false, Role: ChatRole.Admin),
                new(Me, IsInvited: false, Role: ChatRole.Admin),
                new(Creator, IsInvited: false, Role: ChatRole.Creator),
            ],
            PowerLevels = new ChatPowerLevels
            {
                Creators = new HashSet<string>(StringComparer.Ordinal) { Creator.UserId },
                Users = new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    [Me.UserId] = 100,
                    [Carol.UserId] = 100,
                    [Alice.UserId] = 50,
                },
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));

        var settings = new RoomSettingsViewModel(chat, chat.Rooms.Single(), () => { });
        await settings.LoadAsync();
        var page = settings.PermissionsPage;

        await Assert.That(page.CanEdit).IsTrue();
        await Assert.That(page.Members.Select(m => m.User.UserId).ToList())
            .IsEquivalentTo([Creator.UserId, Carol.UserId, Me.UserId, Alice.UserId, Bob.UserId]);

        var creatorRow = page.Members.Single(m => m.User.UserId == Creator.UserId);
        var carolRow = page.Members.Single(m => m.User.UserId == Carol.UserId);
        var meRow = page.Members.Single(m => m.User.UserId == Me.UserId);
        var aliceRow = page.Members.Single(m => m.User.UserId == Alice.UserId);
        var bobRow = page.Members.Single(m => m.User.UserId == Bob.UserId);

        await Assert.That(creatorRow.IsCreator).IsTrue();
        await Assert.That(creatorRow.CanChange).IsFalse();
        await Assert.That(carolRow.CanChange).IsFalse();
        await Assert.That(meRow.CanChange).IsTrue();
        await Assert.That(meRow.TagText).IsEqualTo("You");
        await Assert.That(aliceRow.CanChange).IsTrue();
        await Assert.That(bobRow.CanChange).IsTrue();

        // Promoting Bob from Member to Moderator saves right away without confirmation.
        bobRow.SelectedOption = bobRow.Options.Single(o => o.Level == 50);
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.PowerLevels.Users[Bob.UserId]).IsEqualTo(50);

        // Demoting Alice back to Member removes her from Users (since 0 == UsersDefault).
        aliceRow = page.Members.Single(m => m.User.UserId == Alice.UserId);
        aliceRow.SelectedOption = aliceRow.Options.Single(o => o.Level == 0);
        await Assert.That(session.PowerLevels.Users.ContainsKey(Alice.UserId)).IsFalse();
    }

    [Test]
    public async Task PermissionsPage_ConfirmsAdminPromotion_AndRevertsOnCancel()
    {
        var session = new PowerLevelsSession
        {
            Members =
            [
                new(Me, IsInvited: false, Role: ChatRole.Admin),
                new(Alice, IsInvited: false, Role: ChatRole.Moderator),
            ],
            PowerLevels = new ChatPowerLevels
            {
                Users = new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    [Me.UserId] = 100,
                    [Alice.UserId] = 50,
                },
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));

        var settings = new RoomSettingsViewModel(chat, chat.Rooms.Single(), () => { });
        await settings.LoadAsync();
        var aliceRow = settings.PermissionsPage.Members.Single(m => m.User.UserId == Alice.UserId);

        aliceRow.SelectedOption = aliceRow.Options.Single(o => o.Level == 100);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.Title).Contains("Alice");
        await Assert.That(session.SaveCount).IsEqualTo(0);

        // Cancelling reverts the dropdown without saving.
        await chat.AnswerCommand.ExecuteAsync(chat.Question.Choices[0]);
        await Assert.That(aliceRow.SelectedOption.Level).IsEqualTo(50);
        await Assert.That(session.SaveCount).IsEqualTo(0);

        // Confirming saves Admin.
        aliceRow.SelectedOption = aliceRow.Options.Single(o => o.Level == 100);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[1]);
        await Assert.That(session.SaveCount).IsEqualTo(1);
        await Assert.That(session.PowerLevels.Users[Alice.UserId]).IsEqualTo(100);
    }

    [Test]
    public async Task PermissionsPage_ConfirmsSelfDemotion_WarnsWhenLastAdmin()
    {
        var session = new PowerLevelsSession
        {
            Members =
            [
                new(Me, IsInvited: false, Role: ChatRole.Admin),
                new(Alice, IsInvited: false, Role: ChatRole.User),
            ],
            PowerLevels = new ChatPowerLevels
            {
                Users = new Dictionary<string, long>(StringComparer.Ordinal) { [Me.UserId] = 100 },
                Events = new Dictionary<string, long>(StringComparer.Ordinal) { ["m.room.power_levels"] = 100 },
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));

        var settings = new RoomSettingsViewModel(chat, chat.Rooms.Single(), () => { });
        await settings.LoadAsync();
        var meRow = settings.PermissionsPage.Members.Single(m => m.User.UserId == Me.UserId);

        meRow.SelectedOption = meRow.Options.Single(o => o.Level == 50);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.Title).IsEqualTo("Demote yourself?");
        await Assert.That(chat.Question.Warning).Contains("only admin");

        await chat.AnswerCommand.ExecuteAsync(chat.Question.Choices[1]);
        await Assert.That(session.PowerLevels.Users[Me.UserId]).IsEqualTo(50);
    }

    [Test]
    public async Task PermissionsPage_UpdatesActionLevels_PreservesCustomLevels_AndRevertsOnError()
    {
        var session = new PowerLevelsSession
        {
            Members = [new(Me, IsInvited: false, Role: ChatRole.Admin)],
            PowerLevels = new ChatPowerLevels
            {
                Users = new Dictionary<string, long>(StringComparer.Ordinal) { [Me.UserId] = 100 },
                EventsDefault = 0,
                Invite = 0,
                Kick = 75,
                Events = new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["m.room.message"] = 0,
                    ["m.room.name"] = 50,
                },
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));

        var settings = new RoomSettingsViewModel(chat, chat.Rooms.Single(), () => { });
        await settings.LoadAsync();
        var page = settings.PermissionsPage;

        // Custom level 75 on Kick is preserved and labeled clearly.
        var kickRow = page.MemberPermissions.Single(r => r.Title == "Remove people");
        await Assert.That(kickRow.SelectedOption.Level).IsEqualTo(75);
        await Assert.That(kickRow.SelectedOption.Label).IsEqualTo("Custom (75)");

        // Updating Send messages updates both EventsDefault and explicit m.room.message override.
        var sendRow = page.MessagePermissions.Single(r => r.Title == "Send messages");
        await page.ApplyPermissionAsync(sendRow, 50);
        await Assert.That(session.PowerLevels.EventsDefault).IsEqualTo(50);
        await Assert.That(session.PowerLevels.Events["m.room.message"]).IsEqualTo(50);
        await Assert.That(session.PowerLevels.Kick).IsEqualTo(75);

        // Updating Pin messages and @room.
        var pinRow = page.MessagePermissions.Single(r => r.Title == "Pin messages");
        await page.ApplyPermissionAsync(pinRow, 100);
        await Assert.That(session.PowerLevels.Events["m.room.pinned_events"]).IsEqualTo(100);

        var notifyRow = page.MessagePermissions.Single(r => r.Title == "Notify @room");
        await page.ApplyPermissionAsync(notifyRow, 0);
        await Assert.That(session.PowerLevels.RoomNotification).IsEqualTo(0);

        // Error reverts the row and shows ErrorText.
        session.FailSave = new InvalidOperationException("Forbidden");
        var nameRow = page.DetailPermissions.Single(r => r.Title == "Change name");
        nameRow.SelectedOption = nameRow.Options.Single(o => o.Level == 100);
        await Assert.That(page.ErrorText).Contains("Forbidden");
        await Assert.That(nameRow.SelectedOption.Level).IsEqualTo(50);
    }

    [Test]
    public async Task PermissionsPage_ForSpace_ShowsManageRooms_AndHidesMessages()
    {
        var session = new PowerLevelsSession
        {
            Members = [new(Me, IsInvited: false, Role: ChatRole.Admin)],
            PowerLevels = new ChatPowerLevels
            {
                Users = new Dictionary<string, long>(StringComparer.Ordinal) { [Me.UserId] = 100 },
                StateDefault = 50,
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        var space = new ChatSpaceInfo("!space:example.org", "Team", null, []);
        var settings = RoomSettingsViewModel.ForSpace(chat, space, () => { });
        await settings.LoadAsync();

        var page = settings.PermissionsPage;
        await Assert.That(page.ShowMessagesSection).IsFalse();
        await Assert.That(page.MessagePermissions).IsEmpty();
        await Assert.That(page.DetailsSectionTitle).IsEqualTo("Space details");
        var manageRooms = page.DetailPermissions.Single(r => r.Title == "Manage rooms");
        await page.ApplyPermissionAsync(manageRooms, 100);
        await Assert.That(session.PowerLevels.Events["m.space.child"]).IsEqualTo(100);
    }

    [Test]
    public async Task PowerLevelsChanged_RefreshesOpenSettingsAndMemberList()
    {
        var session = new PowerLevelsSession
        {
            Members =
            [
                new(Me, IsInvited: false, Role: ChatRole.Admin),
                new(Alice, IsInvited: false, Role: ChatRole.User),
            ],
            PowerLevels = new ChatPowerLevels
            {
                Users = new Dictionary<string, long>(StringComparer.Ordinal) { [Me.UserId] = 100 },
                Invite = 0,
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));
        chat.SelectedSidebarEntry = chat.Rooms.Single();
        chat.IsMemberListOpen = true;
        var loadsBefore = session.GetMembersCount;

        chat.OpenRoomSettings(chat.Rooms.Single());
        await chat.RoomSettings!.LoadAsync();
        var loadsAfterSettings = session.GetMembersCount;

        session.PowerLevels = session.PowerLevels with { Invite = 50 };
        chat.Apply(new PowerLevelsChanged(General.RoomId));

        await Assert.That(chat.RoomSettings.PermissionsPage.MemberPermissions.Single(r => r.Title == "Invite people").SelectedOption.Level)
            .IsEqualTo(50);
        await Assert.That(session.GetMembersCount).IsGreaterThan(loadsAfterSettings);
        await Assert.That(loadsAfterSettings).IsGreaterThan(loadsBefore);
    }

    [Test]
    public async Task PermissionsPage_ReadOnlyWithoutChangePowerLevelsPermission()
    {
        var session = new PowerLevelsSession
        {
            Members = [new(Me, IsInvited: false, Role: ChatRole.Moderator)],
            PowerLevels = new ChatPowerLevels
            {
                Users = new Dictionary<string, long>(StringComparer.Ordinal) { [Me.UserId] = 50 },
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General with
        {
            Permissions = ChatRoomPermissions.All with { ChangePowerLevels = false },
        }, null));

        var settings = new RoomSettingsViewModel(chat, chat.Rooms.Single(), () => { });
        await settings.LoadAsync();
        var page = settings.PermissionsPage;

        await Assert.That(page.CanEdit).IsFalse();
        await Assert.That(page.Members.All(m => !m.CanChange)).IsTrue();
        await Assert.That(page.MessagePermissions.All(r => !r.CanChange)).IsTrue();
        await Assert.That(page.MemberPermissions.All(r => !r.CanChange)).IsTrue();
        await Assert.That(page.DetailPermissions.All(r => !r.CanChange)).IsTrue();
    }

    [Test]
    public async Task PermissionsPage_SendMessagesReadsEventOverrideForPlainAndEncryptedRooms()
    {
        var session = new PowerLevelsSession
        {
            Members = [new(Me, IsInvited: false, Role: ChatRole.Admin)],
            PowerLevels = new ChatPowerLevels
            {
                Users = new Dictionary<string, long>(StringComparer.Ordinal) { [Me.UserId] = 100 },
                EventsDefault = 0,
                Events = new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["m.room.message"] = 50,
                    ["m.room.encrypted"] = 100,
                },
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));
        chat.Apply(new RoomJoined(General with { RoomId = "!secret:example.org", IsEncrypted = true }, null));

        var plainSettings = new RoomSettingsViewModel(chat, chat.Rooms.Single(r => r.RoomId == General.RoomId), () => { });
        await plainSettings.LoadAsync();
        var plainSend = plainSettings.PermissionsPage.MessagePermissions.Single(r => r.Title == "Send messages");
        await Assert.That(plainSend.SelectedOption.Level).IsEqualTo(50);

        var encryptedSettings = new RoomSettingsViewModel(chat, chat.Rooms.Single(r => r.RoomId == "!secret:example.org"), () => { });
        await encryptedSettings.LoadAsync();
        var encryptedSend = encryptedSettings.PermissionsPage.MessagePermissions.Single(r => r.Title == "Send messages");
        await Assert.That(encryptedSend.SelectedOption.Level).IsEqualTo(100);

        // Lowering back to Member updates both EventsDefault and the explicit event overrides.
        encryptedSend.SelectedOption = encryptedSend.Options.Single(o => o.Level == 0);
        await Assert.That(session.PowerLevels.EventsDefault).IsEqualTo(0);
        await Assert.That(session.PowerLevels.Events["m.room.message"]).IsEqualTo(0);
        await Assert.That(session.PowerLevels.Events["m.room.encrypted"]).IsEqualTo(0);
    }

    [Test]
    public async Task PermissionsPage_IgnoresOverlappingSaveWhileSaving()
    {
        var firstSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new PowerLevelsSession
        {
            Members =
            [
                new(Me, IsInvited: false, Role: ChatRole.Admin),
                new(Bob, IsInvited: false, Role: ChatRole.User),
            ],
            PowerLevels = new ChatPowerLevels
            {
                Users = new Dictionary<string, long>(StringComparer.Ordinal) { [Me.UserId] = 100 },
            },
            HoldSave = firstSave,
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(General, null));

        using var settings = new RoomSettingsViewModel(chat, chat.Rooms.Single(), () => { });
        await settings.LoadAsync();
        var page = settings.PermissionsPage;
        var bobRow = page.Members.Single(m => m.User.UserId == Bob.UserId);
        var inviteRow = page.MemberPermissions.Single(r => r.Title == "Invite people");

        var firstTask = page.ApplyMemberRoleAsync(bobRow, 50);
        await Assert.That(page.IsSaving).IsTrue();

        // A second overlapping save is ignored and reverts rather than sending a conflicting PUT.
        inviteRow.SelectedOption = inviteRow.Options.Single(o => o.Level == 100);
        await Assert.That(session.SaveCount).IsEqualTo(1);
        await Assert.That(inviteRow.SelectedOption.Level).IsEqualTo(inviteRow.SavedLevel);

        firstSave.SetResult();
        await firstTask;
        await Assert.That(page.IsSaving).IsFalse();
        await Assert.That(session.PowerLevels.Users[Bob.UserId]).IsEqualTo(50);
    }

    private sealed class PowerLevelsSession : TestChatSession
    {
        public ChatPowerLevels PowerLevels { get; set; } = new();
        public List<ChatMember> Members { get; set; } = [];
        public Exception? FailSave { get; set; }
        public TaskCompletionSource? HoldSave { get; set; }
        public int SaveCount { get; private set; }
        public int GetMembersCount { get; private set; }

        public override Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
        {
            GetMembersCount++;
            return Task.FromResult<IReadOnlyList<ChatMember>>(Members);
        }

        public override ChatPowerLevels GetPowerLevels(string roomId) => PowerLevels;

        public override async Task SetPowerLevelsAsync(string roomId, ChatPowerLevels powerLevels, CancellationToken cancellationToken)
        {
            if (FailSave != null)
                throw FailSave;
            SaveCount++;
            if (HoldSave != null)
                await HoldSave.Task;
            PowerLevels = powerLevels;
        }
    }
}
