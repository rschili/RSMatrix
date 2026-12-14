using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class SpaceAndThreadTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");

    [Test]
    public async Task NestedSpaces_ShowRootInSpaceBar_AndCollapsibleSubspacesInSidebar()
    {
        var session = new SpaceThreadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(new ChatRoomInfo("!welcome:example.org", "welcome", false, false), null));
        chat.Apply(new RoomJoined(new ChatRoomInfo("!bruecke:example.org", "bruecke", false, false, NotificationCount: 2, HasUnread: true), null));
        chat.Apply(new SpacesChanged([
            new ChatSpaceInfo("!nein:example.org", "Nein", null, ["!welcome:example.org"], SubspaceIds: ["!piraten:example.org"]),
            new ChatSpaceInfo("!piraten:example.org", "Piratenbucht", null, ["!bruecke:example.org"], ParentSpaceIds: ["!nein:example.org"]),
        ]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        // Only root space appears in the space bar, not the nested subspace.
        var spaceGroups = chat.RoomGroups.Where(g => g.IsSpace).ToList();
        await Assert.That(spaceGroups.Count).IsEqualTo(1);
        await Assert.That(spaceGroups[0].Id).IsEqualTo("!nein:example.org");
        await Assert.That(spaceGroups[0].HasUnread).IsTrue();

        chat.SelectedRoomGroup = spaceGroups[0];
        await Assert.That(chat.SidebarEntries.Count).IsEqualTo(3);
        await Assert.That(((RoomViewModel)chat.SidebarEntries[0]).RoomId).IsEqualTo("!welcome:example.org");
        var header = (SubspaceHeaderViewModel)chat.SidebarEntries[1];
        await Assert.That(header.Name).IsEqualTo("Piratenbucht");
        await Assert.That(header.IsCollapsed).IsFalse();
        await Assert.That(((RoomViewModel)chat.SidebarEntries[2]).RoomId).IsEqualTo("!bruecke:example.org");

        // Collapsing the subspace hides its rooms and shows the unread dot on the header.
        chat.SelectedSidebarEntry = header;
        await Assert.That(header.IsCollapsed).IsTrue();
        await Assert.That(header.ShowCollapsedUnreadDot).IsTrue();
        await Assert.That(chat.SidebarEntries.Count).IsEqualTo(2);
    }

    [Test]
    public async Task CreateRoomInSpace_DefaultsToSpaceMembersRestrictedRule()
    {
        var session = new SpaceThreadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new SpacesChanged([
            new ChatSpaceInfo("!nein:example.org", "Nein", null, []),
        ]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.AskToCreateRoomInSpace("!nein:example.org");
        var dialog = chat.CreateRoom!;
        await Assert.That(dialog.HasSpaceMembersOption).IsTrue();
        await Assert.That(dialog.IsSpaceMembers).IsTrue();
        dialog.Name = "bruecke";
        await dialog.CreateCommand.ExecuteAsync(null);

        var req = session.CreatedRooms.Single();
        await Assert.That(req.Name).IsEqualTo("bruecke");
        await Assert.That(req.JoinRule).IsEqualTo(ChatJoinRule.Restricted);
        await Assert.That(req.AllowedRoomIds).IsEquivalentTo(["!nein:example.org"]);
        await Assert.That(req.ParentSpaceId).IsEqualTo("!nein:example.org");
    }

    [Test]
    public async Task SpaceSettings_AddsAndRemovesChildren_AndUpdatesOnSpacesChanged()
    {
        var session = new SpaceThreadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(new ChatRoomInfo("!a:example.org", "Alpha", false, false), null));
        chat.Apply(new RoomJoined(new ChatRoomInfo("!b:example.org", "Beta", false, false), null));
        chat.Apply(new SpacesChanged([
            new ChatSpaceInfo("!space:example.org", "Team", null, ["!a:example.org"]),
        ]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.OpenSpaceSettings("!space:example.org");
        var settings = chat.RoomSettings!;
        await Assert.That(settings.IsSpace).IsTrue();
        await Assert.That(settings.SpaceChildren.Select(c => c.RoomId)).IsEquivalentTo(["!a:example.org"]);
        await Assert.That(settings.AvailableRoomsToAdd.Select(c => c.RoomId)).IsEquivalentTo(["!b:example.org"]);

        await settings.AddSpaceChildCommand.ExecuteAsync(null);
        await Assert.That(session.Log).Contains("add-child !space:example.org !b:example.org");

        // Live sync update refreshes the open Space settings dialog.
        chat.Apply(new SpacesChanged([
            new ChatSpaceInfo("!space:example.org", "Team", null, ["!a:example.org", "!b:example.org"]),
        ]));
        await Assert.That(settings.SpaceChildren.Select(c => c.RoomId)).IsEquivalentTo(["!a:example.org", "!b:example.org"]);
    }

    [Test]
    public async Task SpaceDirectory_LoadsPagesAndJoinsSuggestedRooms()
    {
        var session = new SpaceThreadSession();
        var suggestedPreview = new ChatRoomPreview("!r1:example.org", "General", "Chat", null, null, 5,
            ChatJoinRule.Public, IsSpace: false, IsWorldReadable: false, IsEncrypted: false,
            IsJoined: false, IsKnocked: false, CanJoinRestricted: false);
        var optionalPreview = new ChatRoomPreview("!r2:example.org", "Random", null, null, null, 2,
            ChatJoinRule.Public, IsSpace: false, IsWorldReadable: false, IsEncrypted: false,
            IsJoined: false, IsKnocked: false, CanJoinRestricted: false);
        session.SpacePages.Add(new ChatSpaceDirectoryPage([
            new ChatSpaceDirectoryEntry(suggestedPreview, "!space:example.org", IsSuggested: true, IsJoined: false, ["example.org"],
                _ => { session.Log.Add("join-entry !r1:example.org"); return Task.FromResult("!r1:example.org"); }),
        ], HasMore: true, NextPage: null));
        session.SpacePages.Add(new ChatSpaceDirectoryPage([
            new ChatSpaceDirectoryEntry(optionalPreview, "!space:example.org", IsSuggested: false, IsJoined: false, ["example.org"],
                _ => { session.Log.Add("join-entry !r2:example.org"); return Task.FromResult("!r2:example.org"); }),
        ], HasMore: false, NextPage: null));

        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new SpacesChanged([new ChatSpaceInfo("!space:example.org", "Team", null, [])]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.OpenSpaceDirectory("!space:example.org", afterJoin: true);
        var dialog = chat.SpaceDirectory!;
        await dialog.LoadAsync();
        await Assert.That(dialog.Entries.Count).IsEqualTo(1);
        await Assert.That(dialog.CanJoinSuggested).IsTrue();
        await Assert.That(dialog.CanLoadMore).IsTrue();

        await dialog.LoadMoreAsync();
        await Assert.That(dialog.Entries.Count).IsEqualTo(2);
        await Assert.That(dialog.CanLoadMore).IsFalse();

        await dialog.JoinSuggestedAsync();
        await Assert.That(session.Log).IsEquivalentTo(["join-entry !r1:example.org"]);
        await Assert.That(dialog.Entries[0].IsJoined).IsTrue();
        await Assert.That(dialog.Entries[1].IsJoined).IsFalse();
    }

    [Test]
    public async Task SpaceDirectory_MarksReplacedUpgradedAndJoinedRooms()
    {
        var session = new SpaceThreadSession();
        static ChatRoomPreview Preview(string id, string name, bool isSpace = false, bool isJoined = true) => new(
            id, name, null, null, null, 5, ChatJoinRule.Public, IsSpace: isSpace, IsWorldReadable: false,
            IsEncrypted: false, IsJoined: isJoined, IsKnocked: false, CanJoinRestricted: false);

        session.SpacePages.Add(new ChatSpaceDirectoryPage([
            new ChatSpaceDirectoryEntry(Preview("!old:example.org", "General"), "!space:example.org", IsSuggested: true, IsJoined: true,
                ["example.org"], _ => Task.FromResult("!old:example.org"), ReplacementRoomId: "!new:example.org", IsReplaced: true),
            new ChatSpaceDirectoryEntry(Preview("!new:example.org", "General"), "!space:example.org", IsSuggested: false, IsJoined: true,
                ["example.org"], _ => Task.FromResult("!new:example.org")),
            new ChatSpaceDirectoryEntry(Preview("!up:example.org", "Legacy"), "!space:example.org", IsSuggested: false, IsJoined: true,
                ["example.org"], _ => Task.FromResult("!up:example.org"), ReplacementRoomId: "!next:example.org", IsReplaced: false),
            new ChatSpaceDirectoryEntry(Preview("!sub:example.org", "Sub", isSpace: true), "!space:example.org", IsSuggested: false, IsJoined: true,
                ["example.org"], _ => Task.FromResult("!sub:example.org")),
        ], HasMore: false, NextPage: null));

        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new SpacesChanged([new ChatSpaceInfo("!space:example.org", "Team", null, [])]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.OpenSpaceDirectory("!space:example.org");
        var dialog = chat.SpaceDirectory!;
        await dialog.LoadAsync();

        var replaced = dialog.Entries[0];
        await Assert.That(replaced.IsReplaced).IsTrue();
        await Assert.That(replaced.IsUpgraded).IsFalse();
        await Assert.That(replaced.ShowJoinedBadge).IsFalse();
        await Assert.That(replaced.ShowActionButton).IsFalse();
        await Assert.That(replaced.CanAct).IsFalse();

        var active = dialog.Entries[1];
        await Assert.That(active.IsReplaced).IsFalse();
        await Assert.That(active.ShowJoinedBadge).IsTrue();
        await Assert.That(active.ShowActionButton).IsTrue();
        await Assert.That(active.ActionText).IsEqualTo("Open");

        var upgraded = dialog.Entries[2];
        await Assert.That(upgraded.IsReplaced).IsFalse();
        await Assert.That(upgraded.IsUpgraded).IsTrue();
        await Assert.That(upgraded.ShowJoinedBadge).IsTrue();
        await Assert.That(upgraded.ShowActionButton).IsTrue();
        await Assert.That(upgraded.ActionText).IsEqualTo("Open");

        var joinedSubspace = dialog.Entries[3];
        await Assert.That(joinedSubspace.ShowJoinedBadge).IsTrue();
        await Assert.That(joinedSubspace.ShowActionButton).IsFalse();
        await Assert.That(joinedSubspace.CanAct).IsFalse();
    }

    [Test]
    public async Task LeaveSpace_DetectsLastOwner_AndLeavesSelectedRoomsAndSpace()
    {
        var session = new SpaceThreadSession
        {
            MembersByRoom =
            {
                ["!r1:example.org"] = [new ChatMember(new ChatUser("@me:example.org", "Me"), false, Role: ChatRole.Creator)],
                ["!r2:example.org"] = [
                    new ChatMember(new ChatUser("@me:example.org", "Me"), false, Role: ChatRole.Admin),
                    new ChatMember(Alice, false, Role: ChatRole.Admin),
                ],
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(new ChatRoomInfo("!r1:example.org", "Solo", false, false), null));
        chat.Apply(new RoomJoined(new ChatRoomInfo("!r2:example.org", "Shared", false, false), null));
        chat.Apply(new SpacesChanged([new ChatSpaceInfo("!space:example.org", "Team", null, ["!r1:example.org", "!r2:example.org"])]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.OpenLeaveSpace("!space:example.org");
        var dialog = chat.LeaveSpace!;
        await Task.Delay(50);
        await Assert.That(dialog.Items.Single(i => i.RoomId == "!r1:example.org").IsLastOwner).IsTrue();
        await Assert.That(dialog.Items.Single(i => i.RoomId == "!r2:example.org").IsLastOwner).IsFalse();

        dialog.Items.Single(i => i.RoomId == "!r2:example.org").IsSelected = true;
        await dialog.LeaveCommand.ExecuteAsync(null);
        await Assert.That(session.Log).IsEquivalentTo(["leave !r2:example.org", "leave !space:example.org"]);
    }

    [Test]
    public async Task ThreadsPopup_ListsThreadsWithUnreadBadges_AndOpensAndMarksThreadRead()
    {
        var root1 = new ChatMessage("!room:example.org", "$root1", Alice, DateTimeOffset.UtcNow, ChatMessageKind.Text,
            "Deploy plan", PlainTextParser.Parse("Deploy plan"), false,
            Thread: new ChatThreadSummary(2, new ChatMessage("!room:example.org", "$r2", Bob, DateTimeOffset.UtcNow,
                ChatMessageKind.Text, "Ready!", PlainTextParser.Parse("Ready!"), false, ThreadRootId: "$root1"), true));
        var session = new SpaceThreadSession
        {
            ThreadPages = [new ChatThreadsPage([root1], HasMore: false, NextPage: null)],
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.IsWindowActive = true;
        chat.Apply(new RoomJoined(new ChatRoomInfo("!room:example.org", "General", false, false,
            NotificationCount: 2, MentionCount: 1, HasUnread: true)
        {
            ThreadUnreadCounts = new Dictionary<string, ChatUnreadCount>(StringComparer.Ordinal)
            {
                ["$root1"] = new(2, 1),
            },
        }, null));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        var room = chat.Rooms.Single();
        await Assert.That(room.HasUnreadThreads).IsTrue();
        await Assert.That(room.UnreadThreadCount).IsEqualTo(1);

        chat.Threads.ToggleCommand.Execute(null);
        await Task.Delay(50);
        await Assert.That(chat.Threads.IsOpen).IsTrue();
        await Assert.That(chat.Threads.Items.Count).IsEqualTo(1);
        var item = chat.Threads.Items[0];
        await Assert.That(item.UnreadCount).IsEqualTo(2);
        await Assert.That(item.HasMention).IsTrue();
        await Assert.That(item.ReplyCountText).IsEqualTo("2 replies");

        chat.Threads.OpenThreadCommand.Execute(item);
        await Task.Delay(50);
        await Assert.That(chat.Threads.IsOpen).IsFalse();
        await Assert.That(chat.SelectedConversation).IsTypeOf<ThreadViewModel>();
        await Assert.That(((ThreadViewModel)chat.SelectedConversation!).RootEventId).IsEqualTo("$root1");
        await Assert.That(session.Log).Contains("mark-thread-read !room:example.org $root1");
    }

    [Test]
    public async Task ThreadedReceipt_DoesNotOverwriteMainTimelineReceipt()
    {
        var session = new SpaceThreadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var roomInfo = new ChatRoomInfo("!room:example.org", "General", false, false);
        var mainMsg = new ChatMessage("!room:example.org", "$main", Bob, DateTimeOffset.UtcNow, ChatMessageKind.Text,
            "Main", PlainTextParser.Parse("Main"), false);
        var threadReply = new ChatMessage("!room:example.org", "$reply", Bob, DateTimeOffset.UtcNow, ChatMessageKind.Text,
            "Reply", PlainTextParser.Parse("Reply"), false, ThreadRootId: "$main");

        chat.Apply(new RoomJoined(roomInfo, null));
        chat.Apply(new MessageReceived(roomInfo, mainMsg));
        chat.Apply(new MessageReceived(roomInfo, threadReply));
        chat.Apply(new ReceiptReceived("!room:example.org", "$main", Alice));
        chat.Apply(new ReceiptReceived("!room:example.org", "$reply", Alice, ThreadRootId: "$main"));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        var room = chat.Rooms.Single();
        var mainVm = room.Timeline.Messages.Find("$main")!;
        var replyVm = room.Timeline.Messages.Find("$reply")!;
        await Assert.That(mainVm.ReadBy.Select(u => u.UserId)).Contains(Alice.UserId);
        await Assert.That(replyVm.ReadBy.Select(u => u.UserId)).Contains(Alice.UserId);
    }

    [Test]
    public async Task SpaceRemoval_ShowsRemovalNotice_AndClosesOpenSpaceSettings()
    {
        var session = new SpaceThreadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var space = new ChatSpaceInfo("!team:example.org", "Team", null, [], [], []);
        chat.Apply(new SpacesChanged([space]));
        chat.OpenSpaceSettings(space.SpaceId);
        var spaceSettings = chat.RoomSettings!;
        var spaceSettingsChanged = false;
        spaceSettings.PropertyChanged += (_, _) => spaceSettingsChanged = true;

        chat.Apply(new RoomLeft(space.SpaceId, new ChatRemoval(Bob, "cleaning up", IsBanned: true)));
        chat.Apply(new SpacesChanged([]));

        await Assert.That(chat.Issue).IsEqualTo("Bob banned you from Team: cleaning up");
        await Assert.That(chat.RoomSettings).IsNull();
        spaceSettings.Room.Update(new ChatRoomInfo(space.SpaceId, "After", false, false) { ExplicitName = "After" });
        await Assert.That(spaceSettingsChanged).IsFalse();
    }

    private sealed class SpaceThreadSession : TestChatSession
    {
        public List<string> Log { get; } = [];
        public List<CreateRoomRequest> CreatedRooms { get; } = [];
        public List<ChatSpaceDirectoryPage> SpacePages { get; } = [];
        public List<ChatThreadsPage> ThreadPages { get; init; } = [];
        public Dictionary<string, IReadOnlyList<ChatMember>> MembersByRoom { get; } = new(StringComparer.Ordinal);

        public override Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken)
        {
            CreatedRooms.Add(request);
            return Task.FromResult("!created:example.org");
        }

        public override Task AddSpaceChildAsync(string spaceId, string childRoomId, bool suggested, CancellationToken cancellationToken)
        {
            Log.Add($"add-child {spaceId} {childRoomId}");
            return Task.CompletedTask;
        }

        public override Task RemoveSpaceChildAsync(string spaceId, string childRoomId, CancellationToken cancellationToken)
        {
            Log.Add($"remove-child {spaceId} {childRoomId}");
            return Task.CompletedTask;
        }

        public override Task LeaveRoomAsync(string roomId, CancellationToken cancellationToken)
        {
            Log.Add($"leave {roomId}");
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
            => Task.FromResult(MembersByRoom.GetValueOrDefault(roomId) ?? []);

        public override Task<ChatSpaceDirectoryPage> BrowseSpaceAsync(string spaceId, int? maxDepth, bool suggestedOnly, int limit,
            CancellationToken cancellationToken)
            => Task.FromResult(SpacePages.Count == 0 ? new ChatSpaceDirectoryPage([], false, null) : SpacePageAt(0));

        private ChatSpaceDirectoryPage SpacePageAt(int index)
        {
            var page = SpacePages[index];
            var hasMore = index + 1 < SpacePages.Count;
            return page with { HasMore = hasMore, NextPage = hasMore ? _ => Task.FromResult(SpacePageAt(index + 1)) : null };
        }

        public override Task<ChatThreadsPage> GetThreadsAsync(string roomId, bool participatedOnly, int limit, CancellationToken cancellationToken)
            => Task.FromResult(ThreadPages.Count == 0 ? new ChatThreadsPage([], false, null) : ThreadPages[0]);

        public override Task MarkThreadAsReadAsync(string roomId, string threadRootId, CancellationToken cancellationToken)
        {
            Log.Add($"mark-thread-read {roomId} {threadRootId}");
            return Task.CompletedTask;
        }
    }
}
