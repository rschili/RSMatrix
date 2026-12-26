using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using static RSMatrix.Desktop.Tests.TestChatSession;
using JoinRule = RSMatrix.Models.JoinRule;
using UnreadCount = RSMatrix.Models.UnreadCount;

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
        chat.Join(new TestRoom("!welcome:example.org", "welcome"));
        chat.Join(new TestRoom("!bruecke:example.org", "bruecke", NotificationCount: 2, HasUnread: true));
        chat.Apply(new SpacesChanged([
            chat.Space("!nein:example.org", "Nein", ["!welcome:example.org"], subspaces: ["!piraten:example.org"]),
            chat.Space("!piraten:example.org", "Piratenbucht", ["!bruecke:example.org"], parentSpaces: ["!nein:example.org"]),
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
            chat.Space("!nein:example.org", "Nein", []),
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
        await Assert.That(req.JoinRule).IsEqualTo(JoinRule.Restricted);
        await Assert.That(req.AllowedRoomIds).IsEquivalentTo(["!nein:example.org"]);
        await Assert.That(req.ParentSpaceId).IsEqualTo("!nein:example.org");
    }

    [Test]
    public async Task ManageRooms_MyRooms_RefreshesTreeAndChildPickerAndExcludesDms()
    {
        var session = new SpaceThreadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(new TestRoom("!a:example.org", "Alpha"));
        chat.Join(new TestRoom("!b:example.org", "Beta"));
        chat.Join(new TestRoom("!dm:example.org", "Alice", IsDirect: true));
        chat.Apply(new SpacesChanged([
            chat.Space("!space:example.org", "Team", ["!a:example.org"]),
        ]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.OpenManageRoomsCommand.Execute(null);
        var manage = chat.ManageRooms!;
        await Assert.That(manage.SpaceTreeEntries.Select(e => (e.RoomId, e.Depth, e.IsSpace)))
            .IsEquivalentTo([("!space:example.org", 0, true), ("!a:example.org", 1, false)],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Standalone rooms list omits direct messages and rooms already in spaces.
        await Assert.That(manage.StandaloneRooms.Select(e => e.RoomId)).IsEquivalentTo(["!b:example.org"]);

        // Collapsing the space hides its child row without moving the child to StandaloneRooms.
        manage.SpaceTreeEntries[0].ToggleExpandCommand.Execute(null);
        await Assert.That(manage.SpaceTreeEntries.Select(e => e.RoomId)).IsEquivalentTo(["!space:example.org"]);
        await Assert.That(manage.StandaloneRooms.Select(e => e.RoomId)).IsEquivalentTo(["!b:example.org"]);
        manage.SpaceTreeEntries[0].ToggleExpandCommand.Execute(null);

        // Adding an existing room to the space uses the inline picker.
        manage.SpaceTreeEntries[0].AddExistingRoomCommand.Execute(null);
        await Assert.That(manage.IsAddingToSpace).IsTrue();
        await Assert.That(manage.AvailableRoomsToAdd.Select(c => c.RoomId.Full)).IsEquivalentTo(["!b:example.org"]);

        // Live sync update refreshes the open Manage rooms tree.
        chat.Apply(new SpacesChanged([
            chat.Space("!space:example.org", "Team", ["!a:example.org", "!b:example.org"]),
        ]));
        await Assert.That(manage.SpaceTreeEntries.Select(e => e.RoomId))
            .IsEquivalentTo(["!space:example.org", "!a:example.org", "!b:example.org"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(manage.StandaloneRooms).IsEmpty();
        await Assert.That(manage.AvailableRoomsToAdd).IsEmpty();
        await Assert.That(manage.ConfirmAddToSpaceCommand.CanExecute(null)).IsFalse();
    }

    [Test]
    public async Task ManageRooms_Discover_LoadsSpacePagesAndJoinsSuggestedRooms()
    {
        var session = new SpaceThreadSession();
        var suggestedPreview = new ChatRoomPreview("!r1:example.org", "General", "Chat", null, null, 5,
            JoinRule.Public, IsSpace: false, IsWorldReadable: false, IsEncrypted: false,
            IsJoined: false, IsKnocked: false, CanJoinRestricted: false);
        var optionalPreview = new ChatRoomPreview("!r2:example.org", "Random", null, null, null, 2,
            JoinRule.Public, IsSpace: false, IsWorldReadable: false, IsEncrypted: false,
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
        chat.Apply(new SpacesChanged([chat.Space("!space:example.org", "Team", [])]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.OpenManageRooms(ManageRoomsPage.JoinRooms);
        var manage = chat.ManageRooms!;
        await manage.LoadSpaceRoomsAsync();

        await Assert.That(manage.SpaceEntries.Count).IsEqualTo(1);
        await Assert.That(manage.SpaceEntries[0].SpaceLabel).IsEqualTo("In Team");
        await Assert.That(manage.CanJoinSuggested).IsTrue();
        await Assert.That(manage.CanLoadMoreSpaceRooms).IsTrue();

        await manage.LoadMoreSpaceRoomsAsync();
        await Assert.That(manage.SpaceEntries.Count).IsEqualTo(2);
        await Assert.That(manage.CanLoadMoreSpaceRooms).IsFalse();

        await manage.JoinSuggestedAsync();
        await Assert.That(session.Log).IsEquivalentTo(["join-entry !r1:example.org"]);
        await Assert.That(manage.SpaceEntries[0].IsJoined).IsTrue();
        await Assert.That(manage.SpaceEntries[0].ActionText).IsEqualTo("Open");
        await Assert.That(manage.SpaceEntries[1].IsJoined).IsFalse();
    }

    [Test]
    public async Task ManageRooms_Discover_FiltersJoinedAndReplacedRooms_AndMarksUpgradedAndPending()
    {
        var session = new SpaceThreadSession();
        static ChatRoomPreview Preview(string id, string name, bool isSpace = false, bool isJoined = false, bool isKnocked = false,
            JoinRule rule = JoinRule.Public) => new(
            id, name, null, null, null, 5, rule, IsSpace: isSpace, IsWorldReadable: false,
            IsEncrypted: false, IsJoined: isJoined, IsKnocked: isKnocked, CanJoinRestricted: false);

        session.SpacePages.Add(new ChatSpaceDirectoryPage([
            new ChatSpaceDirectoryEntry(Preview("!old:example.org", "General", isJoined: true), "!space:example.org", IsSuggested: true, IsJoined: true,
                ["example.org"], _ => Task.FromResult("!old:example.org"), ReplacementRoomId: "!new:example.org", IsReplaced: true),
            new ChatSpaceDirectoryEntry(Preview("!joined:example.org", "Already In", isJoined: true), "!space:example.org", IsSuggested: false, IsJoined: true,
                ["example.org"], _ => Task.FromResult("!joined:example.org")),
            new ChatSpaceDirectoryEntry(Preview("!up:example.org", "Legacy"), "!space:example.org", IsSuggested: false, IsJoined: false,
                ["example.org"], _ => Task.FromResult("!up:example.org"), ReplacementRoomId: "!next:example.org", IsReplaced: false),
            new ChatSpaceDirectoryEntry(Preview("!knock:example.org", "Club", isKnocked: true, rule: JoinRule.Knock), "!space:example.org",
                IsSuggested: false, IsJoined: false, ["example.org"], _ => Task.FromResult("!knock:example.org")),
        ], HasMore: false, NextPage: null));

        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new SpacesChanged([chat.Space("!space:example.org", "Team", [])]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.OpenManageRooms(ManageRoomsPage.JoinRooms);
        var manage = chat.ManageRooms!;
        await manage.LoadSpaceRoomsAsync();

        var entries = manage.SpaceEntries;
        await Assert.That(entries.Select(e => e.RoomId))
            .IsEquivalentTo(["!up:example.org", "!knock:example.org"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var upgraded = entries[0];
        await Assert.That(upgraded.IsUpgraded).IsTrue();
        await Assert.That(upgraded.ActionText).IsEqualTo("Join");

        var pending = entries[1];
        await Assert.That(pending.ShowPendingBadge).IsTrue();
        await Assert.That(pending.ActionText).IsEqualTo("Cancel request");
        await Assert.That(pending.CanAct).IsTrue();
    }

    [Test]
    public async Task LeaveSpace_DetectsLastOwner_AndLeavesSelectedRoomsAndSpace()
    {
        var session = new TestChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var admins = new Models.RoomPowerLevels { UsersDefault = 100 };
        chat.Join(new TestRoom("!r1:example.org", "Solo") { Members = [session.CurrentUser], PowerLevels = admins });
        chat.Join(new TestRoom("!r2:example.org", "Shared") { Members = [session.CurrentUser, Alice], PowerLevels = admins });
        chat.Apply(new SpacesChanged([chat.Space("!space:example.org", "Team", ["!r2:example.org", "!r1:example.org"])]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.OpenLeaveSpace("!space:example.org");
        var dialog = chat.LeaveSpace!;
        await Wait.UntilAsync(() => dialog.Items[1].IsLastOwner);
        await Assert.That(dialog.Items[0].IsLastOwner).IsFalse();

        dialog.Items[0].IsSelected = true;
        var leaving = dialog.LeaveCommand.ExecuteAsync(null);
        await session.Context.Process("""{"next_batch":"left","rooms":{"leave":{"!r2:example.org":{},"!space:example.org":{}}}}""");
        await leaving.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(session.Context.Requests.Where(r => r.Path.EndsWith("/leave"))
            .Select(r => Uri.UnescapeDataString(r.Path).Split('/')[^2]))
            .IsEquivalentTo(["!r2:example.org", "!space:example.org"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ThreadsPopup_ListsThreadsWithUnreadBadges_AndOpensAndMarksThreadRead()
    {
        var session = new TestChatSession();
        var root = TextEvent("$root1", "Deploy plan");
        var thread = new Models.BundledThread { Count = 2, LatestEvent = TextEvent("$r2", "Ready!", "$root1") };
        root.Unsigned = new() { Relations = new() { Thread = thread } };
        session.RespondOnce("/threads", new { chunk = new[] { root } });
        await using var chat = new ChatViewModel(session, _ => { });
        chat.IsWindowActive = true;
        chat.Join(new TestRoom("!room:example.org", "General")
        {
            ThreadUnreadCounts = new Dictionary<string, UnreadCount>(StringComparer.Ordinal)
            {
                ["$root1"] = new(2, 1),
            },
        });
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        var room = chat.Rooms.Single();
        await Assert.That(room.HasUnreadThreads).IsTrue();
        await Assert.That(room.UnreadThreadCount).IsEqualTo(1);

        chat.Threads.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.Threads.IsLoading);
        await Assert.That(chat.Threads.IsOpen).IsTrue();
        var item = chat.Threads.Items.Single();
        await Assert.That(item.UnreadCount).IsEqualTo(2);
        await Assert.That(item.HasMention).IsTrue();
        await Assert.That(item.LatestReplyText).EndsWith(": Ready!");
        await Assert.That(item.ReplyCountText).IsEqualTo("2 replies");

        session.RespondOnce("/m.thread", new { chunk = new[] { thread.LatestEvent } });
        chat.Threads.OpenThreadCommand.Execute(item);
        await Assert.That(room.Model.ReadState.GetThreadReceipt("$root1")).IsEqualTo("$r2");
        await Assert.That(chat.Threads.IsOpen).IsFalse();
        await Assert.That(chat.SelectedConversation).IsTypeOf<ThreadViewModel>();
        var opened = (ThreadViewModel)chat.SelectedConversation!;
        await Assert.That(opened.Root?.Body).IsEqualTo("Deploy plan");
        await Assert.That(session.Context.Requests.Where(r => r.Path.Contains("/event/"))).IsEmpty();
    }

    [Test]
    public async Task ThreadsPopup_PaginatesAndFiltersParticipatedThreads()
    {
        var session = new TestChatSession();
        session.RespondOnce("/threads", new { chunk = new[] { TextEvent("$t1", "First thread") }, next_batch = "page-2" });
        session.RespondOnce("/threads", new { chunk = new[] { TextEvent("$t2", "Second thread") } });
        session.RespondOnce("/threads", new { chunk = new[] { TextEvent("$mine", "My thread") } });

        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(new TestRoom("!room:example.org", "General"));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.Threads.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.Threads.IsLoading && chat.Threads.Items.Count == 1);
        await Assert.That(chat.Threads.HasMore).IsTrue();

        await chat.Threads.LoadMoreCommand.ExecuteAsync(null);
        await Assert.That(chat.Threads.Items.Select(i => i.RootEventId).ToList())
            .IsEquivalentTo(["$t1", "$t2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chat.Threads.HasMore).IsFalse();

        chat.Threads.ParticipatedOnly = true;
        await Wait.UntilAsync(() => !chat.Threads.IsLoading);
        await Assert.That(chat.Threads.Items.Single().RootEventId).IsEqualTo("$mine");
        await Assert.That(session.Context.Requests.Last(r => r.Path.Contains("/threads")).Path).Contains("include=participated");
    }

    [Test]
    public async Task ThreadedReceipt_DoesNotOverwriteMainTimelineReceipt()
    {
        var session = new SpaceThreadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var roomInfo = new TestRoom("!room:example.org", "General");
        var mainMsg = chat.Message(roomInfo, "$main", Bob, "Main", DateTimeOffset.UtcNow);
        var threadReply = chat.Message(roomInfo, "$reply", Bob, "Reply", DateTimeOffset.UtcNow, threadRootId: "$main");

        chat.Join(roomInfo);
        chat.Receive(roomInfo, mainMsg);
        chat.Receive(roomInfo, threadReply);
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
        var space = chat.Space("!team:example.org", "Team", []);
        chat.Apply(new SpacesChanged([space]));
        chat.OpenSpaceSettings(space.SpaceId);
        var spaceSettings = chat.RoomSettings!;
        var spaceSettingsChanged = false;
        spaceSettings.PropertyChanged += (_, _) => spaceSettingsChanged = true;

        chat.Apply(new RoomLeft(space.SpaceId, new Models.RoomRemoval(TestRoomExtensions.ToRoomUser(space.Space, Bob), "cleaning up", IsBanned: true)));
        chat.Apply(new SpacesChanged([]));

        await Assert.That(chat.Issue).IsEqualTo("Bob banned you from Team: cleaning up");
        await Assert.That(chat.RoomSettings).IsNull();
        space.Space.Name = "After";
        spaceSettings.Room.Refresh();
        await Assert.That(spaceSettingsChanged).IsFalse();
    }

    private sealed class SpaceThreadSession : TestChatSession
    {
        public List<string> Log { get; } = [];
        public List<CreateRoomRequest> CreatedRooms { get; } = [];
        public List<ChatSpaceDirectoryPage> SpacePages { get; } = [];

        public override Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken)
        {
            CreatedRooms.Add(request);
            return Task.FromResult("!created:example.org");
        }

        public override Task<ChatSpaceDirectoryPage> BrowseSpaceAsync(string spaceId, int? maxDepth, bool suggestedOnly, int limit,
            CancellationToken cancellationToken)
            => Task.FromResult(SpacePages.Count == 0 ? new ChatSpaceDirectoryPage([], false, null) : SpacePageAt(0));

        private ChatSpaceDirectoryPage SpacePageAt(int index)
        {
            var page = SpacePages[index];
            var hasMore = index + 1 < SpacePages.Count;
            return page with { HasMore = hasMore, NextPage = hasMore ? _ => Task.FromResult(SpacePageAt(index + 1)) : null };
        }
    }
}
