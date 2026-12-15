using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class RoomDiscoveryTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");
    private static readonly ChatRoomInfo Lounge = new("!lounge:example.org", "Lounge", IsEncrypted: false, IsDirect: false);

    private static QuestionChoice Choice(ChatViewModel chat, string text) => chat.Question!.Choices.Single(c => c.Text == text);

    [Test]
    public async Task RoomPreview_AllowsKnockingAndCancelling_ForKnockRooms()
    {
        var session = new DiscoverySession
        {
            Preview = new ChatRoomPreview("!club:example.org", "Club", "Ask to get in", null, "#club:example.org", 12,
                ChatJoinRule.Knock, IsSpace: false, IsWorldReadable: false, IsEncrypted: true,
                IsJoined: false, IsKnocked: false, CanJoinRestricted: false),
        };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.OpenRoomPreview("#club:example.org");
        var preview = chat.RoomPreview!;
        await preview.LoadAsync();

        await Assert.That(preview.DisplayName).IsEqualTo("Club");
        await Assert.That(preview.MemberCountText).IsEqualTo("12 members");
        await Assert.That(preview.CanKnock).IsTrue();
        await Assert.That(preview.CanJoin).IsFalse();
        await Assert.That(preview.CanCancelKnock).IsFalse();

        preview.KnockReason = "  Found your repo  ";
        await preview.KnockCommand.ExecuteAsync(null);
        await Assert.That(session.Log).IsEquivalentTo(["knock #club:example.org Found your repo"]);
        await Assert.That(preview.CanCancelKnock).IsTrue();
        await Assert.That(preview.CanKnock).IsFalse();

        await preview.CancelKnockCommand.ExecuteAsync(null);
        await Assert.That(session.Log).IsEquivalentTo(["knock #club:example.org Found your repo", "withdraw !club:example.org"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(preview.CanKnock).IsTrue();
    }

    [Test]
    public async Task RoomPreview_InviteOnly_BlocksJoinAndKnock()
    {
        var session = new DiscoverySession
        {
            Preview = new ChatRoomPreview("!secret:example.org", "Secret", null, null, null, 3,
                ChatJoinRule.Invite, IsSpace: false, IsWorldReadable: false, IsEncrypted: false,
                IsJoined: false, IsKnocked: false, CanJoinRestricted: false),
        };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.OpenRoomPreview("!secret:example.org");
        await chat.RoomPreview!.LoadAsync();

        await Assert.That(chat.RoomPreview.IsInviteOnly).IsTrue();
        await Assert.That(chat.RoomPreview.CanJoin).IsFalse();
        await Assert.That(chat.RoomPreview.CanKnock).IsFalse();
    }

    [Test]
    public async Task RoomPreview_OnLoadFailure_OffersJoinAnywayFallback()
    {
        var session = new DiscoverySession { FailPreview = true };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.OpenRoomPreview("#old:example.org");
        await chat.RoomPreview!.LoadAsync();

        await Assert.That(chat.RoomPreview.HasError).IsTrue();
        await Assert.That(chat.RoomPreview.CanTryJoinFallback).IsTrue();

        await chat.RoomPreview.JoinCommand.ExecuteAsync(null);
        await Assert.That(session.Log).IsEquivalentTo(["join #old:example.org"]);
    }

    [Test]
    public async Task KnockedRooms_StayOutOfSidebar_ShowInManageRoomsInvites_AndCanBeCancelled()
    {
        var session = new DiscoverySession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(Lounge, null));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.Apply(new KnockedRoomsChanged([
            new ChatKnockedRoom("!club:example.org", "Club", "Members only", null, "#club:example.org", IsEncrypted: true, IsSpace: false),
        ]));

        // Sidebar stays limited to active rooms.
        await Assert.That(chat.SidebarEntries.OfType<RoomViewModel>().Select(r => r.RoomId)).IsEquivalentTo([Lounge.RoomId]);
        await Assert.That(chat.SidebarEntries.Count).IsEqualTo(1);

        chat.OpenManageRooms(ManageRoomsPage.Invites);
        var manage = chat.ManageRooms!;
        var sent = manage.SentRequests.Single();
        await Assert.That(sent.Name).IsEqualTo("Club");
        await Assert.That(sent.Address).IsEqualTo("#club:example.org");

        await sent.CancelRequestCommand.ExecuteAsync(null);
        await Assert.That(session.Log).IsEquivalentTo(["withdraw !club:example.org"]);
        await Assert.That(manage.SentRequests).IsEmpty();
    }

    [Test]
    public async Task SkippedJoinRequests_ShowRoomBanner_AndCanBeAnsweredInRoomSettings()
    {
        var session = new DiscoverySession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(Lounge with { JoinRule = ChatJoinRule.Knock }, null));
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;

        chat.Apply(new JoinRequestReceived(Lounge.RoomId, "Lounge", Bob, "Let me in"));
        await Assert.That(chat.Question?.Title).IsEqualTo("Bob asks to join Lounge");
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Later"));

        await Assert.That(room.ShowJoinRequestBanner).IsTrue();
        await Assert.That(room.JoinRequestBannerText).IsEqualTo("Bob asked to join this room.");

        room.ReviewJoinRequestsCommand.Execute(null);
        var settings = chat.RoomSettings!;
        await settings.LoadAsync();
        await Assert.That(settings.SelectedPageIndex).IsEqualTo((int)RoomSettingsPage.JoinRequests);
        await Assert.That(settings.ShowJoinRequestsPage).IsTrue();
        var row = settings.JoinRequests.Single();
        await Assert.That(row.User.UserId).IsEqualTo(Bob.UserId);
        await Assert.That(row.Reason).IsEqualTo("Let me in");

        await row.AcceptCommand.ExecuteAsync(null);
        await Assert.That(session.Log).IsEquivalentTo(["accept-join !lounge:example.org @bob:example.org"]);
        await Assert.That(settings.JoinRequests).IsEmpty();
        await Assert.That(room.ShowJoinRequestBanner).IsFalse();
    }

    [Test]
    public async Task JoinRequests_ShowInQuestionDialog_AndAcceptOrDecline()
    {
        var session = new DiscoverySession();
        await using var chat = new ChatViewModel(session, _ => { });

        chat.Apply(new JoinRequestReceived(Lounge.RoomId, "Lounge", Bob, "Let me in"));
        chat.Apply(new JoinRequestReceived(Lounge.RoomId, "Lounge", Alice, null));

        await Assert.That(chat.Question?.Title).IsEqualTo("Bob asks to join Lounge");
        await Assert.That(chat.Question?.Quote).IsEqualTo("Let me in");
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));

        await Assert.That(chat.Question?.Title).IsEqualTo("Alice asks to join Lounge");
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Decline"));

        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Log).IsEquivalentTo([
            "accept-join !lounge:example.org @bob:example.org",
            "decline-join !lounge:example.org @alice:example.org",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task PublicRoomDirectory_SearchesFiltersPagesAndActs()
    {
        var roomA = new ChatRoomPreview("!a:example.org", "Alpha", "First", null, "#alpha:example.org", 10,
            ChatJoinRule.Public, IsSpace: false, IsWorldReadable: true, IsEncrypted: null,
            IsJoined: false, IsKnocked: false, CanJoinRestricted: false);
        var roomB = new ChatRoomPreview("!b:example.org", "Beta", "Ask to join", null, "#beta:example.org", 4,
            ChatJoinRule.Knock, IsSpace: true, IsWorldReadable: false, IsEncrypted: null,
            IsJoined: false, IsKnocked: false, CanJoinRestricted: false);
        var roomC = new ChatRoomPreview("!c:example.org", "Club", "Already knocked", null, "#club:example.org", 6,
            ChatJoinRule.Knock, IsSpace: false, IsWorldReadable: false, IsEncrypted: null,
            IsJoined: false, IsKnocked: true, CanJoinRestricted: false);

        var session = new DiscoverySession
        {
            DirectoryPages =
            [
                new ChatRoomDirectoryPage([roomA], TotalEstimate: 3, HasMore: true, NextPage: null),
                new ChatRoomDirectoryPage([roomB, roomC], TotalEstimate: 3, HasMore: false, NextPage: null),
            ],
        };
        await using var chat = new ChatViewModel(session, _ => { });

        chat.OpenManageRooms(ManageRoomsPage.JoinRooms);
        var manage = chat.ManageRooms!;
        await manage.SearchPublicRoomsAsync();

        await Assert.That(manage.PublicEntries.Count).IsEqualTo(1);
        await Assert.That(manage.PublicEntries[0].ActionText).IsEqualTo("Join");
        await Assert.That(manage.HasMorePublicRooms).IsTrue();
        await Assert.That(manage.PublicSummaryText).IsEqualTo("About 3 rooms");

        await manage.LoadMorePublicRoomsAsync();
        await Assert.That(manage.PublicEntries.Count).IsEqualTo(3);
        await Assert.That(manage.PublicEntries[1].ActionText).IsEqualTo("Ask to join…");
        await Assert.That(manage.PublicEntries[2].ShowPendingBadge).IsTrue();
        await Assert.That(manage.PublicEntries[2].ActionText).IsEqualTo("Cancel request");
        await Assert.That(manage.HasMorePublicRooms).IsFalse();

        // Acting on a pending knock entry withdraws the knock in place.
        await manage.PublicEntries[2].ActCommand.ExecuteAsync(null);
        await Assert.That(session.Log).IsEquivalentTo(["withdraw !c:example.org"]);
        await Assert.That(manage.PublicEntries[2].ShowPendingBadge).IsFalse();
        await Assert.That(manage.PublicEntries[2].ActionText).IsEqualTo("Ask to join…");

        // Acting on a knock entry opens its preview dialog on top of Manage rooms.
        await manage.PublicEntries[1].ActCommand.ExecuteAsync(null);
        await Assert.That(chat.ManageRooms).IsNotNull();
        await Assert.That(chat.RoomPreview?.DisplayName).IsEqualTo("Beta");
        await Assert.That(chat.RoomPreview?.CanKnock).IsTrue();
    }

    [Test]
    public async Task RoomSettings_AccessPage_SavesJoinRuleAndRevertsOnError()
    {
        var session = new DiscoverySession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(Lounge with { JoinRule = ChatJoinRule.Invite }, null));
        var room = chat.Rooms.Single();
        var settings = new RoomSettingsViewModel(chat, room, () => { });

        await Assert.That(settings.IsInviteJoinRule).IsTrue();
        await Assert.That(settings.CanChangeJoinRule).IsTrue();

        await settings.SaveJoinRuleAsync(ChatJoinRule.Knock);
        await Assert.That(session.Log).IsEquivalentTo(["join-rule !lounge:example.org Knock"]);
        await Assert.That(settings.IsKnockJoinRule).IsTrue();

        chat.Apply(new RoomUpdated(Lounge with { JoinRule = ChatJoinRule.Knock }));
        session.FailJoinRule = true;
        await settings.SaveJoinRuleAsync(ChatJoinRule.Public);
        await Assert.That(settings.JoinRuleError).IsNotNull();
        await Assert.That(settings.IsKnockJoinRule).IsTrue();
    }

    [Test]
    public async Task RoomDirectory_IgnoresStaleSearchAndLoadMoreResults()
    {
        var firstSearch = new TaskCompletionSource<ChatRoomDirectoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSearch = new TaskCompletionSource<ChatRoomDirectoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleLoadMore = new TaskCompletionSource<ChatRoomDirectoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdSearch = new TaskCompletionSource<ChatRoomDirectoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = 0;
        var session = new ControlledDirectorySession(_ => ++call switch
        {
            1 => firstSearch.Task,
            2 => secondSearch.Task,
            _ => thirdSearch.Task,
        });
        await using var chat = new ChatViewModel(session, _ => { });
        using var manage = new ManageRoomsViewModel(chat, () => { });

        // First search is superseded before it finishes (even if it ignores cancellation and completes with a page).
        var s1 = manage.SearchPublicRoomsAsync();
        var s2 = manage.SearchPublicRoomsAsync();
        var oldRoom = new ChatRoomPreview("!old:example.org", "Old", null, null, null, 1, ChatJoinRule.Public, false, false, false, false, false, false);
        var newRoom = new ChatRoomPreview("!new:example.org", "New", null, null, null, 2, ChatJoinRule.Public, false, false, false, false, false, false);
        secondSearch.SetResult(new ChatRoomDirectoryPage([newRoom], 2, HasMore: true, NextPage: _ => staleLoadMore.Task));
        await s2;
        firstSearch.SetResult(new ChatRoomDirectoryPage([oldRoom], 1, HasMore: false, NextPage: null));
        await s1;

        await Assert.That(manage.PublicEntries.Select(e => e.DisplayName).ToList()).IsEquivalentTo(["New"]);
        await Assert.That(manage.PublicRoomsError).IsNull();

        // LoadMore is superseded by a third search; a stale error from LoadMore must not clobber PublicRoomsError.
        var more = manage.LoadMorePublicRoomsAsync();
        var s3 = manage.SearchPublicRoomsAsync();
        var thirdRoom = new ChatRoomPreview("!third:example.org", "Third", null, null, null, 3, ChatJoinRule.Public, false, false, false, false, false, false);
        thirdSearch.SetResult(new ChatRoomDirectoryPage([thirdRoom], 3, HasMore: false, NextPage: null));
        await s3;
        staleLoadMore.SetException(new InvalidOperationException("Stale failure"));
        await more;

        await Assert.That(manage.PublicEntries.Select(e => e.DisplayName).ToList()).IsEquivalentTo(["Third"]);
        await Assert.That(manage.PublicRoomsError).IsNull();
    }

    private sealed class ControlledDirectorySession(Func<CancellationToken, Task<ChatRoomDirectoryPage>> browse) : TestChatSession
    {
        public override Task<ChatRoomDirectoryPage> BrowseRoomDirectoryAsync(string? searchTerm, string? server, ChatRoomDirectoryKind kind,
            int limit, CancellationToken cancellationToken) => browse(cancellationToken);
    }

    private sealed class DiscoverySession : TestChatSession
    {
        public List<string> Log { get; } = [];
        public ChatRoomPreview? Preview { get; init; }
        public bool FailPreview { get; init; }
        public bool FailJoinRule { get; set; }
        public List<ChatRoomDirectoryPage> DirectoryPages { get; init; } = [];

        public override Task<ChatRoomPreview> GetRoomPreviewAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
            => FailPreview ? Task.FromException<ChatRoomPreview>(new InvalidOperationException("Not found."))
                : Task.FromResult(Preview!);

        public override Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        {
            Log.Add($"join {roomIdAliasOrLink}");
            return Task.FromResult(Lounge.RoomId);
        }

        public override Task KnockRoomAsync(string roomIdAliasOrLink, string? reason, CancellationToken cancellationToken)
        {
            Log.Add(reason == null ? $"knock {roomIdAliasOrLink}" : $"knock {roomIdAliasOrLink} {reason}");
            return Task.CompletedTask;
        }

        public override Task WithdrawKnockAsync(string roomId, CancellationToken cancellationToken)
        {
            Log.Add($"withdraw {roomId}");
            return Task.CompletedTask;
        }

        public override Task AcceptJoinRequestAsync(string roomId, string userId, CancellationToken cancellationToken)
        {
            Log.Add($"accept-join {roomId} {userId}");
            return Task.CompletedTask;
        }

        public override Task DeclineJoinRequestAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken)
        {
            Log.Add($"decline-join {roomId} {userId}");
            return Task.CompletedTask;
        }

        public override Task SetJoinRuleAsync(string roomId, ChatJoinRule joinRule, CancellationToken cancellationToken)
        {
            if (FailJoinRule)
                return Task.FromException(new InvalidOperationException("Forbidden."));
            Log.Add($"join-rule {roomId} {joinRule}");
            return Task.CompletedTask;
        }

        public override Task<ChatRoomDirectoryPage> BrowseRoomDirectoryAsync(string? searchTerm, string? server, ChatRoomDirectoryKind kind, int limit,
            CancellationToken cancellationToken)
        {
            if (DirectoryPages.Count == 0)
                return Task.FromResult(new ChatRoomDirectoryPage([], 0, false, null));
            return Task.FromResult(PageAt(0));
        }

        private ChatRoomDirectoryPage PageAt(int index)
        {
            var page = DirectoryPages[index];
            var hasMore = index + 1 < DirectoryPages.Count;
            return page with { HasMore = hasMore, NextPage = hasMore ? _ => Task.FromResult(PageAt(index + 1)) : null };
        }
    }
}
