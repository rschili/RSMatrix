using System.Text.Json;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using static RSMatrix.Desktop.Tests.DesktopTestContext;
using UnreadCount = RSMatrix.Models.UnreadCount;

namespace RSMatrix.Desktop.Tests;

public class SpaceAndThreadTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");

    [Test]
    public async Task NestedSpaces_ShowUnreadEvenWhenCollapsed_AndKeepTheirExpansionState()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(new TestRoom("!welcome:example.org", "welcome"));
        chat.Join(new TestRoom("!bruecke:example.org", "bruecke", NotificationCount: 2, HasUnread: true));
        chat.ApplySpaces([
            chat.Space("!nein:example.org", "Nein", ["!welcome:example.org"], subspaces: ["!piraten:example.org"]),
            chat.Space("!piraten:example.org", "Piratenbucht", ["!bruecke:example.org"], parentSpaces: ["!nein:example.org"]),
        ]);
        chat.SetConnection(ConnectionState.Online);

        var root = (RoomGroupViewModel)chat.SidebarEntries[1].Item;
        await Assert.That(root.SpaceId).IsEqualTo("!nein:example.org");
        await Assert.That(root.HasUnread).IsTrue();
        await Assert.That(chat.SidebarEntries.Count).IsEqualTo(5);
        await Assert.That(((RoomViewModel)chat.SidebarEntries[2].Item).RoomId).IsEqualTo("!welcome:example.org");
        var header = (RoomGroupViewModel)chat.SidebarEntries[3].Item;
        await Assert.That(header.Name).IsEqualTo("Piratenbucht");
        await Assert.That(header.IsCollapsed).IsFalse();
        await Assert.That(((RoomViewModel)chat.SidebarEntries[4].Item).RoomId).IsEqualTo("!bruecke:example.org");

        // Collapsing the subspace hides its rooms and shows the unread dot on the header.
        header.ToggleCollapseCommand.Execute(null);
        await Assert.That(header.IsCollapsed).IsTrue();
        await Assert.That(header.ShowCollapsedUnreadDot).IsTrue();
        await Assert.That(chat.SidebarEntries.Count).IsEqualTo(4);
        root.ToggleCollapseCommand.Execute(null);
        await Assert.That(chat.SidebarEntries.Last().Item).IsEqualTo(root);
        await Assert.That(root.ShowCollapsedUnreadDot).IsTrue();
        root.ToggleCollapseCommand.Execute(null);
        await Assert.That(chat.SidebarEntries.Last().Item).IsEqualTo(header);
        await Assert.That(header.IsCollapsed).IsTrue();
    }

    [Test]
    public async Task NestedBranches_ShareOneOpenThread_AndRemoveFromTheClickedParent()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var shared = new TestRoom("!shared:example.org", "Shared");
        chat.Join(shared, chat.Message(shared, "$root", Alice, "Design"));
        chat.Receive(shared, chat.Message(shared, "$reply", Bob, "Looks good", threadRootId: "$root"));
        const string root = "!root:example.org", team = "!team:example.org", project = "!project:example.org";
        chat.ApplySpaces([
            chat.Space(root, "Root", [], subspaces: [team]),
            chat.Space(team, "Team", [shared.RoomId], subspaces: [project], parentSpaces: [root]),
            chat.Space(project, "Project", [shared.RoomId], parentSpaces: [team]),
        ]);
        await Assert.That(chat.SidebarEntries.Select(e => e.Depth))
            .IsEquivalentTo([0, 1, 2, 3, 3, 4], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var projectRoom = chat.SidebarEntries.Single(e => e.ParentSpaceId == project);
        chat.SelectEntry(projectRoom);
        chat.SelectedConversation = chat.SelectedConversation!.Room.GetOrCreateThread("$root");
        var thread = chat.SidebarEntries.Single(e => e.Item is ThreadViewModel);
        await Assert.That(thread.IsSelected).IsTrue();
        await Assert.That(thread.Parent).IsSameReferenceAs(chat.OpenRoomsGroup);
        projectRoom.RemoveFromParentCommand.Execute(null);
        await Assert.That(chat.Question?.Title).IsEqualTo("Remove Shared from Project?");
    }

    [Test]
    public async Task SharedSubspace_CollapsesIndependently_WithoutMovingSelection()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var shared = new TestRoom("!shared:example.org", "Shared") { IsFavourite = true };
        chat.Join(shared);
        const string a = "!a:example.org", b = "!b:example.org", team = "!team:example.org";
        var first = chat.Space(a, "A", [], subspaces: [team]);
        var second = chat.Space(b, "B", [], subspaces: [team]);
        var child = chat.Space(team, "Team", [shared.RoomId], parentSpaces: [a, b]);
        chat.ApplySpaces([first, second, child]);
        var teams = chat.SidebarEntries.Where(e => e.Item is RoomGroupViewModel { SpaceId: team }).ToList();
        var teamInB = (RoomGroupViewModel)teams.Single(e => e.ParentSpaceId == b).Item;
        var listings = chat.SidebarEntries.Where(e => e.Item is RoomViewModel && !e.IsOpenRoom).ToList();
        await Assert.That(listings.Count).IsEqualTo(2);
        var open = chat.SidebarEntries.Single(e => e.IsOpenRoom);
        chat.SelectEntry(listings[1]);

        chat.ApplySpaces([second, first, child]);
        await Assert.That(chat.SidebarEntries.Single(e => e.IsSelected)).IsSameReferenceAs(open);
        teamInB.ToggleCollapseCommand.Execute(null);
        await Assert.That(chat.SidebarEntries.Contains(listings[1])).IsFalse();
        await Assert.That(chat.SidebarEntries.Contains(listings[0])).IsTrue();
        await Assert.That(chat.SelectedConversation).IsSameReferenceAs(chat.Rooms.Single());
        teamInB.ToggleCollapseCommand.Execute(null);
        var selected = chat.SidebarEntries.Single(e => e.IsSelected);
        await Assert.That(selected).IsSameReferenceAs(open);

        teams.Single(e => e.ParentSpaceId == a).RemoveFromParentCommand.Execute(null);
        await Assert.That(chat.Question?.Title).IsEqualTo("Remove Team from A?");
    }

    [Test]
    public async Task Repeated_Subtrees_Stay_Folded_Until_Requested_And_Still_Report_Unread_Rooms()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        const string root = "!root:example.org", left = "!left:example.org", right = "!right:example.org";
        const string shared = "!shared:example.org", child = "!child:example.org", room = "!room:example.org";
        chat.Join(new TestRoom(room, "Releases", HasUnread: true));
        chat.ApplySpaces([
            chat.Space(root, "Root", [], subspaces: [left, right]),
            chat.Space(left, "Left", [], subspaces: [shared], parentSpaces: [root]),
            chat.Space(right, "Right", [], subspaces: [shared], parentSpaces: [root]),
            chat.Space(shared, "Shared", [], subspaces: [child], parentSpaces: [left, right]),
            chat.Space(child, "Child", [room], parentSpaces: [shared]),
        ]);
        var branches = chat.SidebarEntries.Select(row => row.Item).OfType<RoomGroupViewModel>().Where(g => g.SpaceId == shared).ToList();
        await Assert.That(branches[0].IsCollapsed).IsFalse();
        await Assert.That(branches[1].ShowCollapsedUnreadDot).IsTrue();
        branches[1].ToggleCollapseCommand.Execute(null);
        var secondChild = (RoomGroupViewModel)chat.SidebarEntries.Single(row => row.Parent == branches[1]).Item;
        secondChild.ToggleCollapseCommand.Execute(null);
        chat.SelectEntry(chat.SidebarEntries.Single(row => row.Parent == secondChild));
        branches[1].ToggleCollapseCommand.Execute(null);
        chat.ApplySpaces(chat.AllSpaces);
        await Assert.That(chat.SidebarEntries.Single(row => row.IsSelected).IsOpenRoom).IsTrue();
        branches[1].ToggleCollapseCommand.Execute(null);
        await Assert.That(chat.SidebarEntries.Any(row => row.Parent == branches[1] && row.Item is RoomGroupViewModel { SpaceId: child })).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RepeatedSpaceInACycleCountsAndMarksOnlyRoomsReachableOnItsPath(bool expand)
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { }, isWindowActive: false);
        const string root = "!root:example.org", a = "!a:example.org", b = "!b:example.org", x = "!x:example.org";
        var inA = new TestRoom("!in-a:example.org", "In A", HasUnread: true);
        var inB = new TestRoom("!in-b:example.org", "In B", HasUnread: true);
        var inX = new TestRoom("!in-x:example.org", "In X", HasUnread: true);
        chat.Join(inA);
        chat.Join(inB);
        chat.Join(inX);
        chat.ApplySpaces([
            chat.Space(root, "Root", [], subspaces: [a, b]),
            chat.Space(a, "A", [inA.RoomId], subspaces: [x], parentSpaces: [root, x]),
            chat.Space(b, "B", [inB.RoomId], subspaces: [x], parentSpaces: [root]),
            chat.Space(x, "X", [inX.RoomId], subspaces: [a], parentSpaces: [a, b]),
        ]);
        chat.SetConnection(ConnectionState.Online);
        var copies = chat.SidebarEntries.Select(row => row.Item).OfType<RoomGroupViewModel>().Where(g => g.SpaceId == x).ToList();
        await Assert.That(copies[0].UnreadRoomCount).IsEqualTo(1);
        var underB = copies[1];
        await Assert.That(underB.ShowCollapsedUnreadDot).IsTrue();
        await Assert.That(underB.UnreadRoomCount).IsEqualTo(2);
        if (expand)
        {
            underB.ToggleCollapseCommand.Execute(null);
            await Assert.That(underB.UnreadRoomCount).IsEqualTo(2);
            await Assert.That(chat.SidebarEntries.Any(row => row.Parent == underB && row.Item is RoomGroupViewModel { SpaceId: a })).IsTrue();
        }
        await underB.MarkAsReadCommand.ExecuteAsync(null);
        await chat.ApplyPendingUpdatesAsync();
        await Assert.That(session.Context.Room(inA.RoomId).HasUnread).IsFalse();
        await Assert.That(session.Context.Room(inX.RoomId).HasUnread).IsFalse();
        await Assert.That(session.Context.Room(inB.RoomId).HasUnread).IsTrue();
        await Assert.That(underB.CanMarkAsRead).IsFalse();
    }

    [Test]
    public async Task CyclicSpaces_RenderOncePerPathAndExcludeAncestorsFromThePicker()
    {
        const string a = "!a:example.org", b = "!b:example.org", c = "!c:example.org";
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.ApplySpaces([
            chat.Space(a, "A", [], subspaces: [b], parentSpaces: [b]),
            chat.Space(b, "B", [], subspaces: [a], parentSpaces: [a]),
            chat.Space(c, "C", []),
        ]);
        var spaces = chat.SidebarEntries.Where(e => e.Item is RoomGroupViewModel { IsSpace: true }).ToList();
        await Assert.That(spaces.Select(e => (((RoomGroupViewModel)e.Item).SpaceId!, e.Depth)))
            .IsEquivalentTo([(a, 1), (b, 2), (c, 1)]);
        spaces.Select(e => e.Item).OfType<RoomGroupViewModel>().Single(g => g.SpaceId == b).AddExistingRoomCommand.Execute(null);
        var picker = chat.AddToSpace!;
        await Assert.That(picker.AvailableRoomsToAdd.Single().RoomId.Full).IsEqualTo(c);

        // A is both a child and a parent of B. Its new parent must stay out of B's picker too.
        const string root = "!root:example.org";
        chat.ApplySpaces([
            chat.Space(root, "Root", [], subspaces: [a]),
            chat.Space(a, "A", [], subspaces: [b], parentSpaces: [b, root]),
            chat.Space(b, "B", [], subspaces: [a], parentSpaces: [a]),
            chat.Space(c, "C", []),
        ]);
        await Assert.That(picker.AvailableRoomsToAdd.Single().RoomId.Full).IsEqualTo(c);
    }

    [Test]
    public async Task CreateRoomInSubspace_DefaultsToRootSpaceMembersAndLinksToSubspace()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/createRoom", new { room_id = "!created:example.org" });
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.ApplySpaces([
            chat.Space("!nein:example.org", "Nein", [], subspaces: ["!piraten:example.org"]),
            chat.Space("!piraten:example.org", "Piratenbucht", [], parentSpaces: ["!nein:example.org"]),
        ]);
        chat.SetConnection(ConnectionState.Online);

        chat.AskToCreateRoomInSpace("!piraten:example.org");
        var dialog = chat.CreateRoom!;
        await Assert.That(dialog.HasSpaceMembersOption).IsTrue();
        await Assert.That(dialog.IsSpaceMembers).IsTrue();
        dialog.Name = "bruecke";
        await Assert.That(dialog.IsEncrypted).IsFalse();
        var creating = dialog.CreateCommand.ExecuteAsync(null);
        await session.Context.Process("""
            {"next_batch":"created","rooms":{"join":{
              "!created:example.org":{"state":{"events":[{"type":"m.room.name","state_key":"","event_id":"$name",
                "sender":"@me:example.org","origin_server_ts":1,"content":{"name":"bruecke"}}]}},
              "!piraten:example.org":{"state":{"events":[{"type":"m.space.child","state_key":"!created:example.org","event_id":"$child",
                "sender":"@me:example.org","origin_server_ts":2,"content":{"via":["example.org"]}}]}}
            }}}
            """);
        await creating.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(chat.CreateRoom).IsNull();
        var request = JsonSerializer.Deserialize<JsonElement>(session.Context.Requests.Single(r => r.Path.EndsWith("/createRoom")).Body);
        var rules = request.GetProperty("initial_state").EnumerateArray()
            .Single(e => e.GetProperty("type").GetString() == "m.room.join_rules").GetProperty("content");
        await Assert.That(rules.GetProperty("join_rule").GetString()).IsEqualTo("restricted");
        await Assert.That(rules.GetProperty("allow").EnumerateArray().Single().GetProperty("room_id").GetString()).IsEqualTo("!nein:example.org");
        await Assert.That(session.Context.Requests.Any(r => Uri.UnescapeDataString(r.Path)
            .EndsWith("/!piraten:example.org/state/m.space.child/!created:example.org"))).IsTrue();
    }

    [Test]
    public async Task AddToSpace_RefreshesCandidatesAndExcludesDms()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(new TestRoom("!a:example.org", "Alpha"));
        chat.Join(new TestRoom("!b:example.org", "Beta"));
        chat.Join(new TestRoom("!dm:example.org", "Alice", IsDirect: true));
        chat.ApplySpaces([
            chat.Space("!space:example.org", "Team", ["!a:example.org"]),
        ]);
        chat.SetConnection(ConnectionState.Online);

        var space = chat.SidebarEntries.Select(e => e.Item).OfType<RoomGroupViewModel>().Single(g => g.IsSpace);
        space.AddExistingRoomCommand.Execute(null);
        var picker = chat.AddToSpace!;
        await Assert.That(picker.AvailableRoomsToAdd.Select(c => c.RoomId.Full)).IsEquivalentTo(["!b:example.org"]);

        chat.ApplySpaces([
            chat.Space("!space:example.org", "Team", ["!a:example.org", "!b:example.org"]),
        ]);
        await Assert.That(picker.AvailableRoomsToAdd).IsEmpty();
        await Assert.That(picker.ConfirmAddToSpaceCommand.CanExecute(null)).IsFalse();
    }

    [Test]
    public async Task JoinRooms_LoadsSpacePagesAndJoinsSuggestedRooms()
    {
        using var session = new DesktopTestContext();
        var content = new { via = new[] { "example.org" }, suggested = true };
        var suggested = new { type = "m.space.child", state_key = "!r1:example.org", content };
        session.RespondOnce("/hierarchy", new
        {
            rooms = new object[]
            {
                new { room_id = "!space:example.org", room_type = "m.space", children_state = new[] { suggested } },
                new { room_id = "!r1:example.org", join_rule = "public" },
            },
            next_batch = "more",
        });
        session.RespondOnce("/hierarchy", new { rooms = new[] { new { room_id = "!r2:example.org", join_rule = "public" } } });
        session.RespondOnce("/join/!r1:example.org", new { room_id = "!r1:example.org" });

        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.ApplySpaces([chat.Space("!space:example.org", "Team", [])]);
        chat.SetConnection(ConnectionState.Online);

        chat.OpenJoinRooms();
        var join = chat.JoinRooms!;
        await Wait.UntilAsync(() => !join.IsLoadingSpaceRooms);

        await Assert.That(join.SpaceEntries.Single().SpaceLabel).IsEqualTo("In Team");
        await Assert.That(join.CanJoinSuggested).IsTrue();
        await Assert.That(join.CanLoadMoreSpaceRooms).IsTrue();

        await join.LoadMoreSpaceRoomsAsync();
        await Assert.That(join.SpaceEntries.Count).IsEqualTo(2);
        await Assert.That(join.CanLoadMoreSpaceRooms).IsFalse();

        var joining = join.JoinSuggestedAsync();
        await Assert.That(join.SpaceEntries[0].IsJoined).IsFalse();
        await session.Context.Process("""{"next_batch":"joined","rooms":{"join":{"!r1:example.org":{}}}}""");
        await joining.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(join.SpaceEntries[0].ActionText).IsEqualTo("Open");
        await Assert.That(join.SpaceEntries[1].ActionText).IsEqualTo("Join");
        await Assert.That(join.CanJoinSuggested).IsFalse();
    }

    [Test]
    public async Task SpaceRefresh_ReplacesPendingPaginationAndRechecksRestrictedAccess()
    {
        const string team = "!team:example.org";
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var space = chat.Space(team, "Team", []);
        chat.ApplySpaces([space]);
        session.RespondOnce("/hierarchy", new { rooms = new[] { new { room_id = team } }, next_batch = "old" });
        chat.OpenJoinRooms();
        var join = chat.JoinRooms!;
        var stale = session.DelayResponse("/hierarchy");
        var loading = join.LoadMoreSpaceRoomsAsync();
        var club = new { room_id = "!club:example.org", join_rule = "knock_restricted", allowed_room_ids = new[] { team } };
        session.RespondOnce("/hierarchy", new { rooms = new[] { club }, next_batch = "new" });
        chat.ApplySpaces([space]);
        await Assert.That(join.CanLoadMoreSpaceRooms).IsTrue();
        stale.SetException(new InvalidOperationException("Stale failure"));
        await loading;
        await Assert.That(join.SpaceRoomsError).IsNull();
        var entry = join.SpaceEntries.Single();
        await Assert.That(entry.ActionText).IsEqualTo("Join");
        entry.PreviewRoomCommand.Execute(null);
        await Assert.That(chat.RoomPreview!.CanJoin).IsTrue();
        chat.ApplySpaces([]);
        await Assert.That(chat.RoomPreview.CanKnock).IsTrue();
        await Assert.That(join.CanLoadMoreSpaceRooms).IsFalse();
    }

    [Test]
    public async Task JoinRooms_FiltersJoinedAndReplacedRooms_AndMarksUpgradedAndPending()
    {
        using var session = new DesktopTestContext();
        session.Context.Room("!old:example.org").IsReplaced = true;
        session.Context.Room("!joined:example.org").IsJoined = true;
        session.Context.Room("!up:example.org").ReplacementRoomId = Models.RoomId.Parse("!next:example.org");
        session.RespondOnce("/hierarchy", new
        {
            rooms = new object[]
            {
                new { room_id = "!old:example.org" },
                new { room_id = "!joined:example.org" },
                new { room_id = "!up:example.org", join_rule = "public" },
                new { room_id = "!knock:example.org", join_rule = "knock", membership = "knock" },
            },
        });

        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.ApplySpaces([chat.Space("!space:example.org", "Team", [])]);
        chat.SetConnection(ConnectionState.Online);

        chat.OpenJoinRooms();
        var join = chat.JoinRooms!;
        await Wait.UntilAsync(() => !join.IsLoadingSpaceRooms);

        var entries = join.SpaceEntries;
        await Assert.That(entries.Select(e => e.RoomId))
            .IsEquivalentTo(["!up:example.org", "!knock:example.org"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var upgraded = entries[0];
        await Assert.That(upgraded.IsUpgraded).IsTrue();
        await Assert.That(upgraded.ActionText).IsEqualTo("Join");

        var pending = entries[1];
        await Assert.That(pending.IsKnocked).IsTrue();
        await Assert.That(pending.ActionText).IsEqualTo("Cancel request");
        await Assert.That(pending.CanAct).IsTrue();
    }

    [Test]
    public async Task LeaveSpace_DetectsLastOwner_AndLeavesSelectedRoomsAndSpace()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var admins = new Models.RoomPowerLevels { UsersDefault = 100 };
        chat.Join(new TestRoom("!r1:example.org", "Solo") { Members = [session.CurrentUser], PowerLevels = admins });
        chat.Join(new TestRoom("!r2:example.org", "Shared") { Members = [session.CurrentUser, Alice], PowerLevels = admins });
        chat.ApplySpaces([chat.Space("!space:example.org", "Team", ["!r2:example.org", "!r1:example.org"])]);
        chat.SetConnection(ConnectionState.Online);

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
        using var session = new DesktopTestContext();
        var root = TextEvent("$root1", "Deploy plan");
        var thread = new Models.BundledThread { Count = 2, LatestEvent = TextEvent("$r2", "Ready!", "$root1") };
        root.Unsigned = new() { Relations = new() { Thread = thread } };
        session.RespondOnce("/threads", new { chunk = new[] { root } });
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.MainPane.IsWindowActive = true;
        chat.Join(new TestRoom("!room:example.org", "General")
        {
            ThreadUnreadCounts = new Dictionary<string, UnreadCount>(StringComparer.Ordinal)
            {
                ["$root1"] = new(2, 1),
            },
        });
        chat.SetConnection(ConnectionState.Online);

        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        await Assert.That(room.HasUnreadThreads).IsTrue();
        await Assert.That(room.UnreadThreadCount).IsEqualTo(1);

        chat.MainPane.Threads.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.MainPane.Threads.IsLoading);
        await Assert.That(chat.MainPane.Threads.IsOpen).IsTrue();
        var item = chat.MainPane.Threads.Items.Single();
        await Assert.That(item.UnreadCount).IsEqualTo(2);
        await Assert.That(item.HasMention).IsTrue();
        await Assert.That(item.LatestReplyText).EndsWith(": Ready!");
        await Assert.That(item.ReplyCountText).IsEqualTo("2 replies");

        session.RespondOnce("/m.thread", new { chunk = new[] { thread.LatestEvent } });
        chat.MainPane.Threads.OpenThreadCommand.Execute(item);
        await Assert.That(room.Model.ReadState.GetThreadReceipt("$root1")).IsEqualTo("$r2");
        await Assert.That(chat.MainPane.Threads.IsOpen).IsFalse();
        await Assert.That(chat.SelectedConversation).IsTypeOf<ThreadViewModel>();
        var opened = (ThreadViewModel)chat.SelectedConversation!;
        await Assert.That(opened.Root?.Body).IsEqualTo("Deploy plan");
        await Assert.That(session.Context.Requests.Where(r => r.Path.Contains("/event/"))).IsEmpty();
    }

    [Test]
    public async Task ThreadsPopup_PaginatesAndFiltersParticipatedThreads()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/threads", new { chunk = new[] { TextEvent("$t1", "First thread") }, next_batch = "page-2" });
        session.RespondOnce("/threads", new { chunk = new[] { TextEvent("$t2", "Second thread") } });
        session.RespondOnce("/threads", new { chunk = new[] { TextEvent("$mine", "My thread") } });

        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(new TestRoom("!room:example.org", "General"));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.MainPane.Threads.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.MainPane.Threads.IsLoading && chat.MainPane.Threads.Items.Count == 1);
        await Assert.That(chat.MainPane.Threads.HasMore).IsTrue();

        await chat.MainPane.Threads.LoadMoreCommand.ExecuteAsync(null);
        await Assert.That(chat.MainPane.Threads.Items.Select(i => i.RootEventId).ToList())
            .IsEquivalentTo(["$t1", "$t2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chat.MainPane.Threads.HasMore).IsFalse();

        chat.MainPane.Threads.ParticipatedOnly = true;
        await Wait.UntilAsync(() => !chat.MainPane.Threads.IsLoading);
        await Assert.That(chat.MainPane.Threads.Items.Single().RootEventId).IsEqualTo("$mine");
        await Assert.That(session.Context.Requests.Last(r => r.Path.Contains("/threads")).Path).Contains("include=participated");
    }

    [Test]
    public async Task ThreadedReceipt_DoesNotOverwriteMainTimelineReceipt()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var roomInfo = new TestRoom("!room:example.org", "General");
        var mainMsg = chat.Message(roomInfo, "$main", Bob, "Main", DateTimeOffset.UtcNow);
        var threadReply = chat.Message(roomInfo, "$reply", Bob, "Reply", DateTimeOffset.UtcNow, threadRootId: "$main");

        chat.Join(roomInfo);
        chat.Receive(roomInfo, mainMsg);
        chat.Receive(roomInfo, threadReply);
        var model = mainMsg.Room;
        var reader = TestRoomExtensions.ToRoomUser(model, Alice);
        model.ReadReceipts = [new(reader, "$main", DateTimeOffset.UtcNow)];
        model.ThreadReadReceiptsByThread = model.ThreadReadReceiptsByThread.Add("$main", [new(reader, "$reply", DateTimeOffset.UtcNow)]);
        chat.Apply(new Models.RoomChanged(model, Models.RoomChange.Receipts));
        chat.SetConnection(ConnectionState.Online);

        var room = chat.Rooms.Single();
        var mainVm = room.Timeline.Messages.Find("$main")!;
        var replyVm = room.Timeline.Messages.Find("$reply")!;
        await Assert.That(mainVm.ReadBy.Select(u => u.UserId)).Contains(Alice.UserId);
        await Assert.That(replyVm.ReadBy.Select(u => u.UserId)).Contains(Alice.UserId);
    }

    [Test]
    public async Task SpaceRemoval_ShowsRemovalNotice_AndClosesOpenSpaceSettings()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var space = chat.Space("!team:example.org", "Team", []);
        chat.ApplySpaces([space]);
        chat.OpenSpaceSettings(space.SpaceId);
        var spaceSettings = chat.RoomSettings!;
        var spaceSettingsChanged = false;
        spaceSettings.PropertyChanged += (_, _) => spaceSettingsChanged = true;

        chat.Leave(space.SpaceId, new Models.RoomRemoval(TestRoomExtensions.ToRoomUser(space.Space, Bob), "cleaning up", IsBanned: true));
        chat.ApplySpaces([]);

        await Assert.That(chat.MainPane.Issue).IsEqualTo("Bob banned you from Team: cleaning up");
        await Assert.That(chat.RoomSettings).IsNull();
        space.Space.Name = "After";
        spaceSettings.Room.Refresh();
        await Assert.That(spaceSettingsChanged).IsFalse();
    }
}
