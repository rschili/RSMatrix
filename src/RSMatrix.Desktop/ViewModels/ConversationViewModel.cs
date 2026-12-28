using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>A room's main timeline or one of its threads: messages with a composer below.</summary>
public abstract partial class ConversationViewModel : ObservableObject
{
    protected ConversationViewModel(ChatViewModel chat, RoomMessages messages)
    {
        Chat = chat;
        Timeline = new RoomTimeline(messages, chat.GetToday);
    }

    protected internal ChatViewModel Chat { get; }

    public RoomTimeline Timeline { get; }

    public abstract RoomViewModel Room { get; }

    /// <summary>Null for a room's main timeline.</summary>
    public abstract string? ThreadRootId { get; }

    public bool IsThread => ThreadRootId != null;

    /// <summary>The message that started the thread, shown above the replies.</summary>
    public virtual MessageViewModel? ThreadRoot => null;

    public bool IsThreadRootMissing => IsThread && ThreadRoot == null;

    public abstract string Title { get; }

    public virtual string? TitleColorUserId => null;

    public abstract string ComposerPlaceholder { get; }

    public RecentReactions RecentReactions => Chat.RecentReactions;

    /// <summary>The number on the badge.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge))]
    public partial int UnreadCount { get; protected set; }

    public bool HasBadge => UnreadCount > 0;

    /// <summary>Someone else wrote since the user read it. The name shows in bold.</summary>
    [ObservableProperty]
    public partial bool HasUnread { get; protected set; }

    /// <summary>An unread message mentions the user. The badge stands out.</summary>
    [ObservableProperty]
    public partial bool HasMention { get; protected set; }

    /// <summary>The user sees the newest message, as far as the timeline view can tell. Set by the view.</summary>
    [ObservableProperty]
    public partial bool IsAtNewest { get; set; } = true;

    partial void OnIsAtNewestChanged(bool value)
    {
        if (!value)
            return;
        NewBelowCount = 0;
        Chat.MarkSelectedRoomAsReadIfSeen();
    }

    /// <summary>
    /// The view opens the conversation with this message near the top instead of at the newest message, unless the
    /// reader scrolled meanwhile. The view clears it.
    /// </summary>
    [ObservableProperty]
    public partial MessageViewModel? OpenAt { get; set; }

    /// <summary>Messages from others that arrived while the user was scrolled up.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewBelow))]
    public partial int NewBelowCount { get; private set; }

    /// <summary>
    /// The view brings this message into view and the message lights up for a moment, also when the reader scrolled.
    /// For jumping to a message. The view clears it.
    /// </summary>
    [ObservableProperty]
    public partial MessageViewModel? ScrollTarget { get; set; }

    public bool HasNewBelow => NewBelowCount > 0;

    /// <summary>The lowest message the user sees while scrolled up. Set by the view.</summary>
    internal virtual void ReportSeen(MessageViewModel message)
    {
    }

    /// <summary>Text in the composer, kept while switching.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Draft { get; set; } = "";

    partial void OnDraftChanged(string oldValue, string newValue)
    {
        DraftMentions = MentionText.Track(oldValue, newValue, DraftMentions);
        if (Editing == null)
            _ = SetTypingAsync(!string.IsNullOrWhiteSpace(newValue));
    }

    internal void StopTyping() => _ = SetTypingAsync(false);

    private async Task SetTypingAsync(bool isTyping)
    {
        try
        {
            await Room.Model.SetTypingAsync(isTyping, Chat.Lifetime);
        }
        catch (Exception)
        {
            // The next keystroke tries again.
        }
    }

    /// <summary>The users named in the draft, kept in place as the draft changes.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<TextMention> DraftMentions { get; private set; } = [];

    /// <summary>Replaces what the user typed after an "@" with the user's name. Returns where the caret goes.</summary>
    public int InsertMention(ChatUser user, int replaceStart, int replaceLength)
    {
        var end = replaceStart + replaceLength;
        var space = end < Draft.Length && Draft[end] == ' ' ? "" : " ";
        Draft = Draft[..replaceStart] + user.DisplayName + space + Draft[end..];
        DraftMentions = [.. DraftMentions.Append(new TextMention(replaceStart, user.DisplayName.Length, user.UserId)).OrderBy(m => m.Start)];
        CloseMentionSuggestions();
        return replaceStart + user.DisplayName.Length + 1;
    }

    private const int MaxMentionSuggestions = 8;
    private MentionQuery? _mentionQuery;
    private int? _dismissedMentionStart;
    private Task<IReadOnlyList<ChatUser>>? _mentionCandidates;

    /// <summary>Members whose name matches what the user types after an "@".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMentionSuggestions))]
    public partial IReadOnlyList<ChatUser> MentionSuggestions { get; private set; } = [];

    public bool HasMentionSuggestions => MentionSuggestions.Count > 0;

    [ObservableProperty]
    public partial ChatUser? SelectedMentionSuggestion { get; set; }

    /// <summary>Looks for an "@" before the caret and offers the members that match. Called by the view as the caret moves.</summary>
    internal async Task UpdateMentionSuggestionsAsync(int caretIndex)
    {
        var query = MentionText.FindQuery(Draft, caretIndex, DraftMentions);
        _mentionQuery = query;
        if (query == null || query.Start == _dismissedMentionStart)
        {
            if (query == null)
            {
                _dismissedMentionStart = null;
                _mentionCandidates = null;
            }
            MentionSuggestions = [];
            return;
        }
        // Loaded once each time the user starts a mention, so members who joined meanwhile show up.
        var candidates = await (_mentionCandidates ??= LoadMentionCandidatesAsync());
        if (_mentionQuery != query)
            return;
        MentionSuggestions = MatchMentionCandidates(candidates, query.Text);
        SelectedMentionSuggestion = MentionSuggestions.FirstOrDefault();
    }

    /// <summary>Hides the suggestions until the user starts another mention.</summary>
    internal void CloseMentionSuggestions()
    {
        _dismissedMentionStart = _mentionQuery?.Start;
        MentionSuggestions = [];
    }

    internal void MoveMentionSelection(int step)
    {
        if (MentionSuggestions.Count == 0)
            return;
        var index = SelectedMentionSuggestion is { } selected ? MentionSuggestions.ToList().IndexOf(selected) : -1;
        SelectedMentionSuggestion = MentionSuggestions[(index + step + MentionSuggestions.Count) % MentionSuggestions.Count];
    }

    /// <summary>Puts the selected suggestion into the draft. Returns where the caret goes, or null without a suggestion.</summary>
    internal int? AcceptMentionSuggestion()
        => _mentionQuery is { } query && HasMentionSuggestions && SelectedMentionSuggestion is { } user
            ? InsertMention(user, query.Start, query.Length)
            : null;

    private async Task<IReadOnlyList<ChatUser>> LoadMentionCandidatesAsync()
    {
        try
        {
            var members = await Room.Model.GetMembersAsync(Chat.Lifetime);
            return members.Where(m => m.Membership == Membership.Join && m.User.UserId != Chat.Client.CurrentUser.UserId)
                .Select(member => ChatUser.FromMember(Room.Model, member)).ToList();
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (Exception ex)
        {
            Chat.ReportIssue($"Couldn't load the members of this room: {ex.Message}", Room);
            return [];
        }
    }

    /// <summary>Names that start with the query first, then names that contain it. Matches the user ID's name part too.</summary>
    private static IReadOnlyList<ChatUser> MatchMentionCandidates(IReadOnlyList<ChatUser> candidates, string query)
    {
        return candidates
            .Select(user => (User: user, Rank: Rank(user)))
            .Where(match => match.Rank >= 0)
            .OrderBy(match => match.Rank)
            .ThenBy(match => match.User.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Take(MaxMentionSuggestions)
            .Select(match => match.User)
            .ToList();

        int Rank(ChatUser user)
        {
            var colon = user.UserId.IndexOf(':');
            var localpart = colon > 1 ? user.UserId[1..colon] : user.UserId;
            if (user.DisplayName.StartsWith(query, StringComparison.CurrentCultureIgnoreCase)
                || localpart.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                return 0;
            if (user.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || localpart.Contains(query, StringComparison.OrdinalIgnoreCase))
                return 1;
            return -1;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReplying))]
    public partial MessageViewModel? ReplyingTo { get; set; }

    public bool IsReplying => ReplyingTo != null;

    /// <summary>The message whose text is in the composer. Sending saves the new text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing))]
    public partial MessageViewModel? Editing { get; private set; }

    public bool IsEditing => Editing != null;

    // The draft and reply the composer held before editing started; they come back afterwards.
    private (string Draft, IReadOnlyList<TextMention> Mentions, MessageViewModel? ReplyingTo) _beforeEditing = ("", [], null);

    [ObservableProperty]
    public partial bool HasMoreHistory { get; protected set; }

    [ObservableProperty]
    public partial string? HistoryError { get; protected set; }

    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task LoadOlderMessagesAsync(CancellationToken cancellationToken)
    {
        if (!HasMoreHistory)
            return;
        try
        {
            await LoadOlderAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HistoryError = ex.Message;
        }
    }

    protected virtual Task LoadOlderAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The loaded messages end before the newest one, after jumping to a message far back. Scrolling down loads newer
    /// ones until they reach the newest; live messages wait until then.
    /// </summary>
    [ObservableProperty]
    public partial bool HasNewerMessages { get; protected set; }

    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task LoadNewerMessagesAsync(CancellationToken cancellationToken)
    {
        if (!HasNewerMessages)
            return;
        try
        {
            await LoadNewerAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HistoryError = ex.Message;
        }
    }

    protected virtual Task LoadNewerAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Goes back to the newest message, loading it again when the loaded messages end before it.</summary>
    internal virtual void ShowNewest()
    {
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var message = MessageFormatter.Format(Draft, DraftMentions);
        if (message.Body.Length == 0)
            return;
        if (Editing is { } edited)
        {
            CancelEdit();
            await SaveEditAsync(edited, message);
            return;
        }
        Draft = "";
        // A sent message goes below the newest one, like in other chat apps.
        if (HasNewerMessages)
            ShowNewest();
        var replyTo = ReplyingTo?.EventId;
        ReplyingTo = null;
        var transactionId = NewTransactionId();
        var pending = CreateLocalMessageViewModel(DateTimeOffset.Now, MessageKind.Text, message.Body,
            message.Document, replyTo, transactionId);
        pending.IsPending = true;
        Timeline.Append(pending);
        OnMessageAdded(pending);
        await DeliverAsync(pending, () => Room.Model.SendMessageAsync(message.Body, message.Html,
            replyToId: replyTo, threadRootId: ThreadRootId, mentions: message.UserIds,
            transactionId: transactionId, cancellationToken: Chat.Lifetime), Chat.Lifetime);
    }

    private bool CanSend() => !string.IsNullOrWhiteSpace(Draft);

    /// <summary>Sends a file or image. It shows in the timeline right away, from the local file.</summary>
    internal async Task SendFileAsync(OutgoingFile file)
    {
        if (HasNewerMessages)
            ShowNewest();
        var replyTo = ReplyingTo?.EventId;
        ReplyingTo = null;
        var localUri = Chat.Media.AddLocalFile(file.OpenContent);
        // Like received ones: images without a caption have an empty body, files show their name.
        var transactionId = NewTransactionId();
        var pending = file.Image is { } image
            ? CreateLocalMessageViewModel(DateTimeOffset.Now, MessageKind.Image, "",
                new MessageDocument([new ImageBlock(new MediaReference(localUri, file.FileName, image.Width, image.Height))]),
                replyTo, transactionId)
            : CreateLocalMessageViewModel(DateTimeOffset.Now, MessageKind.File, file.FileName,
                new MessageDocument([new FileBlock(new MediaReference(localUri), file.FileName, file.Size)]),
                replyTo, transactionId);
        pending.IsPending = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Chat.Lifetime);
        var upload = new UploadProgressViewModel(file.Size, () =>
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        });
        pending.Upload = upload;
        Timeline.Append(pending);
        OnMessageAdded(pending);
        await DeliverAsync(pending, UploadAsync, cancellation.Token, localUri);

        async Task<string> UploadAsync()
        {
            await using var content = new ReadProgressStream(file.OpenContent(), new Progress<long>(upload.Report));
            if (file.Image is not { } picture)
                return await Room.Model.SendFileAsync(content, file.MimeType, file.FileName, replyToId: replyTo,
                    threadRootId: ThreadRootId, transactionId: transactionId, cancellationToken: cancellation.Token);
            var thumbnail = picture.Thumbnail is { } t ? new ThumbnailUpload(t.Content, t.MimeType, t.Width, t.Height) : null;
            return await Room.Model.SendImageAsync(content, file.MimeType, file.FileName, picture.Width, picture.Height, thumbnail,
                replyToId: replyTo, threadRootId: ThreadRootId, transactionId: transactionId, cancellationToken: cancellation.Token);
        }
    }

    private MessageEncryptionSource LocalEncryptionSource => Room.IsEncrypted ? MessageEncryptionSource.SenderDevice : MessageEncryptionSource.Unencrypted;

    private static string NewTransactionId() => Guid.NewGuid().ToString("N");

    internal virtual void ConfirmSent(MessageViewModel pending, string eventId) => Timeline.ConfirmSent(pending, eventId);

    internal virtual void RemovePending(MessageViewModel pending) => Timeline.Remove(pending);

    private async Task DeliverAsync(MessageViewModel pending, Func<Task<string>> send,
        CancellationToken cancellationToken = default, string? localUri = null)
    {
        try
        {
            var eventId = await send();
            ConfirmSent(pending, eventId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            pending.Upload = null;
            if (pending.IsSent)
                return;
            RemovePending(pending);
            Room.RefreshPreview();
            if (localUri != null)
                Chat.Media.RemoveLocalFile(localUri);
        }
        catch (Exception ex)
        {
            pending.Upload = null;
            // The sync's echo may have confirmed it already.
            if (pending.IsSent)
                return;
            pending.IsPending = false;
            pending.SendError = ex.Message;
        }
    }

    [RelayCommand]
    private void StartReply(MessageViewModel? message)
    {
        if (message is not { IsSent: true, IsDeleted: false })
            return;
        CancelEdit();
        ReplyingTo = message;
        Chat.RequestComposerFocus();
    }

    [RelayCommand]
    private void CancelReply() => ReplyingTo = null;

    [RelayCommand]
    private void StartEdit(MessageViewModel? message)
    {
        if (message is not { CanEdit: true })
            return;
        if (Editing == null)
            _beforeEditing = (Draft, DraftMentions, ReplyingTo);
        ReplyingTo = null;
        Editing = message;
        Draft = message.Body;
        DraftMentions = message.Content.SourceMentions;
        Chat.RequestComposerFocus();
    }

    /// <summary>Edits the user's newest message in this conversation, for the Up key in an empty composer.</summary>
    internal void EditLastMessage()
    {
        if (Timeline.Items.OfType<MessageViewModel>().LastOrDefault(m => m.IsOwn && m.IsSent && !m.IsDeleted) is { CanEdit: true } last)
            StartEdit(last);
    }

    [RelayCommand]
    private void CancelEdit()
    {
        if (Editing == null)
            return;
        Editing = null;
        (Draft, DraftMentions, ReplyingTo) = _beforeEditing;
        _beforeEditing = ("", [], null);
    }

    /// <summary>Shows the new text right away and puts the old one back when the server refuses it.</summary>
    private Task SaveEditAsync(MessageViewModel message, FormattedMessage edit)
    {
        if (!message.CanEdit || edit.Body == message.Body && edit.Document.SourceMentions.SequenceEqual(message.Content.SourceMentions))
            return Task.CompletedTask;

        var previous = message.Displayed;
        return ApplyOptimisticAsync(message,
            previous with { Body = edit.Body, Content = edit.Document, IsEdited = true },
            () => Room.Model.EditMessageAsync(message.EventId, previous.Kind, edit.Body, edit.Html, edit.UserIds,
                previous.Content.MentionedUserIds, Chat.Lifetime),
            "Couldn't edit the message");
    }

    /// <summary>Own messages, and those of others when the user may delete them.</summary>
    internal bool CanDelete(MessageViewModel message)
        => message.IsSent && !message.IsDeleted && !message.IsChangingContent && (message.IsOwn || Room.Permissions.DeleteOthersMessages);

    /// <summary>Sent messages, when the user may pin in the room. Deleted ones can still be unpinned.</summary>
    internal bool CanPin(MessageViewModel message)
        => Room.Permissions.PinMessages && message.IsSent && (!message.IsDeleted || Room.IsPinned(message.EventId));

    [RelayCommand]
    private void Delete(MessageViewModel? message)
    {
        if (message != null && CanDelete(message))
            Chat.AskToDelete(this, message);
    }

    /// <summary>Shows the message as deleted right away and brings it back when the server refuses.</summary>
    internal Task DeleteAsync(MessageViewModel message)
    {
        if (!CanDelete(message))
            return Task.CompletedTask;
        if (Editing == message)
            CancelEdit();
        if (ReplyingTo == message)
            ReplyingTo = null;
        return ApplyOptimisticAsync(message,
            message.Displayed with { Body = "", Content = MessageDocument.Empty, IsDeleted = true },
            () => Room.Model.RedactEventAsync(message.EventId, cancellationToken: Chat.Lifetime),
            "Couldn't delete the message");
    }

    private async Task ApplyOptimisticAsync(MessageViewModel message, DisplayedMessageContent updated, Func<Task> commit, string errorPrefix)
    {
        message.IsChangingContent = true;
        var original = message.Displayed;
        Room.ApplyMessageUpdate(message.EventId, message.ThreadRootId, updated, fromServer: false);
        var version = message.ContentVersion;
        try
        {
            await commit();
        }
        catch (Exception ex)
        {
            if (message.ContentVersion == version)
                Room.ApplyMessageUpdate(message.EventId, message.ThreadRootId, original with { EncryptionSource = message.EncryptionSource }, fromServer: false);
            if (ex is not OperationCanceledException || !Chat.Lifetime.IsCancellationRequested)
                Chat.ReportIssue($"{errorPrefix}: {ex.Message}", Room);
        }
        finally
        {
            message.IsChangingContent = false;
        }
    }

    [RelayCommand]
    private void OpenThread(MessageViewModel? message)
    {
        if (message is { IsSent: true, ThreadRootId: null })
            Chat.SelectedConversation = Room.GetOrCreateThread(message.EventId);
    }

    [RelayCommand]
    private void ShowRoom() => Chat.SelectedConversation = Room;

    [RelayCommand]
    private void JumpToReply(MessageViewModel? message)
    {
        if (message is { ReplyToEventId: { } targetId, CanJumpToReply: true })
            _ = JumpToMessageAsync(targetId);
    }

    internal virtual Task JumpToMessageAsync(string eventId) => Task.CompletedTask;

    private static readonly TimeSpan HighlightDuration = TimeSpan.FromSeconds(2);

    protected void ScrollTo(MessageViewModel message)
    {
        IsAtNewest = false;
        ScrollTarget = message;
        _ = HighlightAsync(message);
    }

    private static async Task HighlightAsync(MessageViewModel message)
    {
        message.IsHighlighted = true;
        await Task.Delay(HighlightDuration);
        message.IsHighlighted = false;
    }

    /// <summary>
    /// Adds a message from the live sync. Returns false for duplicates, including the echo of a message this client
    /// sent, which confirms it, also when it arrives before the send returned.
    /// </summary>
    internal bool AddLiveMessage(Message message)
    {
        if (message.TransactionId is { } transactionId && FindSent(transactionId) is { } sent)
        {
            ConfirmSent(sent, message.Id);
            ApplyEcho(sent, message);
            return false;
        }
        // Newer messages load as the reader scrolls down and bring this one along.
        var viewModel = CreateMessageViewModel(message);
        if (HasNewerMessages)
        {
            if (!message.IsOwn)
                NewBelowCount++;
            OnMessageAdded(viewModel);
            return true;
        }
        if (!Timeline.Append(viewModel))
            return false;
        if (!IsAtNewest && !viewModel.IsOwn && !viewModel.IsHiddenCompletely)
            NewBelowCount++;
        OnMessageAdded(viewModel);
        OnMessageShown(viewModel);
        return true;
    }

    private MessageViewModel? FindSent(string transactionId)
        => Timeline.Items.OfType<MessageViewModel>().FirstOrDefault(m => m.TransactionId == transactionId);

    private void ApplyEcho(MessageViewModel sent, Message echo)
    {
        if (sent.HasServerContent)
            return;
        if (!sent.Displayed.IsDeleted && FindMedia(sent.Displayed.Content) is { } local)
        {
            var serverContent = DisplayedMessageContent.From(echo);
            if (FindMedia(serverContent.Content) is { } server && Chat.Media.HandOverLocalFile(local.MxcUri, server.CacheKey))
            {
                Room.ApplyMessageUpdate(echo.Id, echo.ThreadRoot?.Id, serverContent, fromServer: true);
                return;
            }
        }
        if (sent.ApplyEncryptionSource(echo.EncryptionSource))
            Timeline.RegroupAround(sent);
    }

    private static MediaReference? FindMedia(MessageDocument content)
        => content.Blocks.Select(block => block switch
        {
            ImageBlock image => image.Image,
            VideoBlock video => video.Media,
            FileBlock file => file.Media,
            _ => null,
        }).FirstOrDefault(media => media != null);

    /// <summary>Called for each message added to the timeline, sent or received.</summary>
    protected virtual void OnMessageAdded(MessageViewModel message)
    {
    }

    /// <summary>Called for each received message once it is in the timeline.</summary>
    protected virtual void OnMessageShown(MessageViewModel message)
    {
    }

    internal MessageViewModel CreateMessageViewModel(Message message)
        => new(message, Chat.CurrentUser.UserId, ToggleReactionAsync, Chat.MessageFilters,
            ChatUserEncryption.From(message.Sender.User));

    internal MessageViewModel CreateLocalMessageViewModel(DateTimeOffset timestamp, MessageKind kind, string body,
        MessageDocument content, string? replyToEventId = null, string? transactionId = null)
        => new(Chat.CurrentUser, timestamp, new DisplayedMessageContent(kind, body, content, LocalEncryptionSource),
            ThreadRootId, replyToEventId, transactionId, ToggleReactionAsync, ChatUserEncryption.From(Chat.Client.CurrentUser));

    [RelayCommand]
    private void ReviewSenderEncryption(MessageViewModel? message)
    {
        if (message?.SenderEncryption?.Notice is { } notice)
            Chat.AskToReviewEncryptionNotice(message.Sender, notice);
    }

    private async Task ToggleReactionAsync(MessageViewModel message, string key)
    {
        try
        {
            if (message.HasReacted(key))
            {
                var original = await Room.Model.GetMessageAsync(message.EventId, Chat.Lifetime)
                    ?? throw new InvalidOperationException("The server doesn't have this message anymore.");
                await original.RemoveReactionAsync(key, Chat.Lifetime);
                Room.Timeline.Messages.RemoveReaction(message.EventId, key, Chat.CurrentUser);
                return;
            }
            if (!Room.Permissions.SendReactions)
                return;
            Chat.RecentReactions.Use(key);
            await Room.Model.SendReactionAsync(message.EventId, key, Chat.Lifetime);
            Room.Timeline.Messages.AddReaction(message.EventId, key, Chat.CurrentUser);
        }
        catch (OperationCanceledException) when (Chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Chat.ReportIssue(ex.Message, Room);
        }
    }

    internal static string FormatActivity(DateTimeOffset timestamp, DateTimeOffset now)
    {
        if (timestamp == default)
            return "";
        var local = timestamp.ToLocalTime();
        var localNow = now.ToLocalTime();
        if (local.Date == localNow.Date)
            return local.ToString("t");
        if (local.Date > localNow.Date.AddDays(-7))
            return local.ToString("ddd");
        return local.ToString("d");
    }
}
