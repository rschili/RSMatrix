using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public abstract class TimelineItemViewModel : ObservableObject;

public sealed class DaySeparatorViewModel(DateOnly date, DateOnly today) : TimelineItemViewModel
{
    public DateOnly Date { get; } = date;

    public string Text { get; } = FormatDay(date, today);

    internal static string FormatDay(DateOnly date, DateOnly today)
    {
        if (date == today)
            return "Today";
        if (date == today.AddDays(-1))
            return "Yesterday";
        var culture = CultureInfo.CurrentCulture;
        return date.Year == today.Year
            ? $"{date.ToString("dddd", culture)}, {date.ToString(culture.DateTimeFormat.MonthDayPattern, culture)}"
            : date.ToString("D", culture);
    }
}

/// <summary>The red "New" line above the first message the user hadn't read when they came to the room.</summary>
public sealed class UnreadLineViewModel : TimelineItemViewModel;

/// <summary>Displayed content of a message, used to apply edits, deletions and rollbacks without a synthetic SDK message.</summary>
internal sealed record DisplayedMessageContent(MessageKind Kind, string Body, MessageDocument Content,
    MessageEncryptionSource EncryptionSource, bool IsEdited = false, bool IsDeleted = false, bool MentionsMe = false)
{
    public static DisplayedMessageContent From(Message message, string currentUserId)
        => new(MessageDocument.DisplayKind(message), MessageDocument.DisplayBody(message), MessageDocument.From(message),
            message.EncryptionSource, message.EditedAt != null, message.IsDeleted,
            message.Mentions.Any(user => user.User.UserId.Full == currentUserId));
}

public sealed partial class MessageViewModel : TimelineItemViewModel
{
    private const int MaxReaderAvatars = 3;
    private const int MaxListedNames = 10;
    private readonly Func<MessageViewModel, string, Task>? _toggleReaction;
    private readonly RoomUser? _senderMember;

    /// <param name="toggleReaction">Adds or takes back the current user's reaction with the given key.</param>
    public MessageViewModel(Message message, string currentUserId, Func<MessageViewModel, string, Task>? toggleReaction = null,
        MessageFilterSettings? filters = null, ChatUserEncryption? senderEncryption = null)
        : this(ChatUser.FromMember(message.Room, message.Sender), message.Timestamp, DisplayedMessageContent.From(message, currentUserId),
            message.ThreadRoot?.Id, message.ReplyTo?.Id, message.TransactionId, toggleReaction, senderEncryption,
            message.Id, message.IsOwn, fromServer: true, filters)
    {
        _senderMember = message.Sender;
        SetReactions(message.Reactions, currentUserId);
    }

    internal MessageViewModel(ChatUser sender, DateTimeOffset timestamp, DisplayedMessageContent content,
        string? threadRootId = null, string? replyToEventId = null, string? transactionId = null,
        Func<MessageViewModel, string, Task>? toggleReaction = null, ChatUserEncryption? senderEncryption = null,
        string eventId = "", bool isOwn = true, bool fromServer = false, MessageFilterSettings? filters = null)
    {
        _toggleReaction = toggleReaction;
        EventId = eventId;
        Sender = sender;
        SenderEncryption = senderEncryption;
        Timestamp = timestamp;
        IsOwn = isOwn;
        ApplyContent(content, fromServer);
        if (filters != null)
            ApplyFilter(filters);
        ThreadRootId = threadRootId;
        ReplyToEventId = replyToEventId;
        TransactionId = transactionId;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSenderEncryptionWarning),
        nameof(IsSenderSevereEncryptionWarning), nameof(SenderEncryptionWarningToolTip))]
    public partial ChatUserEncryption? SenderEncryption { get; set; }

    public bool ShowSenderEncryptionWarning => EncryptionSource != MessageEncryptionSource.Unencrypted && SenderEncryption?.Notice != null;

    public bool IsSenderSevereEncryptionWarning => SenderEncryption?.Notice?.Kind == UserEncryptionNoticeKind.VerifiedIdentityChanged;

    public string? SenderEncryptionWarningToolTip => SenderEncryption?.Notice?.Message;

    /// <summary>Empty while a sent message waits for the server.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSent), nameof(IsSentInPlaintext), nameof(ShowBackupInfo))]
    [NotifyCanExecuteChangedFor(nameof(ToggleReactionCommand))]
    public partial string EventId { get; set; }

    [ObservableProperty]
    public partial ChatUser Sender { get; private set; }

    internal void RefreshSender(Room room)
    {
        if (_senderMember == null)
            return;
        var sender = ChatUser.FromMember(room, _senderMember);
        if (sender == Sender)
            return;
        Sender = sender;
        if (IsEmote && !IsDeleted)
            Content = EmoteContent();
    }

    public DateTimeOffset Timestamp { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotice), nameof(IsEmote))]
    public partial MessageKind Kind { get; private set; }

    /// <summary>Plain text for copying and previews.</summary>
    [ObservableProperty]
    public partial string Body { get; private set; } = "";

    [ObservableProperty]
    public partial MessageDocument Content { get; private set; } = MessageDocument.Empty;

    [ObservableProperty]
    public partial bool IsEdited { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSentInPlaintext), nameof(ShowBackupInfo))]
    [NotifyCanExecuteChangedFor(nameof(ToggleReactionCommand))]
    public partial bool IsDeleted { get; private set; }

    public MessageEncryptionSource EncryptionSource => Displayed.EncryptionSource;

    public bool IsSentInPlaintext => IsSent && !IsDeleted && EncryptionSource == MessageEncryptionSource.Unencrypted;

    public bool ShowBackupInfo => IsSent && !IsDeleted && EncryptionSource == MessageEncryptionSource.KeyBackup;

    public string? ThreadRootId { get; }

    public string? ReplyToEventId { get; }

    public bool IsOwn { get; }

    public bool IsSent => EventId.Length > 0;

    internal bool IsChangingContent { get; set; }

    /// <summary>Only the sender can edit a sent text message. Attachment captions cannot be edited.</summary>
    public bool CanEdit => IsOwn && IsSent && !IsDeleted && !IsChangingContent && Kind is MessageKind.Text or MessageKind.Notice or MessageKind.Emote or MessageKind.Unknown;

    /// <summary>The content as last shown, for optimistic edits, deletions and rollbacks.</summary>
    internal DisplayedMessageContent Displayed { get; private set; } = null!;

    /// <summary>Bumped on every content change so a failed optimistic edit won't overwrite a newer update.</summary>
    internal int ContentVersion { get; private set; }

    // A direct update or another reload supersedes an in-flight request for the same part of this row.
    internal int ContentRequest { get; set; }
    internal int ReactionRequest { get; set; }

    /// <summary>True once content from the server (initial delivery, edit, deletion or media echo) has been applied.</summary>
    internal bool HasServerContent { get; private set; }

    public bool IsNotice => Kind is MessageKind.Notice or MessageKind.ServerNotice;

    public bool IsEmote => Kind == MessageKind.Emote;

    public bool IsReply => ReplyToEventId != null;

    public DateOnly LocalDate => DateOnly.FromDateTime(Timestamp.LocalDateTime);

    public string TimeText => Timestamp.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    /// <summary>A time about as wide as any <see cref="TimeText"/>, to size a column of times.</summary>
    public static string WidestTimeText { get; } = new DateTime(2000, 1, 1, 10, 08, 0).ToString("t", CultureInfo.CurrentCulture);

    public string FullTimeText => Timestamp.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);

    internal static (string Short, string Full) FormatCardTime(DateTimeOffset timestamp, DateOnly today)
    {
        var local = timestamp.ToLocalTime();
        var date = DateOnly.FromDateTime(local.DateTime);
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        var shortTime = date == today ? time : $"{date.ToString("d", CultureInfo.CurrentCulture)} {time}";
        return (shortTime, local.ToString("f", CultureInfo.CurrentCulture));
    }

    public string PreviewText => FormatPreview(Displayed, IsCollapsedByFilter || IsHiddenCompletely);

    internal static string FormatPreview(DisplayedMessageContent message, bool filtered)
        => message.IsDeleted ? DeletedText : filtered ? FilteredPreviewText : message.Kind switch
        {
            MessageKind.Image => "Image",
            MessageKind.Video => "Video",
            MessageKind.Sticker => string.IsNullOrWhiteSpace(message.Body) ? "Sticker" : message.Body,
            _ => message.Content.ToPreview() is { Length: > 0 } preview ? preview : PlainTextParser.ToPreview(message.Body),
        };

    private const string DeletedText = "Message deleted";
    private const string FilteredPreviewText = "Message hidden by filter";

    /// <summary>True when a filter collapses this message behind a placeholder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCollapsedByFilter), nameof(IsRevealedByFilter), nameof(ShowContent), nameof(PreviewText))]
    [NotifyCanExecuteChangedFor(nameof(ToggleReactionCommand))]
    [NotifyPropertyChangedFor(nameof(IsDirectedAtMe))]
    public partial bool IsFiltered { get; private set; }

    /// <summary>True after the user clicked Show on a collapsed filtered message.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCollapsedByFilter), nameof(IsRevealedByFilter), nameof(ShowContent), nameof(PreviewText))]
    [NotifyCanExecuteChangedFor(nameof(ToggleReactionCommand))]
    [NotifyPropertyChangedFor(nameof(IsDirectedAtMe))]
    public partial bool IsRevealed { get; private set; }

    /// <summary>True when a filter hides this message completely from the timeline.</summary>
    public bool IsHiddenCompletely { get; private set; }

    public bool IsCollapsedByFilter => IsFiltered && !IsRevealed;

    public bool IsRevealedByFilter => IsFiltered && IsRevealed;

    public bool ShowContent => !IsCollapsedByFilter;

    [RelayCommand]
    private void ToggleReveal()
    {
        if (IsFiltered)
            IsRevealed = !IsRevealed;
    }

    /// <summary>Re-evaluates the message against the active filters. Returns true when its timeline visibility changed.</summary>
    internal bool ApplyFilter(MessageFilterSettings filters)
    {
        var matched = !IsOwn && !IsDeleted && filters.Matches(Body, Sender.UserId);
        var collapsed = matched && filters.Mode == MessageFilterMode.Collapse;
        var hidden = matched && filters.Mode == MessageFilterMode.Hide;
        var visibilityChanged = hidden != IsHiddenCompletely;
        IsHiddenCompletely = hidden;
        IsFiltered = collapsed;
        if (!collapsed)
            IsRevealed = false;
        if (visibilityChanged)
            OnPropertyChanged(nameof(PreviewText));
        return visibilityChanged;
    }

    /// <summary>First message of a run from the same sender. Only these show the sender's name and avatar.</summary>
    [ObservableProperty]
    public partial bool IsGroupStart { get; set; } = true;

    /// <summary>The ID this client sent the message with, to recognize its echo from the session.</summary>
    public string? TransactionId { get; }

    /// <summary>A message of this client the server hasn't confirmed yet. It shows faded.</summary>
    [ObservableProperty]
    public partial bool IsPending { get; set; }

    /// <summary>Set while a file or image is uploading, with progress and a cancel action.</summary>
    [ObservableProperty]
    public partial UploadProgressViewModel? Upload { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHighlighted))]
    internal partial bool IsSelectedSearchResult { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHighlighted))]
    internal partial bool IsJumpHighlighted { get; set; }

    public bool IsHighlighted => IsSelectedSearchResult || IsJumpHighlighted;

    public bool IsDirectedAtMe => !IsOwn && !IsDeleted && ShowContent && (Displayed.MentionsMe || ReplyTo?.IsOwn == true);

    /// <summary>Why the server didn't take a message of this client. It stays in the timeline as "Not sent".</summary>
    [ObservableProperty]
    public partial string? SendError { get; set; }

    /// <summary>The message this one replies to, once it is loaded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReplyToName), nameof(ReplyToPreview), nameof(CanJumpToReply), nameof(IsDirectedAtMe))]
    public partial MessageViewModel? ReplyTo { get; internal set; }

    public string ReplyToName => ReplyTo?.Sender.DisplayName ?? "";

    public string ReplyToPreview => ReplyTo?.PreviewText ?? "Original message isn't loaded";

    public bool CanJumpToReply => ReplyTo is { IsHiddenCompletely: false };

    /// <summary>The thread started at this message, if any.</summary>
    [ObservableProperty]
    public partial ThreadViewModel? Thread { get; internal set; }

    /// <summary>In the order they were first used.</summary>
    public ObservableCollection<ReactionViewModel> Reactions { get; } = [];

    /// <summary>Other users whose read receipt is at this message.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReaders), nameof(ReaderAvatars), nameof(ReaderOverflowText), nameof(ReadersToolTip))]
    public partial IReadOnlyList<ChatUser> ReadBy { get; private set; } = [];

    public bool HasReaders => ReadBy.Count > 0;

    public IReadOnlyList<ChatUser> ReaderAvatars => ReadBy.Take(MaxReaderAvatars).ToList();

    public string? ReaderOverflowText => ReadBy.Count > MaxReaderAvatars ? $"+{ReadBy.Count - MaxReaderAvatars}" : null;

    public string? ReadersToolTip => ReadBy.Count switch
    {
        0 => null,
        1 => $"Seen by {ReadBy[0].DisplayName}",
        _ => $"Seen by {ReadBy.Count} people\n{JoinNames(ReadBy)}",
    };

    public bool HasReacted(string key) => Reactions.Any(r => r.Key == key && r.IncludesMe);

    [RelayCommand(CanExecute = nameof(CanToggleReaction))]
    private Task ToggleReactionAsync(string? key)
        => key == null || _toggleReaction == null ? Task.CompletedTask : _toggleReaction(this, key);

    private bool CanToggleReaction() => _toggleReaction != null && IsSent && !IsDeleted && !IsCollapsedByFilter;

    /// <summary>Shows the message's text after an edit or deletion.</summary>
    internal void ApplyContent(DisplayedMessageContent content, bool fromServer = true)
    {
        var previousSource = Displayed?.EncryptionSource;
        Displayed = content;
        ContentRequest++;
        ContentVersion++;
        if (fromServer)
            HasServerContent = true;
        if (previousSource != null && previousSource != content.EncryptionSource)
        {
            OnPropertyChanged(nameof(IsSentInPlaintext));
            OnPropertyChanged(nameof(ShowBackupInfo));
            OnPropertyChanged(nameof(ShowSenderEncryptionWarning));
        }
        Kind = content.Kind;
        Body = content.Body;
        IsEdited = content.IsEdited && !content.IsDeleted;
        IsDeleted = content.IsDeleted;
        Content = content.IsDeleted ? new MessageDocument([new ParagraphBlock([new TextInline(DeletedText, InlineStyle.Italic)])])
            : IsEmote ? EmoteContent()
            : content.Content;
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(IsDirectedAtMe));
    }

    private MessageDocument EmoteContent() => Displayed.Content.WithPrefix(new TextInline($"* {Sender.DisplayName} ", InlineStyle.Italic));

    /// <summary>Updates the encryption indicator when a local message's echo arrives, without touching edited text.</summary>
    internal bool ApplyEncryptionSource(MessageEncryptionSource source)
    {
        if (Displayed.EncryptionSource == source)
            return false;
        Displayed = Displayed with { EncryptionSource = source };
        OnPropertyChanged(nameof(IsSentInPlaintext));
        OnPropertyChanged(nameof(ShowBackupInfo));
        OnPropertyChanged(nameof(ShowSenderEncryptionWarning));
        return true;
    }

    /// <summary>The message this one replies to changed its text or visibility.</summary>
    internal void RefreshReplyPreview()
    {
        OnPropertyChanged(nameof(ReplyToName));
        OnPropertyChanged(nameof(ReplyToPreview));
        OnPropertyChanged(nameof(CanJumpToReply));
    }

    internal void AddReaction(string key, ChatUser sender, string currentUserId)
    {
        var index = IndexOfReaction(key);
        if (index < 0)
        {
            Reactions.Add(new ReactionViewModel(key, [sender], currentUserId));
            return;
        }
        var existing = Reactions[index];
        if (existing.Senders.Any(s => s.UserId == sender.UserId))
            return;
        Reactions[index] = new ReactionViewModel(key, [.. existing.Senders, sender], currentUserId);
    }

    internal void RemoveReaction(string key, string senderId, string currentUserId)
    {
        var index = IndexOfReaction(key);
        if (index < 0)
            return;
        var senders = Reactions[index].Senders.Where(s => s.UserId != senderId).ToList();
        if (senders.Count == 0)
            Reactions.RemoveAt(index);
        else
            Reactions[index] = new ReactionViewModel(key, senders, currentUserId);
    }

    internal void SetReactions(IReadOnlyList<Reaction> reactions, string currentUserId)
    {
        ReactionRequest++;
        Reactions.Clear();
        foreach (var reaction in reactions)
            Reactions.Add(new ReactionViewModel(reaction.Key, reaction.Users.Select(ChatUser.From).ToList(), currentUserId));
    }

    internal void AddReader(ChatUser user) => ReadBy = [.. ReadBy.Where(u => u.UserId != user.UserId), user];

    internal void UpdateReader(ChatUser user) => ReadBy = ReadBy.Select(u => u.UserId == user.UserId ? user : u).ToList();

    internal void RemoveReader(string userId) => ReadBy = ReadBy.Where(u => u.UserId != userId).ToList();

    /// <summary>"Bob, Carol and Dave". Beyond <see cref="MaxListedNames"/> people, the first names and "and 5 others".</summary>
    internal static string JoinNames(IReadOnlyList<ChatUser> users)
    {
        if (users.Count == 1)
            return users[0].DisplayName;
        var isShortened = users.Count > MaxListedNames;
        var listedCount = isShortened ? MaxListedNames - 1 : users.Count - 1;
        var last = isShortened ? $"{users.Count - listedCount} others" : users[^1].DisplayName;
        return $"{string.Join(", ", users.Take(listedCount).Select(u => u.DisplayName))} and {last}";
    }

    private int IndexOfReaction(string key)
    {
        for (var i = 0; i < Reactions.Count; i++)
        {
            if (Reactions[i].Key == key)
                return i;
        }
        return -1;
    }
}

/// <summary>Progress and cancellation for a file or image that is being uploaded.</summary>
public sealed partial class UploadProgressViewModel : ObservableObject
{
    private readonly Action _cancel;

    public UploadProgressViewModel(long totalBytes, Action cancel)
    {
        TotalBytes = totalBytes;
        _cancel = cancel;
    }

    public long TotalBytes { get; }

    public bool IsIndeterminate => TotalBytes <= 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial long UploadedBytes { get; private set; }

    public string StatusText => TotalBytes > 0
        ? $"Uploading {Controls.FileRowView.FormatSize(Math.Min(UploadedBytes, TotalBytes))} of {Controls.FileRowView.FormatSize(TotalBytes)}"
        : "Uploading…";

    internal void Report(long bytes) => UploadedBytes = TotalBytes > 0 ? Math.Min(bytes, TotalBytes) : bytes;

    [RelayCommand]
    private void Cancel() => _cancel();
}

/// <summary>All users who reacted to a message with the same key.</summary>
public sealed class ReactionViewModel(string key, IReadOnlyList<ChatUser> senders, string currentUserId)
{
    public string Key { get; } = key;

    public bool IsEmoji { get; } = EmojiPresentation.IsSingleEmoji(key);

    public IReadOnlyList<ChatUser> Senders { get; } = senders;

    public int Count => Senders.Count;

    public bool IncludesMe { get; } = senders.Any(s => s.UserId == currentUserId);

    public string SenderNames => MessageViewModel.JoinNames(Senders);
}

/// <summary>Reactions offered in the picker. Matrix allows any text as a key.</summary>
public static class ReactionChoices
{
    internal static string? CustomKey(string? input)
    {
        var key = input?.Trim();
        if (string.IsNullOrEmpty(key) || key.AsSpan().ContainsAny("\r\n\v\f\u0085\u2028\u2029"))
            return null;
        return new StringInfo(key).LengthInTextElements <= 16 ? key : null;
    }

    public static IReadOnlyList<string> All { get; } =
    [
        "👍", "👎", "❤️", "😂", "😮", "😢", "😡", "🎉",
        "🙏", "👀", "🔥", "✅", "❌", "💯", "🚀", "🤔",
        "😅", "😍", "🥳", "👏", "🍪", "☕", "🍕", "🐛",
    ];
}

/// <summary>The reactions offered when hovering a message: the last three used, starting with common ones.</summary>
public sealed class RecentReactions
{
    public ObservableCollection<string> Keys { get; } = ["👍", "❤️", "😂"];

    public void Use(string key)
    {
        if (!EmojiPresentation.IsSingleEmoji(key))
            return;
        var index = Keys.IndexOf(key);
        if (index > 0)
        {
            Keys.Move(index, 0);
        }
        else if (index < 0)
        {
            Keys.Insert(0, key);
            Keys.RemoveAt(Keys.Count - 1);
        }
    }
}

/// <summary>
/// The messages of one room by event ID, from its main timeline and its threads. Reactions, read receipts
/// and reply targets are attached to their message here. Receipts and replies wait for their message when it
/// isn't loaded yet. Reactions don't need to: a message from history brings its own.
/// </summary>
public sealed class RoomMessages(string currentUserId)
{
    private readonly Dictionary<string, MessageViewModel> _messagesByEventId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MessageViewModel>> _waitingRepliesByEventId = new(StringComparer.Ordinal);
    private readonly Dictionary<(string UserId, string ThreadKey), (string EventId, ChatUser User)> _receiptsByUserAndThread = new();
    // Messages loaded on their own for reply previews and thread roots. They aren't in any timeline.
    private readonly Dictionary<string, MessageViewModel> _loadedTargetsByEventId = new(StringComparer.Ordinal);

    /// <summary>A reply points at a message that isn't loaded. Raised once per message.</summary>
    public event Action<string>? ReplyTargetMissing;

    public bool Contains(string eventId) => _messagesByEventId.ContainsKey(eventId);

    public MessageViewModel? Find(string eventId) => _messagesByEventId.GetValueOrDefault(eventId);

    internal MessageViewModel? FindLoadedTarget(string eventId) => _loadedTargetsByEventId.GetValueOrDefault(eventId);

    /// <summary>Shows an edit or deletion on the message and on replies to it. Returns true if timeline visibility changed.</summary>
    public bool ApplyUpdate(Message message, MessageFilterSettings? filters = null)
        => ApplyUpdate(message.Id, DisplayedMessageContent.From(message, currentUserId), filters, fromServer: true);

    internal bool ApplyUpdate(string eventId, DisplayedMessageContent content, MessageFilterSettings? filters = null, bool fromServer = true)
    {
        var updated = false;
        var visibilityChanged = false;
        if (_messagesByEventId.TryGetValue(eventId, out var shown))
        {
            shown.ApplyContent(content, fromServer);
            if (filters != null && shown.ApplyFilter(filters))
                visibilityChanged = true;
            updated = true;
        }
        if (_loadedTargetsByEventId.TryGetValue(eventId, out var loaded))
        {
            loaded.ApplyContent(content, fromServer);
            if (filters != null)
                loaded.ApplyFilter(filters);
            updated = true;
        }
        if (!updated)
            return false;
        foreach (var reply in _messagesByEventId.Values.Where(m => m.ReplyToEventId == eventId))
            reply.RefreshReplyPreview();
        return visibilityChanged;
    }

    internal void RefreshSenders(Room room)
    {
        foreach (var message in _messagesByEventId.Values)
            message.RefreshSender(room);
        foreach (var target in _loadedTargetsByEventId.Values)
            target.RefreshSender(room);
        foreach (var message in _messagesByEventId.Values)
            if (message.ReplyTo != null)
                message.RefreshReplyPreview();
    }

    /// <summary>Updates sender encryption badges on every loaded message from the user.</summary>
    internal void ApplyUserEncryption(string userId, ChatUserEncryption encryption)
    {
        foreach (var message in _messagesByEventId.Values)
        {
            if (message.Sender.UserId == userId)
                message.SenderEncryption = encryption;
        }
        foreach (var message in _loadedTargetsByEventId.Values)
        {
            if (message.Sender.UserId == userId)
                message.SenderEncryption = encryption;
        }
    }

    /// <summary>Updates filter state on reply targets loaded outside the timeline and refreshes replies pointing to them.</summary>
    internal void ReapplyFiltersToLoadedTargets(MessageFilterSettings filters)
    {
        if (_loadedTargetsByEventId.Count == 0)
            return;
        foreach (var target in _loadedTargetsByEventId.Values)
            target.ApplyFilter(filters);
        foreach (var reply in _messagesByEventId.Values.Where(m => m.ReplyToEventId != null && _loadedTargetsByEventId.ContainsKey(m.ReplyToEventId)))
            reply.RefreshReplyPreview();
    }

    /// <summary>Shows a message loaded on its own in the previews of the replies waiting for it.</summary>
    internal void AddLoadedReplyTarget(MessageViewModel target)
    {
        _loadedTargetsByEventId[target.EventId] = target;
        // The replies keep waiting, so the message from the timeline replaces this one once history reaches it.
        if (_waitingRepliesByEventId.TryGetValue(target.EventId, out var replies))
        {
            foreach (var reply in replies)
                reply.ReplyTo = target;
        }
    }

    public void AddReaction(string targetEventId, string key, ChatUser sender)
    {
        if (_messagesByEventId.TryGetValue(targetEventId, out var message))
            message.AddReaction(key, sender, currentUserId);
    }

    public void RemoveReaction(string targetEventId, string key, ChatUser sender)
    {
        if (_messagesByEventId.TryGetValue(targetEventId, out var message))
            message.RemoveReaction(key, sender.UserId, currentUserId);
    }

    /// <summary>Moves the user's avatar to the message they read last in the main timeline or a thread. The current user's receipts are not shown.</summary>
    public void ApplyReceipt(ReadReceipt receipt, string? threadRootId = null)
    {
        var eventId = receipt.MessageId;
        var userId = receipt.User.User.UserId.Full;
        if (userId == currentUserId)
            return;
        var key = (userId, threadRootId ?? "");
        if (_receiptsByUserAndThread.TryGetValue(key, out var previous))
        {
            if (previous.EventId == eventId)
                return;
            if (_messagesByEventId.TryGetValue(previous.EventId, out var previousMessage))
                previousMessage.RemoveReader(userId);
        }
        var user = ChatUser.From(receipt.User);
        _receiptsByUserAndThread[key] = (eventId, user);
        if (_messagesByEventId.TryGetValue(eventId, out var message))
            message.AddReader(user);
    }

    /// <summary>Links a reply to its target, now or once the target is added.</summary>
    internal void ResolveReply(MessageViewModel message)
    {
        if (message.ReplyToEventId is not { } targetId || message.ReplyTo != null)
            return;
        if (_messagesByEventId.TryGetValue(targetId, out var target))
        {
            message.ReplyTo = target;
            return;
        }
        if (_loadedTargetsByEventId.TryGetValue(targetId, out var loaded))
            message.ReplyTo = loaded;
        if (!_waitingRepliesByEventId.TryGetValue(targetId, out var waiting))
        {
            _waitingRepliesByEventId[targetId] = [message];
            if (loaded == null)
                ReplyTargetMissing?.Invoke(targetId);
        }
        else
        {
            waiting.Add(message);
        }
    }

    /// <summary>Returns false when a message with the same event ID is already there.</summary>
    internal bool TryAdd(MessageViewModel message)
    {
        if (!_messagesByEventId.TryAdd(message.EventId, message))
            return false;
        if (_waitingRepliesByEventId.Remove(message.EventId, out var replies))
        {
            foreach (var reply in replies)
                reply.ReplyTo = message;
        }
        // A receipt can come before we know the reader's name and picture. Their messages bring the current ones.
        foreach (var (key, senderReceipt) in _receiptsByUserAndThread.ToList())
        {
            if (key.UserId == message.Sender.UserId && senderReceipt.User != message.Sender)
            {
                _receiptsByUserAndThread[key] = (senderReceipt.EventId, message.Sender);
                if (_messagesByEventId.TryGetValue(senderReceipt.EventId, out var readMessage))
                    readMessage.UpdateReader(message.Sender);
            }
        }
        var threadKey = message.ThreadRootId ?? "";
        foreach (var (key, (eventId, user)) in _receiptsByUserAndThread)
        {
            if (key.ThreadKey == threadKey && eventId == message.EventId)
                message.AddReader(user);
        }
        return true;
    }
    /// <summary>Forgets one message, so it can be added again later.</summary>
    internal void Remove(MessageViewModel message)
    {
        if (_messagesByEventId.GetValueOrDefault(message.EventId) == message)
            _messagesByEventId.Remove(message.EventId);
    }

    /// <summary>Forgets the messages of all timelines. Receipts stay and attach again when their message comes back.</summary>
    internal void Clear()
    {
        _messagesByEventId.Clear();
        _waitingRepliesByEventId.Clear();
    }
}

/// <summary>
/// The messages of a room or thread in display order, with day separators and sender grouping.
/// Live messages are appended, history is prepended, and duplicates by event ID are dropped.
/// </summary>
public sealed class RoomTimeline(RoomMessages messages, Func<DateOnly> getToday)
{
    private static readonly TimeSpan GroupingWindow = TimeSpan.FromMinutes(5);
    private readonly List<MessageViewModel> _allMessages = [];

    public RoomMessages Messages { get; } = messages;

    public ObservableCollection<TimelineItemViewModel> Items { get; } = [];

    public int MessageCount => _allMessages.Count;

    public MessageViewModel? LastMessage => Items.Count > 0 ? Items[^1] as MessageViewModel : null;

    private readonly UnreadLineViewModel _unreadLine = new();

    /// <summary>The "New" line goes above this message, now or once it's loaded. Null removes the line.</summary>
    public string? FirstUnreadEventId
    {
        get;
        set
        {
            if (value == field)
                return;
            field = value;
            Items.Remove(_unreadLine);
            PlaceUnreadLine();
        }
    }

    /// <summary>Adds a message from the live sync. Returns false when it was already there.</summary>
    public bool Append(MessageViewModel message)
    {
        if (!Register(message))
            return false;

        _allMessages.Add(message);
        if (!message.IsHiddenCompletely)
        {
            var previous = FindMessage(Items.Count - 1, -1);
            if (previous == null || previous.LocalDate != message.LocalDate)
                Items.Add(new DaySeparatorViewModel(message.LocalDate, getToday()));
            message.IsGroupStart = StartsGroup(previous, message);
            Items.Add(message);
            PlaceUnreadLine();
        }
        return true;
    }

    /// <summary>Adds older messages, oldest first, above the existing ones. Returns how many were new.</summary>
    public int Prepend(IReadOnlyList<MessageViewModel> olderMessages)
    {
        var registered = new List<MessageViewModel>();
        var prefix = new List<TimelineItemViewModel>();
        MessageViewModel? previous = null;
        foreach (var message in olderMessages)
        {
            if (!Register(message))
                continue;
            registered.Add(message);
            if (message.IsHiddenCompletely)
                continue;
            if (previous == null || previous.LocalDate != message.LocalDate)
                prefix.Add(new DaySeparatorViewModel(message.LocalDate, getToday()));
            message.IsGroupStart = StartsGroup(previous, message);
            prefix.Add(message);
            previous = message;
        }
        if (registered.Count == 0)
            return 0;

        _allMessages.InsertRange(0, registered);
        if (prefix.Count > 0)
        {
            // The existing first day separator is redundant when the older messages end on the same day.
            if (Items.Count > 0 && Items[0] is DaySeparatorViewModel separator && separator.Date == previous!.LocalDate)
                Items.RemoveAt(0);
            if (FindMessage(0, 1) is { } firstExisting)
                firstExisting.IsGroupStart = StartsGroup(previous, firstExisting);

            for (var i = 0; i < prefix.Count; i++)
                Items.Insert(i, prefix[i]);
            PlaceUnreadLine();
        }
        return registered.Count;
    }

    internal void ApplyUpdate(string eventId, DisplayedMessageContent content, MessageFilterSettings filters, bool fromServer = true)
    {
        var shown = Messages.Find(eventId);
        var wasDeleted = shown?.IsDeleted;
        var previousSource = shown?.EncryptionSource;
        if (Messages.ApplyUpdate(eventId, content, filters, fromServer))
        {
            RebuildItems();
            return;
        }
        if (shown != null && (shown.IsDeleted != wasDeleted || shown.EncryptionSource != previousSource))
            RegroupAround(shown);
    }

    internal void RegroupAround(MessageViewModel message)
    {
        // The group header carries the encryption indicator for the messages that follow.
        var index = Items.IndexOf(message);
        if (index < 0)
            return;
        message.IsGroupStart = StartsGroup(FindMessage(index - 1, -1), message);
        if (FindMessage(index + 1, 1) is { } next)
            next.IsGroupStart = StartsGroup(message, next);
    }

    /// <summary>Re-evaluates every loaded message against updated filters, rebuilding visible items when needed.</summary>
    public void ReapplyFilters(MessageFilterSettings filters)
    {
        var rebuild = false;
        foreach (var message in _allMessages)
        {
            if (message.ApplyFilter(filters))
                rebuild = true;
        }
        foreach (var message in _allMessages.Where(m => m.ReplyTo != null))
            message.RefreshReplyPreview();
        if (rebuild)
            RebuildItems();
    }

    /// <summary>Rebuilds the visible items from the loaded messages, after an edit changed filter visibility.</summary>
    private void RebuildItems()
    {
        Items.Clear();
        MessageViewModel? previous = null;
        foreach (var message in _allMessages)
        {
            if (message.IsHiddenCompletely)
                continue;
            if (previous == null || previous.LocalDate != message.LocalDate)
                Items.Add(new DaySeparatorViewModel(message.LocalDate, getToday()));
            message.IsGroupStart = StartsGroup(previous, message);
            Items.Add(message);
            previous = message;
        }
        PlaceUnreadLine();
    }

    /// <summary>Removes all messages except the ones not sent yet, which move to the end.</summary>
    public void Clear()
    {
        var unsent = _allMessages.Where(m => !m.IsSent).ToList();
        _allMessages.Clear();
        Items.Clear();
        foreach (var message in unsent)
            Append(message);
    }

    /// <summary>
    /// Removes all messages and forgets them in <see cref="Messages"/>, so they can be added again. Messages of other
    /// timelines that share <see cref="Messages"/> stay. Returns the messages not sent yet.
    /// </summary>
    public IReadOnlyList<MessageViewModel> RemoveAll()
    {
        var messages = _allMessages.ToList();
        foreach (var message in messages.Where(m => m.IsSent))
            Messages.Remove(message);
        _allMessages.Clear();
        Items.Clear();
        return messages.Where(m => !m.IsSent).ToList();
    }

    /// <summary>
    /// Records the event ID of a sent message, from the send's answer or the sync's echo, whichever comes first. Drops
    /// it if the sync already delivered the echo as a message of its own.
    /// </summary>
    public void ConfirmSent(MessageViewModel pending, string eventId)
    {
        if (pending.IsSent)
            return;
        pending.IsPending = false;
        pending.Upload = null;
        // A send that failed after the server got the message: the echo shows it arrived.
        pending.SendError = null;
        if (Messages.Contains(eventId))
        {
            Remove(pending);
            return;
        }
        pending.EventId = eventId;
        // Set aside after jumping to a message far back: the server's copy shows once the timeline reaches it.
        if (_allMessages.Contains(pending))
            Messages.TryAdd(pending);
    }

    private bool Register(MessageViewModel message)
    {
        // Pending messages get their ID later.
        if (message.EventId.Length > 0 && !Messages.TryAdd(message))
            return false;
        Messages.ResolveReply(message);
        return true;
    }

    internal void Remove(MessageViewModel message)
    {
        if (!_allMessages.Remove(message))
            return;
        var index = Items.IndexOf(message);
        if (index < 0)
            return;
        Items.RemoveAt(index);
        // Drop a day separator that has no messages left below it.
        if (index > 0 && Items[index - 1] is DaySeparatorViewModel && (index == Items.Count || Items[index] is DaySeparatorViewModel))
            Items.RemoveAt(index - 1);
        else if (index < Items.Count && Items[index] is MessageViewModel next)
            next.IsGroupStart = StartsGroup(FindMessage(index - 1, -1), next);
    }

    private void PlaceUnreadLine()
    {
        if (FirstUnreadEventId is not { } eventId || Items.Contains(_unreadLine) || Messages.Find(eventId) is not { } message)
            return;
        // The room's messages include its threads, which this timeline may not show.
        var index = Items.IndexOf(message);
        if (index >= 0)
            Items.Insert(index, _unreadLine);
    }

    private MessageViewModel? FindMessage(int start, int step)
    {
        for (var i = start; i >= 0 && i < Items.Count; i += step)
        {
            if (Items[i] is MessageViewModel message)
                return message;
        }
        return null;
    }

    private static bool StartsGroup(MessageViewModel? previous, MessageViewModel message)
        => previous == null ||
           previous.Sender.UserId != message.Sender.UserId ||
           previous.LocalDate != message.LocalDate ||
           message.Timestamp - previous.Timestamp > GroupingWindow ||
           previous.EncryptionSource != message.EncryptionSource ||
           previous.IsDeleted && !message.IsDeleted ||
           previous.IsNotice != message.IsNotice ||
           message.IsReply;
}

/// <summary>A referenced message shown in a hover card when the pointer rests on a reply preview.</summary>
public sealed partial class ReplyCardViewModel
{
    private readonly Action _jump;

    public ReplyCardViewModel(MessageViewModel message, DateOnly today, Action jump)
    {
        Message = message;
        _jump = jump;
        TimeText = MessageViewModel.FormatCardTime(message.Timestamp, today).Short;
    }

    public MessageViewModel Message { get; }

    public string TimeText { get; }

    [RelayCommand]
    private void Jump() => _jump();
}
