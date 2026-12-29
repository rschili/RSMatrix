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

        var root = (RoomGroupViewModel)chat.SidebarEntries[0].Item;
        await Assert.That(root.SpaceId).IsEqualTo("!nein:example.org");
        await Assert.That(root.HasUnread).IsTrue();
        await Assert.That(chat.SidebarEntries.Count).IsEqualTo(4);
        await Assert.That(((RoomViewModel)chat.SidebarEntries[1].Item).RoomId).IsEqualTo("!welcome:example.org");
        var header = (RoomGroupViewModel)chat.SidebarEntries[2].Item;
        await Assert.That(header.Name).IsEqualTo("Piratenbucht");
        await Assert.That(header.IsCollapsed).IsFalse();
        await Assert.That(((RoomViewModel)chat.SidebarEntries[3].Item).RoomId).IsEqualTo("!bruecke:example.org");

        // Collapsing the subspace hides its rooms and shows the unread dot on the header.
        header.ToggleCollapseCommand.Execute(null);
        await Assert.That(header.IsCollapsed).IsTrue();
        await Assert.That(header.ShowCollapsedUnreadDot).IsTrue();
        await Assert.That(chat.SidebarEntries.Count).IsEqualTo(3);
        root.ToggleCollapseCommand.Execute(null);
        await Assert.That(chat.SidebarEntries.Single().Item).IsEqualTo(root);
        await Assert.That(root.ShowCollapsedUnreadDot).IsTrue();
        root.ToggleCollapseCommand.Execute(null);
        await Assert.That(chat.SidebarEntries.Last().Item).IsEqualTo(header);
        await Assert.That(header.IsCollapsed).IsTrue();
    }

    [Test]
    public async Task NestedBranches_KeepThreadsWithTheirRoom_AndTargetTheSelectedParentOfASharedRoom()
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
        // Root, Team, Shared and its thread, Project, Shared and its thread again.
        await Assert.That(chat.SidebarEntries.Select(e => e.Depth))
            .IsEquivalentTo([0, 1, 2, 2, 2, 3, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var projectRoom = chat.SidebarEntries[5];
        chat.SelectEntry(chat.SidebarEntries[6]);
        chat.RefreshSidebar();
        await Assert.That(chat.SelectedConversation is ThreadViewModel).IsTrue();
        await Assert.That(chat.SidebarEntries.Single(e => e.IsSelected).ParentSpaceId).IsEqualTo(project);
        chat.SelectedConversation = chat.SelectedConversation!.Room;
        await Assert.That(chat.SidebarEntries.Single(e => e.IsSelected)).IsSameReferenceAs(projectRoom);
        projectRoom.RemoveFromParentCommand.Execute(null);
        await Assert.That(chat.Question?.Title).IsEqualTo("Remove Shared from Project?");
    }

    [Test]
    public async Task SharedSubspace_CollapsesIndependently_AndKeepsSelectionOnTheSamePath()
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
        var listings = chat.SidebarEntries.Where(e => e.Item is RoomViewModel && !e.IsFavouriteShortcut).ToList();
        await Assert.That(listings.Count).IsEqualTo(2);
        await Assert.That(listings.All(e => e.ShowFavouriteStar)).IsTrue();
        chat.SelectEntry(listings[1]);

        chat.ApplySpaces([second, first, child]);
        await Assert.That(chat.SidebarEntries.Single(e => e.IsSelected)).IsSameReferenceAs(listings[1]);
        teamInB.ToggleCollapseCommand.Execute(null);
        await Assert.That(chat.SidebarEntries.Any(e => e.IsSelected)).IsFalse();
        await Assert.That(chat.SidebarEntries.Contains(listings[0])).IsTrue();
        await Assert.That(chat.SelectedConversation).IsSameReferenceAs(chat.Rooms.Single());
        teamInB.ToggleCollapseCommand.Execute(null);
        var selected = chat.SidebarEntries.Single(e => e.IsSelected);
        await Assert.That(chat.SidebarEntries.First(e => e.ParentSpaceId == team)).IsSameReferenceAs(selected);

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
        await Assert.That(chat.SidebarEntries.Any(row => row.IsSelected)).IsFalse();
        branches[1].ToggleCollapseCommand.Execute(null);
        await Assert.That(chat.SidebarEntries.Single(row => row.IsSelected).Parent).IsSameReferenceAs(secondChild);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RepeatedSpaceInACycleCountsAndMarksOnlyRoomsReachableOnItsPath(bool expand)
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { }, isSelected: false);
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
    public async Task ManageRoomsBuildsSharedBranchesOnMyRoomsAndFoldsEachPathIndependently()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        const string root = "!root:example.org", a = "!a:example.org", b = "!b:example.org";
        const string team = "!team:example.org", project = "!project:example.org", room = "!room:example.org";
        chat.Join(new TestRoom(room, "Room"));
        chat.ApplySpaces([
            chat.Space(root, "Root", [], subspaces: [a, b]),
            chat.Space(a, "A", [], subspaces: [team], parentSpaces: [root]),
            chat.Space(b, "B", [], subspaces: [team], parentSpaces: [root]),
            chat.Space(team, "Team", [], subspaces: [project], parentSpaces: [a, b]),
            chat.Space(project, "Project", [room], parentSpaces: [team]),
        ]);
        chat.OpenManageRooms(ManageRoomsPage.Invites);
        var manage = chat.ManageRooms!;
        await Assert.That(manage.SpaceTreeEntries).IsEmpty();
        chat.Join(new TestRoom("!loose:example.org", "Standalone"));
        await Assert.That(manage.SpaceTreeEntries).IsEmpty();
        manage.SelectedPageIndex = (int)ManageRoomsPage.MyRooms;
        await Assert.That(manage.StandaloneRooms.Single().Name).IsEqualTo("Standalone");
        var rows = manage.SpaceTreeEntries;
        await Assert.That(rows.Select(row => row.RoomId)).IsEquivalentTo([root, a, team, project, room, b, team], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rows.Last().HasChildren).IsTrue();
        rows.Last().ToggleExpandCommand.Execute(null);
        var secondProject = rows.Last();
        await Assert.That(secondProject.RoomId).IsEqualTo(project);
        secondProject.ToggleExpandCommand.Execute(null);
        await Assert.That(rows.Count(row => row.RoomId == room)).IsEqualTo(2);
        rows.First(row => row.RoomId == project).ToggleExpandCommand.Execute(null);
        await Assert.That(rows.Select(row => row.RoomId)).IsEquivalentTo([root, a, team, project, b, team, project, room], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chat.SidebarEntries.Single(row => row.Item is RoomViewModel { RoomId: room }).ParentSpaceId).IsEqualTo(project);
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
        await Assert.That(chat.SidebarEntries.Select(e => ((RoomGroupViewModel)e.Item).SpaceId!)).IsEquivalentTo([a, b, c]);
        chat.OpenManageRoomsCommand.Execute(null);
        var manage = chat.ManageRooms!;
        await Assert.That(manage.SpaceTreeEntries.Select(e => (e.RoomId, e.Depth)))
            .IsEquivalentTo([(a, 0), (b, 1), (c, 0)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        manage.SpaceTreeEntries[1].AddExistingRoomCommand.Execute(null);
        await Assert.That(manage.AvailableRoomsToAdd.Single().RoomId.Full).IsEqualTo(c);

        // A is both a child and a parent of B. Its new parent must stay out of B's picker too.
        const string root = "!root:example.org";
        chat.ApplySpaces([
            chat.Space(root, "Root", [], subspaces: [a]),
            chat.Space(a, "A", [], subspaces: [b], parentSpaces: [b, root]),
            chat.Space(b, "B", [], subspaces: [a], parentSpaces: [a]),
            chat.Space(c, "C", []),
        ]);
        await Assert.That(manage.AvailableRoomsToAdd.Single().RoomId.Full).IsEqualTo(c);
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
    public async Task ManageRooms_MyRooms_RefreshesTreeAndChildPickerAndExcludesDms()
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
        chat.ApplySpaces([
            chat.Space("!space:example.org", "Team", ["!a:example.org", "!b:example.org"]),
        ]);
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

        chat.OpenManageRooms(ManageRoomsPage.JoinRooms);
        var manage = chat.ManageRooms!;
        await Wait.UntilAsync(() => !manage.IsLoadingSpaceRooms);

        await Assert.That(manage.SpaceEntries.Single().SpaceLabel).IsEqualTo("In Team");
        await Assert.That(manage.CanJoinSuggested).IsTrue();
        await Assert.That(manage.CanLoadMoreSpaceRooms).IsTrue();

        await manage.LoadMoreSpaceRoomsAsync();
        await Assert.That(manage.SpaceEntries.Count).IsEqualTo(2);
        await Assert.That(manage.CanLoadMoreSpaceRooms).IsFalse();

        var joining = manage.JoinSuggestedAsync();
        await Assert.That(manage.SpaceEntries[0].IsJoined).IsFalse();
        await session.Context.Process("""{"next_batch":"joined","rooms":{"join":{"!r1:example.org":{}}}}""");
        await joining.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(manage.SpaceEntries[0].ActionText).IsEqualTo("Open");
        await Assert.That(manage.SpaceEntries[1].ActionText).IsEqualTo("Join");
        await Assert.That(manage.CanJoinSuggested).IsFalse();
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
        chat.OpenManageRooms(ManageRoomsPage.JoinRooms);
        var manage = chat.ManageRooms!;
        var stale = session.DelayResponse("/hierarchy");
        var loading = manage.LoadMoreSpaceRoomsAsync();
        var club = new { room_id = "!club:example.org", join_rule = "knock_restricted", allowed_room_ids = new[] { team } };
        session.RespondOnce("/hierarchy", new { rooms = new[] { club }, next_batch = "new" });
        chat.ApplySpaces([space]);
        await Assert.That(manage.CanLoadMoreSpaceRooms).IsTrue();
        stale.SetException(new InvalidOperationException("Stale failure"));
        await loading;
        await Assert.That(manage.SpaceRoomsError).IsNull();
        var entry = manage.SpaceEntries.Single();
        await Assert.That(entry.ActionText).IsEqualTo("Join");
        entry.PreviewRoomCommand.Execute(null);
        await Assert.That(chat.RoomPreview!.CanJoin).IsTrue();
        chat.ApplySpaces([]);
        await Assert.That(chat.RoomPreview.CanKnock).IsTrue();
        await Assert.That(manage.CanLoadMoreSpaceRooms).IsFalse();
    }

    [Test]
    public async Task ManageRooms_Discover_FiltersJoinedAndReplacedRooms_AndMarksUpgradedAndPending()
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

        chat.OpenManageRooms(ManageRoomsPage.JoinRooms);
        var manage = chat.ManageRooms!;
        await Wait.UntilAsync(() => !manage.IsLoadingSpaceRooms);

        var entries = manage.SpaceEntries;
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
        chat.IsWindowActive = true;
        chat.Join(new TestRoom("!room:example.org", "General")
        {
            ThreadUnreadCounts = new Dictionary<string, UnreadCount>(StringComparer.Ordinal)
            {
                ["$root1"] = new(2, 1),
            },
        });
        chat.SetConnection(ConnectionState.Online);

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
        using var session = new DesktopTestContext();
        session.RespondOnce("/threads", new { chunk = new[] { TextEvent("$t1", "First thread") }, next_batch = "page-2" });
        session.RespondOnce("/threads", new { chunk = new[] { TextEvent("$t2", "Second thread") } });
        session.RespondOnce("/threads", new { chunk = new[] { TextEvent("$mine", "My thread") } });

        await using var chat = new ChatViewModel(session.Client, _ => { });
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

        await Assert.That(chat.Issue).IsEqualTo("Bob banned you from Team: cleaning up");
        await Assert.That(chat.RoomSettings).IsNull();
        space.Space.Name = "After";
        spaceSettings.Room.Refresh();
        await Assert.That(spaceSettingsChanged).IsFalse();
    }
}
