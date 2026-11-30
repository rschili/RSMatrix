using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.Sample;

/// <summary>
/// Offline session with built-in rooms and messages. Shows formatting and images that RSMatrix
/// doesn't deliver yet, and serves the snapshot renderer.
/// </summary>
public sealed class SampleChatSession : IChatSession
{
    private const string LandscapeUri = "mxc://sample.local/landscape";
    private const string EmojiUri = "mxc://sample.local/emoji-smile";
    private const string LandscapeFileUri = "mxc://sample.local/landscape-original";
    private static readonly JsonSerializerOptions SourceJsonOptions =
        new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly ChatUser Me = new("@rob:sample.local", "Rob");
    private static readonly ChatUser Alice = new("@alice:sample.local", "Alice");
    private static readonly ChatUser Bob = new("@bob:sample.local", "Bob");
    private static readonly ChatUser Carol = new("@carol:sample.local", "Carol");
    private static readonly ChatUser Dave = new("@dave:sample.local", "Dave");
    private static readonly ChatUser Erin = new("@erin:sample.local", "Erin");
    private static readonly ChatUser Frank = new("@frank:sample.local", "Frank");
    private static readonly ChatUser Builder = new("@ci:sample.local", "Build Bot");
    private static readonly ChatUser Mallory = new("@mallory:sample.local", "Mallory");
    private static readonly ChatUser Spammer = new("@deals:spam.example", "Best Deals");

    // The member counts match GetMembersAsync.
    private static readonly ChatRoomInfo General = new("!general:sample.local", "General", IsEncrypted: false, IsDirect: false,
        JoinedMemberCount: 6, InvitedMemberCount: 1) { IsFavourite = true };
    private static readonly ChatRoomInfo Design = new("!design:sample.local", "Design", IsEncrypted: true, IsDirect: false,
        JoinedMemberCount: 4);
    private static readonly ChatRoomInfo AliceDirect = new("!alice:sample.local", "Alice", IsEncrypted: true, IsDirect: true,
        JoinedMemberCount: 2);
    // Only the build bot posts here.
    private static readonly ChatRoomInfo Builds = new("!builds:sample.local", "Builds", IsEncrypted: false, IsDirect: false,
        JoinedMemberCount: 3)
    {
        Permissions = new ChatRoomPermissions(SendMessages: false, SendReactions: true, Invite: false, DeleteOthersMessages: false),
    };
    private static readonly ChatRoomInfo Lounge = new("!lounge:sample.local", "Lounge", IsEncrypted: false, IsDirect: false,
        JoinedMemberCount: 6);

    private readonly Channel<ChatEvent> _events = Channel.CreateUnbounded<ChatEvent>();
    private readonly DateTimeOffset _now;
    private int _nextEventNumber;
    private readonly Dictionary<string, int> _historyPageByOldestEventId = [];
    private readonly ConcurrentDictionary<string, ChatPresence> _presenceByUserId;
    private readonly ConcurrentDictionary<string, byte[]> _uploadsByUri = new(StringComparer.Ordinal);
    // The first unread message by room ID.
    private readonly ConcurrentDictionary<string, string> _firstUnreadEventIds = new(StringComparer.Ordinal);

    public SampleChatSession(DateTimeOffset? now = null)
    {
        _now = now ?? DateTimeOffset.Now;
        _presenceByUserId = new(new Dictionary<string, ChatPresence>
        {
            [Me.UserId] = new(PresenceState.Online, IsCurrentlyActive: true),
            [Alice.UserId] = new(PresenceState.Online, "Reviewing the login screen", IsCurrentlyActive: true),
            [Bob.UserId] = new(PresenceState.Away, LastActiveAt: _now.AddMinutes(-25)),
            [Carol.UserId] = new(PresenceState.Online, "🍜 lunch", _now.AddMinutes(-2)),
            [Dave.UserId] = new(PresenceState.Offline, LastActiveAt: _now.AddDays(-1)),
            [Erin.UserId] = new(PresenceState.Offline, "On vacation until Monday", _now.AddDays(-9)),
            [Builder.UserId] = new(PresenceState.Online, IsCurrentlyActive: true),
        }, StringComparer.Ordinal);
        // Lounge is in no space, so the space bar shows all three kinds of groups.
        _events.Writer.TryWrite(new SpacesChanged([
            new ChatSpaceInfo("!rsmatrix:sample.local", "RSMatrix", null, [General.RoomId, Design.RoomId, Builds.RoomId]),
        ]));
        foreach (var chatEvent in CreateEvents())
            _events.Writer.TryWrite(chatEvent);
        _events.Writer.TryWrite(new ConnectionChanged(ConnectionState.Online, null));
        // Arrive after the initial sync, so they're unread.
        var designMessage = CreateMessage(Design, Carol, _now.AddMinutes(-3), ChatMessageKind.Text, "Rob, can you check the new icons?",
            "<a href=\"https://matrix.to/#/@rob:sample.local\">Rob</a>, can you check the new icons?");
        _firstUnreadEventIds[Design.RoomId] = designMessage.EventId;
        _events.Writer.TryWrite(new MessageReceived(Design with { NotificationCount = 1, MentionCount = 1, HasUnread = true }, designMessage));
        var loungeMessage = CreateMessage(Lounge, Carol, _now.AddMinutes(-1), ChatMessageKind.Text, "Lunch at 12 tomorrow, then?");
        _firstUnreadEventIds[Lounge.RoomId] = loungeMessage.EventId;
        _events.Writer.TryWrite(new MessageReceived(Lounge with { NotificationCount = 1, HasUnread = true }, loungeMessage));
        _events.Writer.TryWrite(new TypingChanged(Lounge.RoomId, [Alice]));
    }

    public ChatUser CurrentUser { get; private set; } = Me;

    public ChatPresence? CurrentUserPresence => _presenceByUserId[Me.UserId];

    public string ServerName => "sample.local";

    public ChatServer Server => new("https://matrix.sample.local",
        ["r0.5.0", "r0.6.0", "r0.6.1", .. Enumerable.Range(1, 12).Select(minor => $"v1.{minor}")]);

    public IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken)
        => _events.Reader.ReadAllAsync(cancellationToken);

    public async Task<string> SendTextAsync(string roomId, string text, string? replyToEventId, string? threadRootId,
        CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        var room = AllRooms.First(r => r.RoomId == roomId);
        var message = CreateMessage(room, Me, DateTimeOffset.Now, ChatMessageKind.Text, text,
            threadRootId: threadRootId, replyToEventId: replyToEventId);
        _events.Writer.TryWrite(new MessageReceived(room, message));
        _ = ReadLaterAsync(room, message.EventId);
        return message.EventId;
    }

    public long? MaxUploadSize => 10_000_000;

    public async Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
        CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        await using (var content = file.OpenContent())
            await content.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        var uri = $"mxc://sample.local/upload-{Interlocked.Increment(ref _nextEventNumber)}";
        _uploadsByUri[uri] = memory.ToArray();
        var room = AllRooms.First(r => r.RoomId == roomId);
        var message = file.Image is { } image
            ? CreateMessage(room, Me, DateTimeOffset.Now, ChatMessageKind.Image, file.FileName, threadRootId: threadRootId,
                replyToEventId: replyToEventId, image: new MediaReference(uri, file.FileName, image.Width, image.Height))
            : CreateMessage(room, Me, DateTimeOffset.Now, ChatMessageKind.Text, file.FileName, threadRootId: threadRootId,
                replyToEventId: replyToEventId, file: new FileBlock(uri, file.FileName, file.Size));
        _events.Writer.TryWrite(new MessageReceived(room, message));
        return message.EventId;
    }

    // The app shows edits and deletions right away; the sample has nothing to send back.
    public Task EditMessageAsync(string roomId, string eventId, string text, CancellationToken cancellationToken)
        => Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);

    public Task DeleteMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);

    public async Task SendReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        _events.Writer.TryWrite(new ReactionReceived(roomId, targetEventId, key, Me));
    }

    public async Task RemoveReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        _events.Writer.TryWrite(new ReactionRemoved(roomId, targetEventId, key, Me));
    }

    /// <summary>Someone in the room reads a sent message after a moment.</summary>
    private async Task ReadLaterAsync(ChatRoomInfo room, string eventId)
    {
        var reader = room.RoomId == Lounge.RoomId || room.RoomId == Design.RoomId ? Carol : room.RoomId == Builds.RoomId ? null : Alice;
        if (reader == null)
            return;
        await Task.Delay(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);
        _events.Writer.TryWrite(new ReceiptReceived(room.RoomId, eventId, reader));
    }

    public async Task<HistoryPage> LoadHistoryAsync(string roomId, string? beforeEventId, int limit, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(false);
        if (roomId != Lounge.RoomId)
            return new HistoryPage([], false);

        // The lounge has three pages of older small talk to try scrolling back.
        var page = beforeEventId != null && _historyPageByOldestEventId.TryGetValue(beforeEventId, out var previous) ? previous + 1 : 0;
        var start = _now.AddDays(-3 - page);
        var senders = new[] { Alice, Bob, Carol, Me };
        var messages = Enumerable.Range(0, limit)
            .Select(i => CreateMessage(Lounge, senders[(i + page) % senders.Length], start.AddMinutes(i * 7),
                ChatMessageKind.Text, $"Older message {page * limit + limit - i} from the archive."))
            .ToList();
        _historyPageByOldestEventId[messages[0].EventId] = page;
        return new HistoryPage(messages, page < 2);
    }

    public Task<string?> GetFirstUnreadEventIdAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult(_firstUnreadEventIds.GetValueOrDefault(roomId));

    public Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken)
    {
        if (AllRooms.FirstOrDefault(r => r.RoomId == roomId) is { } room && _firstUnreadEventIds.TryRemove(roomId, out _))
            _events.Writer.TryWrite(new RoomUpdated(room));
        return Task.CompletedTask;
    }

    // The sample's unread rooms have only one unread message, so reading part of them changes nothing.
    public Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken) => Task.CompletedTask;

    // Sample replies and threads only point at messages the timeline already has.
    public Task<ChatMessage?> GetMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => Task.FromResult<ChatMessage?>(null);

    // Sample events always carry their reactions.
    public Task<IReadOnlyList<ChatReaction>?> GetReactionsAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatReaction>?>(null);

    public async Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken).ConfigureAwait(false);
        ChatUser[] joined = roomId switch
        {
            _ when roomId == AliceDirect.RoomId => [Me, Alice],
            _ when roomId == Builds.RoomId => [Me, Bob, Builder],
            _ when roomId == Design.RoomId => [Me, Alice, Carol, Erin],
            _ => [Me, Alice, Bob, Carol, Dave, Erin],
        };
        var invited = roomId == General.RoomId ? _invitedToGeneral.ToArray() : [];
        joined = roomId == General.RoomId ? joined.Where(u => !_removedFromGeneral.Contains(u.UserId)).ToArray() : joined;
        return [.. joined.Select(u => ToMember(roomId, u, isInvited: false)), .. invited.Select(u => ToMember(roomId, u, isInvited: true))];
    }

    private static ChatRole RoleOf(string roomId, ChatUser user)
    {
        if (roomId == Builds.RoomId)
            return user == Builder ? ChatRole.Admin : ChatRole.User;
        if (user == Alice || (roomId == General.RoomId && user == Me))
            return ChatRole.Admin;
        return roomId == General.RoomId && user == Bob ? ChatRole.Moderator : ChatRole.User;
    }

    // The user is an admin in General, so moderation shows there.
    private static bool CanRemove(string roomId, ChatUser user) => roomId == General.RoomId && RoleOf(roomId, user) < ChatRole.Admin;

    private ChatMember ToMember(string roomId, ChatUser user, bool isInvited)
        => new(user, isInvited, _presenceByUserId.GetValueOrDefault(user.UserId), isInvited ? ChatRole.User : RoleOf(roomId, user),
            _ignoredUsers.Any(u => u.UserId == user.UserId), CanRemove(roomId, user), CanRemove(roomId, user));

    private readonly List<ChatUser> _invitedToGeneral = [Frank];
    private readonly HashSet<string> _removedFromGeneral = new(StringComparer.Ordinal);
    private readonly List<ChatBan> _bannedFromGeneral = [new(Mallory, Alice, "Spam links", CanUnban: true)];
    private readonly List<ChatUser> _ignoredUsers = [Spammer];

    public Task<IReadOnlyList<ChatBan>> GetBannedUsersAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatBan>>(roomId == General.RoomId ? [.. _bannedFromGeneral] : []);

    public async Task KickAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        _invitedToGeneral.RemoveAll(u => u.UserId == userId);
        _removedFromGeneral.Add(userId);
    }

    public async Task BanAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken)
    {
        await KickAsync(roomId, userId, reason, cancellationToken).ConfigureAwait(false);
        _bannedFromGeneral.Add(new ChatBan(FindUser(userId), Me, reason, CanUnban: true));
    }

    public async Task UnbanAsync(string roomId, string userId, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        _bannedFromGeneral.RemoveAll(ban => ban.User.UserId == userId);
    }

    private static ChatUser FindUser(string userId)
        => new[] { Alice, Bob, Carol, Dave, Erin, Frank }.FirstOrDefault(u => u.UserId == userId) ?? new ChatUser(userId, userId);

    public IReadOnlyList<ChatUser> IgnoredUsers => [.. _ignoredUsers];

    public async Task IgnoreUserAsync(string userId, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        if (_ignoredUsers.All(u => u.UserId != userId))
            _ignoredUsers.Add(FindUser(userId));
    }

    public async Task UnignoreUserAsync(string userId, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        _ignoredUsers.RemoveAll(u => u.UserId == userId);
    }

    public async Task SetPresenceAsync(PresenceState state, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        ReportOwnPresence(CurrentUserPresence! with { State = state, IsCurrentlyActive = state == PresenceState.Online });
    }

    public async Task SetStatusMessageAsync(string? statusMessage, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        ReportOwnPresence(CurrentUserPresence! with { StatusMessage = statusMessage });
    }

    public async Task SetDisplayNameAsync(string name, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(false);
        CurrentUser = CurrentUser with { DisplayName = name };
    }

    public async Task SetAvatarAsync(EncodedImage picture, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        var uri = $"mxc://sample.local/upload-{Interlocked.Increment(ref _nextEventNumber)}";
        _uploadsByUri[uri] = picture.Content;
        CurrentUser = CurrentUser with { AvatarUrl = uri };
    }

    public async Task RemoveAvatarAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(false);
        CurrentUser = CurrentUser with { AvatarUrl = null };
    }

    private void ReportOwnPresence(ChatPresence presence)
    {
        _presenceByUserId[Me.UserId] = presence;
        _events.Writer.TryWrite(new PresenceChanged(Me.UserId, presence));
    }

    // The sample images are small enough to serve as their own thumbnails.
    public Task<byte[]?> DownloadThumbnailAsync(string mxcUri, int width, int height, bool crop, CancellationToken cancellationToken)
        => DownloadMediaAsync(mxcUri, cancellationToken);

    public async Task<byte[]?> DownloadMediaAsync(string mxcUri, CancellationToken cancellationToken)
    {
        if (_uploadsByUri.TryGetValue(mxcUri, out var upload))
            return upload;
        var name = mxcUri switch
        {
            LandscapeUri or LandscapeFileUri => "landscape.png",
            EmojiUri => "emoji-smile.png",
            _ => null,
        };
        if (name == null)
            return null;
        await using var stream = typeof(SampleChatSession).Assembly.GetManifestResourceStream($"RSMatrix.Desktop.Sample.{name}");
        if (stream == null)
            return null;
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    public async Task DownloadMediaAsync(string mxcUri, Stream destination, CancellationToken cancellationToken)
    {
        var content = await DownloadMediaAsync(mxcUri, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException("The sample has no such file.");
        // Slow enough to see the progress bar.
        for (var offset = 0; offset < content.Length; offset += 4096)
        {
            await destination.WriteAsync(content.AsMemory(offset, Math.Min(4096, content.Length - offset)), cancellationToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(40), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The sample's recovery key. Confirming with anything else fails.</summary>
    public const string RecoveryKey = "EsUC xSqr 5qQ8 kE5P vQ3G GwGb 3Ug9 X8iN hLz4 DgY6 fMNh 1Ane";

    /// <summary>Starts as confirmed; the snapshots set another value to show the security screen.</summary>
    public LoginSecurity Security { get; init; } = LoginSecurity.Confirmed;

    public Task<string> SetUpEncryptionAsync() => Task.FromResult(RecoveryKey);

    public Task ConfirmWithRecoveryKeyAsync(string recoveryKey) => recoveryKey == RecoveryKey
        ? Task.CompletedTask
        : Task.FromException(new ArgumentException("The recovery key does not belong to the account."));

    public Task<string> ResetEncryptionAsync(string password) => Task.FromResult(RecoveryKey);

    public Task<IEmojiConfirmation> ConfirmFromOtherAppAsync(CancellationToken cancellationToken)
        => Task.FromResult<IEmojiConfirmation>(new SampleEmojiConfirmation());

    /// <summary>Another app accepts after a moment; the emojis always match.</summary>
    private sealed class SampleEmojiConfirmation : IEmojiConfirmation
    {
        public async Task<IReadOnlyList<ConfirmationEmoji>> GetEmojisAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), cancellationToken).ConfigureAwait(false);
            return [new("🐶", "Dog"), new("🔑", "Key"), new("🚀", "Rocket"), new("🌵", "Cactus"), new("🎸", "Guitar"),
                new("💡", "Light Bulb"), new("☂️", "Umbrella")];
        }

        public Task ConfirmAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _events.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    private readonly ConcurrentDictionary<string, bool> _changedFavourites = new(StringComparer.Ordinal);

    private IEnumerable<ChatRoomInfo> AllRooms => new[] { General, Design, AliceDirect, Builds, Lounge }
        .Select(room => _changedFavourites.TryGetValue(room.RoomId, out var isFavourite) ? room with { IsFavourite = isFavourite } : room);

    public Task SetFavouriteAsync(string roomId, bool isFavourite, CancellationToken cancellationToken)
    {
        _changedFavourites[roomId] = isFavourite;
        _events.Writer.TryWrite(new RoomUpdated(AllRooms.First(room => room.RoomId == roomId)));
        return Task.CompletedTask;
    }

    private IEnumerable<ChatEvent> CreateEvents()
    {
        var yesterday = _now.Date.AddDays(-1).AddHours(17);
        var today = _now.AddMinutes(-42);

        MessageReceived Text(ChatRoomInfo room, ChatUser sender, DateTimeOffset time, string body,
            MessageReceived? replyTo = null)
            => new(room, CreateMessage(room, sender, time, ChatMessageKind.Text, body,
                replyToEventId: replyTo?.Message.EventId));
        MessageReceived Html(ChatRoomInfo room, ChatUser sender, DateTimeOffset time, string body, string html,
            ChatMessageKind kind = ChatMessageKind.Text, MessageReceived? replyTo = null)
            => new(room, CreateMessage(room, sender, time, kind, body, html, replyToEventId: replyTo?.Message.EventId));
        MessageReceived InThread(MessageReceived root, ChatUser sender, DateTimeOffset time, string body)
            => new(root.Room, CreateMessage(root.Room, sender, time, ChatMessageKind.Text, body,
                threadRootId: root.Message.EventId));
        ReactionReceived React(MessageReceived target, string key, ChatUser sender)
            => new(target.Room.RoomId, target.Message.EventId, key, sender);
        ReceiptReceived Read(MessageReceived target, ChatUser user)
            => new(target.Room.RoomId, target.Message.EventId, user);

        yield return Text(Lounge, Dave, yesterday.AddHours(-4), "Wordle 4/6\n\n⬜⬜🟨⬜⬜\n🟨⬜⬜🟩⬜\n⬜🟩⬜🟩🟩\n🟩🟩🟩🟩🟩");
        yield return Text(Lounge, Carol, yesterday.AddHours(-3), "Anyone up for lunch tomorrow?");
        var usualPlace = Text(Lounge, Bob, yesterday.AddHours(-2.9), "Sure, the usual place?");
        yield return usualPlace;
        yield return Read(usualPlace, Alice);

        var question = Text(General, Alice, yesterday, "Has anyone tried the new desktop client yet?");
        yield return question;
        yield return React(question, "👀", Bob);
        yield return React(question, "👀", Carol);
        yield return InThread(question, Bob, yesterday.AddMinutes(10), "Tried it this morning. Scrolling back feels smooth.");
        yield return InThread(question, Alice, yesterday.AddMinutes(12), "Same here. The dark theme is nice too.");
        yield return Text(General, Bob, yesterday.AddMinutes(2), "Not yet. Is it built on RSMatrix?");
        var answer = Html(General, Alice, yesterday.AddMinutes(3),
            "Yes, Avalonia on top of RSMatrix, with a small adapter in between.",
            "Yes, <b>Avalonia</b> on top of <em>RSMatrix</em>, with a small <code>IChatSession</code> adapter in between.");
        yield return answer;
        yield return React(answer, "🚀", Bob);
        yield return React(answer, "🚀", Me);
        yield return React(answer, "🍪", Carol);
        yield return React(answer, "🍪", Bob);
        yield return React(answer, "🍪", Me);
        yield return React(answer, "☕", Carol);
        yield return Text(General, Alice, yesterday.AddMinutes(3.5),
            "It renders the HTML subset from the spec natively, so nothing goes through a browser engine.");

        yield return Html(General, Bob, today, "Rob: nice. What about code?",
            "<a href=\"https://matrix.to/#/@rob:sample.local\">Rob</a>: nice. What about code?");
        var code = Html(General, Me, today.AddMinutes(1), "Code blocks keep their whitespace:",
            """
            <p>Code blocks keep their whitespace:</p>
            <pre><code class="language-csharp">await foreach (var update in client.Updates.ReadAllAsync(token))
            {
                if (update is NewMessage { Message.Body: "ping" } ping)
                    await ping.Message.ReplyAsync("pong");
            }
            </code></pre>
            """);
        yield return code;
        yield return React(code, "👍", Bob);
        yield return InThread(code, Carol, today.AddMinutes(2), "Does it highlight syntax?");
        yield return InThread(code, Me, today.AddMinutes(3), "Not yet, it's monospace only.");
        yield return Html(General, Carol, today.AddMinutes(4), "> Code blocks keep their whitespace\nAnd quotes?",
            "<blockquote><p>Code blocks keep their whitespace</p></blockquote><p>And quotes? And <s>strikethrough</s>, <u>underline</u>, H<sub>2</sub>O and E = mc<sup>2</sup>?</p>",
            replyTo: code);
        var lists = Html(General, Me, today.AddMinutes(5), "All of them. Lists too.",
            """
            <p>All of them. Lists too:</p>
            <ol start="3"><li>numbered lists keep their <code>start</code></li><li>nested lists work
            <ul><li>like this</li><li>and this</li></ul></li></ol>
            <p>Colors are allowed by the spec: <span data-mx-color="#2e7d32">green</span> and <span data-mx-bg-color="#fff3a0" data-mx-color="#222222">highlighted</span>. Spoilers stay hidden: <span data-mx-spoiler>the butler did it</span>.</p>
            """);
        yield return lists;
        yield return InThread(lists, Alice, today.AddMinutes(8), "Tables too?");
        yield return InThread(lists, Me, today.AddMinutes(9), "Yes, have a look at the Builds room.");
        yield return Html(General, Alice, today.AddMinutes(6), "<script>alert('hi')</script> Unsafe tags are dropped",
            "<script>alert('hi')</script><p onclick=\"steal()\">Unsafe tags are dropped, and <a href=\"javascript:alert(1)\">this link</a> stays plain text. Remote images are not loaded: <img src=\"https://tracker.example/pixel.png\" alt=\"[tracking pixel]\"></p>");
        var deleted = Text(General, Dave, today.AddMinutes(6.5), "");
        yield return deleted with { Message = deleted.Message with { IsDeleted = true } };
        var links = Text(General, Bob, today.AddMinutes(7),
            "Plain messages get their links detected: https://spec.matrix.org/v1.17/client-server-api/ and line breaks\nare\nkept.");
        yield return links with { Message = links.Message with { IsEdited = true } };
        var longMessage = Text(General, Carol, today.AddMinutes(30),
            "Long messages wrap nicely. Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt ut labore et dolore magna aliqua. Ut enim ad minim veniam, quis nostrud exercitation ullamco laboris nisi ut aliquip ex ea commodo consequat. 🎉");
        yield return longMessage;
        yield return Read(longMessage, Dave);
        yield return InThread(longMessage, Bob, today.AddMinutes(33), "Lorem ipsum never gets old.");
        yield return Html(Design, Carol, today.AddMinutes(-20), "Moodboard for the login screen",
            "<p>Moodboard for the login screen <img src=\"" + EmojiUri + "\" height=\"20\" alt=\":smile:\"></p>");
        var landscape = new MessageReceived(Design, CreateMessage(Design, Carol, today.AddMinutes(-19), ChatMessageKind.Image,
            "landscape.png", image: new MediaReference(LandscapeUri, "landscape.png", 960, 600)));
        yield return landscape;
        yield return React(landscape, "😍", Me);
        yield return InThread(landscape, Me, today.AddMinutes(-15), "Is that from the Alps?");
        yield return InThread(landscape, Carol, today.AddMinutes(-14), "The Dolomites, last summer.");
        yield return new MessageReceived(Design, CreateMessage(Design, Carol, today.AddMinutes(-13), ChatMessageKind.Text,
            "landscape-original.png", file: new FileBlock(LandscapeFileUri, "landscape-original.png", 33699)));
        var calmColors = Text(Design, Me, today.AddMinutes(-10), "Calm colors, I like it. Keep the chrome minimal.");
        yield return calmColors;
        yield return Read(calmColors, Carol);

        var review = Text(AliceDirect, Alice, today.AddMinutes(-35), "Are we still on for the review on Friday?");
        yield return review;
        var screenshots = Text(AliceDirect, Me, today.AddMinutes(-33), "Yes. I'll bring the screenshots.", replyTo: review);
        yield return screenshots;
        yield return React(screenshots, "👍", Alice);
        yield return Read(screenshots, Alice);

        yield return Html(Builds, Builder, today.AddMinutes(-5), "Build 412 passed",
            """
            <h3>Build 412 passed</h3>
            <table><tr><th>Project</th><th>Tests</th><th>Time</th></tr>
            <tr><td>RSMatrix</td><td>312 passed</td><td>41 s</td></tr>
            <tr><td>RSMatrix.Desktop</td><td>28 passed</td><td>3 s</td></tr></table>
            <p>Details: <a href="https://github.com/rschili/RSMatrix/actions">GitHub Actions</a></p>
            """, ChatMessageKind.Notice);
        var waves = new MessageReceived(General, CreateMessage(General, Bob, today.AddMinutes(31), ChatMessageKind.Emote, "waves"));
        yield return waves;
        yield return Read(waves, Alice);
        yield return Read(waves, Carol);
        yield return Read(waves, Erin);
        yield return Read(waves, Frank);
    }

    private ChatMessage CreateMessage(ChatRoomInfo room, ChatUser sender, DateTimeOffset timestamp, ChatMessageKind kind,
        string body, string? html = null, MediaReference? image = null, string? threadRootId = null, string? replyToEventId = null,
        FileBlock? file = null)
    {
        var eventId = $"$sample{Interlocked.Increment(ref _nextEventNumber)}";
        var document = image != null ? new MessageDocument([new ImageBlock(image)])
            : file != null ? new MessageDocument([file])
            : html != null ? MatrixHtmlParser.Parse(html)
            : PlainTextParser.Parse(body);

        var content = new JsonObject
        {
            ["msgtype"] = kind switch
            {
                ChatMessageKind.Notice => "m.notice",
                ChatMessageKind.Emote => "m.emote",
                ChatMessageKind.Image => "m.image",
                _ when file != null => "m.file",
                _ => "m.text",
            },
            ["body"] = body,
        };
        if (html != null)
        {
            content["format"] = "org.matrix.custom.html";
            content["formatted_body"] = html;
        }
        if (image != null)
        {
            content["url"] = image.MxcUri;
            content["info"] = new JsonObject { ["w"] = image.Width, ["h"] = image.Height };
        }
        if (file != null)
        {
            content["url"] = file.MxcUri;
            content["info"] = new JsonObject { ["mimetype"] = "image/png", ["size"] = file.Size };
        }
        if (threadRootId != null)
            content["m.relates_to"] = new JsonObject { ["rel_type"] = "m.thread", ["event_id"] = threadRootId };
        else if (replyToEventId != null)
            content["m.relates_to"] = new JsonObject { ["m.in_reply_to"] = new JsonObject { ["event_id"] = replyToEventId } };
        var source = new JsonObject
        {
            ["type"] = "m.room.message",
            ["event_id"] = eventId,
            ["room_id"] = room.RoomId,
            ["sender"] = sender.UserId,
            ["origin_server_ts"] = timestamp.ToUnixTimeMilliseconds(),
            ["content"] = content,
        };

        return new ChatMessage(room.RoomId, eventId, sender, timestamp, kind, body, document, room.IsEncrypted,
            threadRootId, replyToEventId, source.ToJsonString(SourceJsonOptions));
    }
}
