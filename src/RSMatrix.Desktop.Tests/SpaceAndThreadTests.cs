using System.Text.Json;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Tests;
using JoinRule = RSMatrix.Models.JoinRule;
using RoomRole = RSMatrix.Models.RoomRole;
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
    public async Task ManageRooms_MyRooms_ShowsTreeExcludesDmsAndAddsSpaceChildren()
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
        await Assert.That(manage.AvailableRoomsToAdd.Select(c => c.RoomId)).IsEquivalentTo(["!b:example.org"]);
        await manage.ConfirmAddToSpaceCommand.ExecuteAsync(null);
        await Assert.That(session.Log).Contains("add-child !space:example.org !b:example.org");
        await Assert.That(manage.IsAddingToSpace).IsFalse();

        // Live sync update refreshes the open Manage rooms tree.
        chat.Apply(new SpacesChanged([
            chat.Space("!space:example.org", "Team", ["!a:example.org", "!b:example.org"]),
        ]));
        await Assert.That(manage.SpaceTreeEntries.Select(e => e.RoomId))
            .IsEquivalentTo(["!space:example.org", "!a:example.org", "!b:example.org"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(manage.StandaloneRooms).IsEmpty();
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
        var session = new SpaceThreadSession
        {
            MembersByRoom =
            {
                ["!r1:example.org"] = [new ChatMember(new ChatUser("@me:example.org", "Me"), false, Role: RoomRole.Creator)],
                ["!r2:example.org"] = [
                    new ChatMember(new ChatUser("@me:example.org", "Me"), false, Role: RoomRole.Admin),
                    new ChatMember(Alice, false, Role: RoomRole.Admin),
                ],
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(new TestRoom("!r1:example.org", "Solo"));
        chat.Join(new TestRoom("!r2:example.org", "Shared"));
        chat.Apply(new SpacesChanged([chat.Space("!space:example.org", "Team", ["!r1:example.org", "!r2:example.org"])]));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        chat.OpenLeaveSpace("!space:example.org");
        var dialog = chat.LeaveSpace!;
        await WaitUntilAsync(() => session.CheckedMemberRooms.Count == 2 &&
            dialog.Items.Single(i => i.RoomId == "!r1:example.org").IsLastOwner);
        await Assert.That(dialog.Items.Single(i => i.RoomId == "!r1:example.org").IsLastOwner).IsTrue();
        await Assert.That(dialog.Items.Single(i => i.RoomId == "!r2:example.org").IsLastOwner).IsFalse();

        dialog.Items.Single(i => i.RoomId == "!r2:example.org").IsSelected = true;
        await dialog.LeaveCommand.ExecuteAsync(null);
        await Assert.That(session.Log).IsEquivalentTo(["leave !r2:example.org", "leave !space:example.org"]);
    }

    [Test]
    public async Task ThreadsPopup_ListsThreadsWithUnreadBadges_AndOpensAndMarksThreadRead()
    {
        var now = DateTimeOffset.UtcNow;
        var root1 = TestChatSession.RoomEvent("$root1", Alice.UserId, "Deploy plan", now);
        root1["unsigned"] = new Dictionary<string, object?>
        {
            ["m.relations"] = new Dictionary<string, object?>
            {
                ["m.thread"] = new Dictionary<string, object?>
                {
                    ["count"] = 2,
                    ["current_user_participated"] = true,
                    ["latest_event"] = TestChatSession.RoomEvent("$r2", Bob.UserId, "Ready!", now, threadRootId: "$root1"),
                },
            },
        };
        var session = new SpaceThreadSession
        {
            ThreadEvents = [root1],
        };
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
        await WaitUntilAsync(() => chat.Threads.Items.Count == 1);
        await Assert.That(chat.Threads.IsOpen).IsTrue();
        await Assert.That(chat.Threads.Items.Count).IsEqualTo(1);
        var item = chat.Threads.Items[0];
        await Assert.That(item.UnreadCount).IsEqualTo(2);
        await Assert.That(item.HasMention).IsTrue();
        await Assert.That(item.ReplyCountText).IsEqualTo("2 replies");

        chat.Threads.OpenThreadCommand.Execute(item);
        await WaitUntilAsync(() => session.Log.Contains("mark-thread-read !room:example.org $root1"));
        await Assert.That(chat.Threads.IsOpen).IsFalse();
        await Assert.That(chat.SelectedConversation).IsTypeOf<ThreadViewModel>();
        await Assert.That(((ThreadViewModel)chat.SelectedConversation!).RootEventId).IsEqualTo("$root1");
        await Assert.That(session.Log).Contains("mark-thread-read !room:example.org $root1");
    }

    [Test]
    public async Task ThreadsPopup_PaginatesAndFiltersParticipatedThreads()
    {
        var now = DateTimeOffset.UtcNow;
        var session = new SpaceThreadSession();
        session.ThreadResponses.Enqueue(MatrixTestContext.Json(JsonSerializer.Serialize(new
        {
            chunk = new[] { TestChatSession.RoomEvent("$t1", Alice.UserId, "First thread", now) },
            next_batch = "page-2",
        })));
        session.ThreadResponses.Enqueue(MatrixTestContext.Json(JsonSerializer.Serialize(new
        {
            chunk = new[] { TestChatSession.RoomEvent("$t2", Bob.UserId, "Second thread", now) },
        })));
        session.ThreadResponses.Enqueue(MatrixTestContext.Json(JsonSerializer.Serialize(new
        {
            chunk = new[] { TestChatSession.RoomEvent("$mine", Alice.UserId, "My thread", now) },
        })));

        await using var chat = new ChatViewModel(session, _ => { });
        chat.Join(new TestRoom("!room:example.org", "General"));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.Threads.ToggleCommand.Execute(null);
        await WaitUntilAsync(() => !chat.Threads.IsLoading && chat.Threads.Items.Count == 1);
        await Assert.That(chat.Threads.HasMore).IsTrue();

        await chat.Threads.LoadMoreCommand.ExecuteAsync(null);
        await Assert.That(chat.Threads.Items.Select(i => i.RootEventId).ToList())
            .IsEquivalentTo(["$t1", "$t2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chat.Threads.HasMore).IsFalse();

        chat.Threads.ParticipatedOnly = true;
        await WaitUntilAsync(() => !chat.Threads.IsLoading && chat.Threads.Items.Select(i => i.RootEventId).SequenceEqual(["$mine"]));
        await Assert.That(session.Context.Requests.Last(r => r.Path.Contains("/threads")).Path).Contains("include=participated");
    }

    [Test]
    public async Task ThreadedReceipt_DoesNotOverwriteMainTimelineReceipt()
    {
        var session = new SpaceThreadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var roomInfo = new TestRoom("!room:example.org", "General");
        var mainMsg = new ChatMessage("!room:example.org", "$main", Bob, DateTimeOffset.UtcNow, ChatMessageKind.Text,
            "Main", PlainTextParser.Parse("Main"));
        var threadReply = new ChatMessage("!room:example.org", "$reply", Bob, DateTimeOffset.UtcNow, ChatMessageKind.Text,
            "Reply", PlainTextParser.Parse("Reply"), ThreadRootId: "$main");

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

        chat.Apply(new RoomLeft(space.SpaceId, new ChatRemoval(Bob, "cleaning up", IsBanned: true)));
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
        public List<Dictionary<string, object?>> ThreadEvents { get; init; } = [];
        public Queue<HttpResponseMessage> ThreadResponses { get; } = [];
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

        public List<string> CheckedMemberRooms { get; } = [];

        public override Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
        {
            CheckedMemberRooms.Add(roomId);
            return Task.FromResult(MembersByRoom.GetValueOrDefault(roomId) ?? []);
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

        internal override Task<HttpResponseMessage> DefaultSendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/threads", StringComparison.Ordinal))
            {
                return Task.FromResult(ThreadResponses.Count > 0
                    ? ThreadResponses.Dequeue()
                    : MatrixTestContext.Json(JsonSerializer.Serialize(new { chunk = ThreadEvents })));
            }
            return base.DefaultSendAsync(request, token);
        }

        public override Task MarkThreadAsReadAsync(string roomId, string threadRootId, CancellationToken cancellationToken)
        {
            Log.Add($"mark-thread-read {roomId} {threadRootId}");
            return Task.CompletedTask;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }
}
