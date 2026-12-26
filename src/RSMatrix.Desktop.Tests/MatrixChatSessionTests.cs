using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Matrix;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;
using RSMatrix.Tests;

namespace RSMatrix.Desktop.Tests;

public class MatrixChatSessionTests
{
    [Test]
    public async Task QueuedRoomChanges_ReadTheLatestName_AndMessagesKeepTheirOwnContent()
    {
        using var context = new MatrixTestContext();
        await context.Process("""{"next_batch":"start","rooms":{"join":{"!room:example.org":{}}}}""");
        var session = new MatrixChatSession(context.Client, NullLogger.Instance, recoveryKeyFile: null);
        await using var chat = new ChatViewModel(session, _ => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var events = session.ReadEventsAsync(timeout.Token);
        chat.Apply(await events.OfType<RoomJoined>().FirstAsync());
        var room = chat.Rooms.Single();

        await context.Process(RenameAndSend("one", "First", "Hello"));
        var rename = await events.OfType<RoomUpdated>().FirstAsync();
        await context.Process(RenameAndSend("two", "Second", "World"));
        chat.Apply(rename);
        await Assert.That(room.Name).IsEqualTo("Second");

        var changed = new List<string?>();
        room.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        await foreach (var update in events)
        {
            chat.Apply(update);
            if (update is MessageReceived { Message.Id: "$two" })
                break;
        }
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

        var session = new MatrixChatSession(context.Client, NullLogger.Instance, recoveryKeyFile: null);
        await using var chat = new ChatViewModel(session, _ => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var joined = await session.ReadEventsAsync(timeout.Token).OfType<RoomJoined>().FirstAsync();
        chat.Apply(joined);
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
        await using var session = new MatrixChatSession(context.Client, NullLogger.Instance, recoveryKeyFile: null);
        using var loader = new MediaLoader(session.Client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var received in session.ReadEventsAsync(timeout.Token).OfType<MessageReceived>().Take(2))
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
        await using var session = new MatrixChatSession(context.Client, NullLogger.Instance, recoveryKeyFile: null);
        using var loader = new MediaLoader(session.Client);
        var (original, edited) = await ReceiveAndEditAsync(context, session,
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
        await using var session = new MatrixChatSession(context.Client, NullLogger.Instance, recoveryKeyFile: null);
        using var loader = new MediaLoader(session.Client);
        var (original, edited) = await ReceiveAndEditAsync(context, session,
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
        var session = new MatrixChatSession(context.Client, NullLogger.Instance, recoveryKeyFile: null);
        await using var chat = new ChatViewModel(session, _ => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var events = session.ReadEventsAsync(timeout.Token);
        await foreach (var update in events)
        {
            chat.Apply(update);
            if (update is MessageReceived { Message.Id: "$before" })
                break;
        }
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
        await foreach (var update in events)
        {
            chat.Apply(update);
            if (update is MessageReceived { Message.Id: "$after" })
                break;
        }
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
        var session = new MatrixChatSession(context.Client, NullLogger.Instance, recoveryKeyFile: null);
        await using var chat = new ChatViewModel(session, _ => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var events = session.ReadEventsAsync(timeout.Token);
        await foreach (var update in events)
        {
            chat.Apply(update);
            if (update is MessageReceived { Message.Id: "$latest" })
                break;
        }
        var room = chat.Rooms.Single();
        await Assert.That(room.LastMessagePreview).Contains("Latest from Alice");

        await context.Process("""
            {"next_batch":"s2","account_data":{"events":[
              {"type":"m.ignored_user_list","content":{"ignored_users":{"@alice:example.org":{}}}}
            ]}}
            """);
        chat.Apply(await events.OfType<Chat.IgnoredUsersChanged>().FirstAsync());

        await Assert.That(room.LastMessagePreview).Contains("Earlier from Bob");
    }

    private static async Task<(Message Original, Message Edited)> ReceiveAndEditAsync(MatrixTestContext context,
        MatrixChatSession session, string content, string newContent)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var events = session.ReadEventsAsync(timeout.Token);
        await context.Process(Sync("$one", content));
        var original = (await events.OfType<MessageReceived>().FirstAsync()).Message;
        await context.Process(Sync("$edit", $$$"""
            {"msgtype":"m.text","body":"* edited","m.new_content":{{{newContent}}},"m.relates_to":{"rel_type":"m.replace","event_id":"$one"}}
            """));
        var edited = (await events.OfType<MessageUpdated>().FirstAsync()).Message!;
        return (original, edited);

        static string Sync(string eventId, string content) => $$$"""
            {"next_batch":"{{{eventId}}}","rooms":{"join":{"!room:example.org":{"timeline":{"events":[
              {"type":"m.room.message","sender":"@alice:example.org","event_id":"{{{eventId}}}","origin_server_ts":1000,"content":{{{content}}}}
            ]
            """ + "}}}}}";
    }
}
