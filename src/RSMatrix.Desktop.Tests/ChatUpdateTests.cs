using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;
using RSMatrix.Tests;

namespace RSMatrix.Desktop.Tests;

public class ChatUpdateTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Joining_Replays_In_Order_And_Only_Live_Mentions_Alert(bool buffered)
    {
        using var context = new MatrixTestContext();
        await context.Process("""{"next_batch":"start"}""");
        var sounds = 0;
        await using var chat = new ChatViewModel(context.Client, _ => { }, playNotificationSound: () => sounds++) { IsWindowActive = false };
        if (!buffered)
            await chat.ApplyPendingUpdatesAsync();
        await context.Process("""
            {"next_batch":"join","rooms":{"join":{"!room:example.org":{"timeline":{"events":[
              {"type":"m.room.message","sender":"@alice:example.org","event_id":"$one","origin_server_ts":1000,
               "content":{"msgtype":"m.text","body":"First"}},
              {"type":"m.room.message","sender":"@alice:example.org","event_id":"$two","origin_server_ts":2000,
               "content":{"msgtype":"m.text","body":"Second","m.mentions":{"user_ids":["@bot:example.org"]}}}
            ]}}}}}
            """);
        await chat.ApplyPendingUpdatesAsync();

        var room = chat.Rooms.Single();
        var ids = room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.EventId);
        await Assert.That(ids).IsEquivalentTo(["$one", "$two"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.LastMessagePreview).Contains("Second");
        await Assert.That(chat.IsOnline).IsTrue();
        await Assert.That(sounds).IsEqualTo(buffered ? 0 : 1);
        await Assert.That(chat.HasMessagesWhileAway).IsEqualTo(!buffered);
        await Assert.That(chat.SidebarEntries.Any(row => row.IsOpenRoom)).IsEqualTo(!buffered);
        await Assert.That(chat.SelectedConversation).IsNull();
    }

    [Test]
    public async Task Previews_Use_Formatted_Text_Only_When_The_Sender_Provides_Html()
    {
        using var context = new MatrixTestContext();
        await using var chat = new ChatViewModel(context.Client, _ => { });
        var room = new TestRoom("!room:example.org", "Room");
        var alice = new Chat.ChatUser("@alice:example.org", "Alice");
        chat.Receive(room, chat.Message(room, "$one", alice, "**literal**"));
        var shown = chat.Rooms.Single();
        await Assert.That(shown.LastMessagePreview).IsEqualTo("Alice: **literal**");

        chat.ChangeMessage(chat.Message(room, "$one", alice, "**literal**", html: "<strong>literal</strong>", isEdited: true));
        await Assert.That(shown.LastMessagePreview).IsEqualTo("Alice: literal");
        chat.Receive(room, chat.Message(room, "$two", alice, "Reply", replyToEventId: "$one"));
        await Assert.That(shown.Timeline.LastMessage!.ReplyToPreview).IsEqualTo("literal");
    }

    [Test]
    public async Task Startup_Uses_Cached_Preview_And_Preserves_A_Buffered_Disconnect()
    {
        using var context = new MatrixTestContext();
        var room = new TestRoom("!room:example.org", "Room");
        context.Room(room.RoomId).IsJoined = true;
        context.Client.CacheMessage(room, "$cached", "Cached");
        context.Client.UpdateWriter.TryWrite(new ConnectionChanged(false, new HttpRequestException("Offline")));
        await using var chat = new ChatViewModel(context.Client, _ => { }) { IsWindowActive = false };
        await chat.ApplyPendingUpdatesAsync();

        await Assert.That(chat.Rooms.Single().LastMessagePreview).Contains("Cached");
        await Assert.That(chat.IsOnline).IsFalse();
        await Assert.That(chat.ConnectionDetail).IsEqualTo("Offline");
        context.Client.UpdateWriter.TryWrite(new ConnectionChanged(true, null));
        await chat.ApplyPendingUpdatesAsync();
        await Assert.That(chat.IsOnline).IsTrue();
        await Assert.That(chat.ConnectionDetail).IsNull();
    }

    [Test]
    public async Task LeavingTheReplacementRestoresTheOldRoomsPreviewAndActivity()
    {
        using var context = new MatrixTestContext();
        await using var chat = new ChatViewModel(context.Client, _ => { });
        var old = new TestRoom("!old:example.org", "Old") { IsUpgraded = true };
        var model = old.Apply(chat);
        model.IsReplaced = true;
        context.Client.CacheMessage(old, "$cached", "Last message");
        await chat.ApplyPendingUpdatesAsync();
        await Assert.That(chat.Rooms).IsEmpty();

        model.IsReplaced = false;
        chat.Apply(new RoomChanged(model, RoomChange.Replaced));

        var restored = chat.Rooms.Single();
        await Assert.That(restored.LastMessagePreview).Contains("Last message");
        await Assert.That(restored.LastActivity).IsEqualTo(DateTimeOffset.UnixEpoch);
    }

    [Test]
    public async Task Closing_Chat_Stops_The_Update_Reader_While_Waiting_For_Sync()
    {
        using var context = new MatrixTestContext();
        await using var chat = new ChatViewModel(context.Client, _ => { });
        var reading = chat.RunAsync();
        await Wait.UntilAsync(() => chat.IsOnline);
        await chat.DisposeAsync();
        await reading.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(chat.IsStopped).IsFalse();
    }

    [Test]
    public async Task QueuedRoomChanges_ReadTheLatestName_AndMessagesKeepTheirOwnContent()
    {
        using var context = new MatrixTestContext();
        await context.Process("""{"next_batch":"start","rooms":{"join":{"!room:example.org":{}}}}""");
        await using var chat = new ChatViewModel(context.Client, _ => { }) { IsWindowActive = false };
        await chat.ApplyPendingUpdatesAsync();
        var room = chat.Rooms.Single();

        await context.Process(RenameAndSend("one", "First", "Hello"));
        var first = context.ReadUpdates();
        await context.Process(RenameAndSend("two", "Second", "World"));
        chat.Apply(first.First(u => u.Value is RoomChanged { Change: RoomChange.Name }));
        await Assert.That(room.Name).IsEqualTo("Second");

        var changed = new List<string?>();
        room.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        foreach (var update in first.Where(u => u.Value is not RoomChanged { Change: RoomChange.Name }))
            chat.Apply(update);
        await chat.ApplyPendingUpdatesAsync();
        await Assert.That(room.Timeline.Messages.Find("$one")!.Body).IsEqualTo("Hello");
        await Assert.That(room.Timeline.Messages.Find("$two")!.Body).IsEqualTo("World");
        await Assert.That(room.HasUnread).IsTrue();
        await Assert.That(changed).DoesNotContain(nameof(RoomViewModel.FlaggedMembers));
        await Assert.That(changed).DoesNotContain(nameof(RoomViewModel.ThreadUnreadCounts));

        static string RenameAndSend(string id, string name, string text) => $$$"""
            {"next_batch":"{{{id}}}","rooms":{"join":{"!room:example.org":{"timeline":{"events":[
              {"type":"m.room.name","state_key":"","sender":"@alice:example.org","event_id":"$name-{{{id}}}",
               "origin_server_ts":1000,"content":{"name":"{{{name}}}"}},
              {"type":"m.room.message","sender":"@alice:example.org","event_id":"${{{id}}}",
               "origin_server_ts":1001,"content":{"msgtype":"m.text","body":"{{{text}}}"}}
            ]
            """ + "}}}}}";
    }

    [Test]
    public async Task PendingRequest_DoesNotCountAsADirectPartnerOrEncryptionWarning()
    {
        using var context = new MatrixTestContext();
        var room = context.Room();
        room.IsJoined = true;
        room.IsDirect = true;
        room.HasEncryptionState = true;
        var alice = context.Client.GetOrAddUser(UserId.Parse("@alice:example.org"));
        var bob = context.Client.GetOrAddUser(UserId.Parse("@bob:example.org"));
        var partner = context.Client.GetOrAddUser(alice, room);
        partner.Membership = Membership.Join;
        partner.AvatarUrl = "mxc://example.org/alice";
        context.Client.GetOrAddUser(bob, room).Membership = Membership.Knock;
        alice.EncryptionNotice = new(UserEncryptionNoticeKind.IdentityChanged, "Changed");
        bob.EncryptionNotice = new(UserEncryptionNoticeKind.VerifiedIdentityChanged, "Changed");

        await using var chat = new ChatViewModel(context.Client, _ => { });
        await chat.ApplyPendingUpdatesAsync();
        var displayed = chat.Rooms.Single();
        await Assert.That(displayed.Model).IsSameReferenceAs(room);
        await Assert.That(displayed.DirectPartner?.UserId).IsEqualTo(alice.UserId.Full);
        await Assert.That(displayed.AvatarUrl).IsEqualTo(partner.AvatarUrl);
        await Assert.That(displayed.PendingJoinRequestCount).IsEqualTo(1);
        await Assert.That(displayed.FlaggedMembers.Single().UserId).IsEqualTo(alice.UserId.Full);
        await Assert.That(displayed.HasSevereEncryptionNotice).IsFalse();
    }

    [Test]
    public async Task SameVideoInTwoMessages_UsesEachSendersThumbnail()
    {
        using var context = new MatrixTestContext();
        await context.Process("""
            {"next_batch":"next","rooms":{"join":{"!room:example.org":{"timeline":{"events":[
              {"type":"m.room.message","sender":"@alice:example.org","event_id":"$one","origin_server_ts":1000,
               "content":{"msgtype":"m.video","body":"clip.mp4","url":"mxc://example.org/clip","info":{"thumbnail_url":"mxc://example.org/first"}}},
              {"type":"m.room.message","sender":"@bob:example.org","event_id":"$two","origin_server_ts":2000,
               "content":{"msgtype":"m.video","body":"clip.mp4","url":"mxc://example.org/clip","info":{"thumbnail_url":"mxc://example.org/second"}}}
            ]}}}}}
            """);
        using var loader = new MediaLoader(context.Client);
        foreach (var received in context.ReadUpdates().Select(u => u.Value).OfType<NewMessage>())
        {
            var video = MessageDocument.From(received.Message).Blocks.OfType<VideoBlock>().Single();
            await loader.LoadThumbnailAsync(video.Media);
        }

        await Assert.That(context.Requests.Select(r => r.Path.Split('?')[0])).IsEquivalentTo([
            "/_matrix/client/v1/media/thumbnail/example.org/first",
            "/_matrix/client/v1/media/thumbnail/example.org/second",
        ]);
    }

    [Test]
    public async Task EditThatReplacesTheImage_LoadsTheNewImage()
    {
        using var context = new MatrixTestContext();
        using var loader = new MediaLoader(context.Client);
        var (original, edited) = await ReceiveAndEditAsync(context,
            """{"msgtype":"m.image","body":"picture.png","url":"mxc://example.org/old"}""",
            """{"msgtype":"m.image","body":"picture.png","url":"mxc://example.org/new"}""");
        context.Requests.Clear();

        await loader.LoadImageAsync(MessageDocument.From(original).Blocks.OfType<ImageBlock>().Single().Image);
        await Assert.That(context.Requests.Select(r => r.Path)).Contains(path => path.Contains("/example.org/old"));
        context.Requests.Clear();
        await loader.LoadImageAsync(MessageDocument.From(edited).Blocks.OfType<ImageBlock>().Single().Image);
        await Assert.That(context.Requests.Select(r => r.Path)).Contains(path => path.Contains("/example.org/new"));
    }

    [Test]
    public async Task EditThatReplacesTheVideo_UsesTheNewThumbnailAndFile()
    {
        using var context = new MatrixTestContext();
        using var loader = new MediaLoader(context.Client);
        var (original, edited) = await ReceiveAndEditAsync(context,
            """{"msgtype":"m.video","body":"clip.mp4","url":"mxc://example.org/old","info":{"thumbnail_url":"mxc://example.org/oldthumb"}}""",
            """{"msgtype":"m.video","body":"clip.mp4","url":"mxc://example.org/new","info":{"thumbnail_url":"mxc://example.org/newthumb"}}""");
        // The server answers each download with the path it was asked for.
        context.Send = (request, _) => Task.FromResult(MatrixTestContext.Json(request.RequestUri!.AbsolutePath));
        var before = MessageDocument.From(original).Blocks.OfType<VideoBlock>().Single();
        var after = MessageDocument.From(edited).Blocks.OfType<VideoBlock>().Single();
        context.Requests.Clear();

        await loader.LoadThumbnailAsync(before.Media);
        await loader.LoadThumbnailAsync(after.Media);
        await Assert.That(context.Requests.Select(r => r.Path.Split('?')[0])).IsEquivalentTo([
            "/_matrix/client/v1/media/thumbnail/example.org/oldthumb",
            "/_matrix/client/v1/media/thumbnail/example.org/newthumb",
        ]);

        var oldPath = await loader.DownloadToTempAsync(before.Media, before.FileName, before.MimeType, new Progress<long>(), CancellationToken.None);
        await Assert.That(loader.TryGetTempFile(after.Media, after.FileName, after.MimeType)).IsNull();
        var newPath = await loader.DownloadToTempAsync(after.Media, after.FileName, after.MimeType, new Progress<long>(), CancellationToken.None);
        await Assert.That(await File.ReadAllTextAsync(oldPath)).EndsWith("/example.org/old");
        await Assert.That(await File.ReadAllTextAsync(newPath)).EndsWith("/example.org/new");
    }

    [Test]
    public async Task GapAfterReconnect_ReloadsHistoryFromSdk_AndKeepsPendingLocalMessage()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
            {
                return Task.FromResult(MatrixTestContext.Json("""
                    {"start":"gap-prev","chunk":[
                      {"type":"m.room.message","sender":"@alice:example.org","event_id":"$missed","origin_server_ts":1500,
                       "content":{"msgtype":"m.text","body":"Missed while offline"}}
                    ]}
                    """));
            }
            return Task.FromResult(MatrixTestContext.Json("{}"));
        };
        await context.Process("""
            {"next_batch":"s1","rooms":{"join":{"!room:example.org":{"timeline":{"events":[
              {"type":"m.room.message","sender":"@alice:example.org","event_id":"$before","origin_server_ts":1000,
               "content":{"msgtype":"m.text","body":"Before gap"}}
            ]}}}}}
            """);
        await using var chat = new ChatViewModel(context.Client, _ => { });
        await chat.ApplyPendingUpdatesAsync();
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        room.Timeline.Append(room.CreateLocalMessageViewModel(DateTimeOffset.FromUnixTimeMilliseconds(2500),
            MessageKind.Text, "Pending", PlainTextParser.Parse("Pending")));

        await context.Process("""
            {"next_batch":"s2","rooms":{"join":{"!room:example.org":{"timeline":{"limited":true,"prev_batch":"gap-prev","events":[
              {"type":"m.room.message","sender":"@alice:example.org","event_id":"$after","origin_server_ts":2000,
               "content":{"msgtype":"m.text","body":"After gap"}}
            ]}}}}}
            """);
        await chat.ApplyPendingUpdatesAsync();
        if (room.LoadOlderMessagesCommand.ExecutionTask is { } loading)
            await loading;

        var bodies = room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.Body).ToList();
        await Assert.That(bodies).IsEquivalentTo(["Missed while offline", "After gap", "Pending"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task IgnoringNewestSender_RefreshesPreviewToPreviousNonIgnoredMessage()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
            ? Task.FromResult(MatrixTestContext.Json("""{"start":"s","chunk":[]}"""))
            : Task.FromResult(MatrixTestContext.Json("{}"));
        await context.Process("""
            {"next_batch":"s1","rooms":{"join":{"!room:example.org":{"timeline":{"events":[
              {"type":"m.room.message","sender":"@bob:example.org","event_id":"$earlier","origin_server_ts":1000,
               "content":{"msgtype":"m.text","body":"Earlier from Bob"}},
              {"type":"m.room.message","sender":"@alice:example.org","event_id":"$latest","origin_server_ts":2000,
               "content":{"msgtype":"m.text","body":"Latest from Alice"}}
            ]}}}}}
            """);
        await using var chat = new ChatViewModel(context.Client, _ => { });
        await chat.ApplyPendingUpdatesAsync();
        var room = chat.Rooms.Single();
        await Assert.That(room.LastMessagePreview).Contains("Latest from Alice");
        await Assert.That(room.PreviewSender?.UserId).IsEqualTo("@alice:example.org");

        await context.Process("""
            {"next_batch":"s2","account_data":{"events":[
              {"type":"m.ignored_user_list","content":{"ignored_users":{"@alice:example.org":{}}}}
            ]}}
            """);
        await chat.ApplyPendingUpdatesAsync();

        await Assert.That(room.LastMessagePreview).Contains("Earlier from Bob");
        await Assert.That(room.PreviewSender?.UserId).IsEqualTo("@bob:example.org");
    }

    private static async Task<(Message Original, Message Edited)> ReceiveAndEditAsync(MatrixTestContext context,
        string content, string newContent)
    {
        await context.Process(Sync("$one", content));
        var original = context.ReadUpdates().Select(u => u.Value).OfType<NewMessage>().Single().Message;
        await context.Process(Sync("$edit", $$$"""
            {"msgtype":"m.text","body":"* edited","m.new_content":{{{newContent}}},"m.relates_to":{"rel_type":"m.replace","event_id":"$one"}}
            """));
        var edited = context.ReadUpdates().Select(u => u.Value).OfType<MessageChanged>().Single().Message!;
        return (original, edited);

        static string Sync(string eventId, string content) => $$$"""
            {"next_batch":"{{{eventId}}}","rooms":{"join":{"!room:example.org":{"timeline":{"events":[
              {"type":"m.room.message","sender":"@alice:example.org","event_id":"{{{eventId}}}","origin_server_ts":1000,"content":{{{content}}}}
            ]
            """ + "}}}}}";
    }
}
