using System.Runtime.CompilerServices;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Content;

/// <summary>
/// Renderable message content. Parsers turn plain bodies and the HTML subset Matrix allows into this
/// model, so the views never see raw HTML.
/// </summary>
public sealed record MessageDocument(IReadOnlyList<MessageBlock> Blocks)
{
    private static readonly ConditionalWeakTable<Message, MessageDocument> Cache = new();

    public static MessageDocument Empty { get; } = new([]);

    /// <summary>Selected names in the original body, for reopening our own messages in the composer.</summary>
    internal IReadOnlyList<TextMention> SourceMentions { get; init; } = [];

    /// <summary>Includes users whose names we couldn't locate unambiguously in the source.</summary>
    internal IReadOnlyList<MatrixId> MentionedUserIds { get; init; } = [];

    // Without usable media, the sender's fallback text takes the place of the image or video.
    internal static MessageKind DisplayKind(Message message)
        => message.Attachment == null && message.Kind is MessageKind.Image or MessageKind.Video ? MessageKind.Text : message.Kind;

    internal static string DisplayBody(Message message)
        => message.Body.Length == 0 && message.Kind is MessageKind.File or MessageKind.Audio or MessageKind.Video
            ? message.Attachment?.FileName ?? "" : message.Body;

    internal static MessageDocument From(Message message) => Cache.GetValue(message, Build);

    internal static void Prepare(Message message) => _ = From(message);

    internal static async Task<Message?> PrepareAsync(Task<Message?> loading)
    {
        var message = await loading.ConfigureAwait(false);
        if (message != null)
            await RunOffUiThreadAsync(() => Prepare(message)).ConfigureAwait(false);
        return message;
    }

    internal static async Task<IReadOnlyList<Message>> PrepareAsync(Task<IReadOnlyList<Message>> loading)
    {
        var messages = await loading.ConfigureAwait(false);
        if (messages.Count > 0)
            await RunOffUiThreadAsync(() => { foreach (var message in messages) Prepare(message); }).ConfigureAwait(false);
        return messages;
    }

    private static Task RunOffUiThreadAsync(Action work)
    {
        if (SynchronizationContext.Current != null)
            return Task.Run(work);
        work();
        return Task.CompletedTask;
    }

    private static MessageDocument Build(Message message)
    {
        if (message.IsDeleted)
            return Empty;
        if (message is { Kind: MessageKind.Sticker, Attachment: { } sticker })
            return new([new ImageBlock(new MediaReference(sticker, message.Id) { Description = message.Body }, IsSticker: true)]);

        var text = ParseText(message);
        if (message.Attachment is not { } attachment)
            return text;
        var media = new MediaReference(attachment, message.Id);
        MessageBlock block = message.Kind switch
        {
            MessageKind.Image => new ImageBlock(media),
            MessageKind.Video => new VideoBlock(media, attachment.FileName, attachment.Size, attachment.Width, attachment.Height,
                attachment.Duration, attachment.MimeType),
            _ => new FileBlock(media, attachment.FileName, attachment.Size),
        };
        return new([block, .. text.Blocks]);
    }

    private static MessageDocument ParseText(Message message)
    {
        var nodes = message.Html is { } html ? MatrixHtmlParser.ParseFragment(html) : null;
        var document = nodes == null ? PlainTextParser.Parse(message.Body) : MatrixHtmlParser.Parse(nodes);
        if (!message.IsOwn || message.Mentions.Count == 0)
            return document;
        var userIds = message.Mentions.Select(m => m.User.UserId).ToList();
        return document with
        {
            MentionedUserIds = userIds,
            SourceMentions = nodes == null ? [] : MentionText.Restore(message.Body, nodes, userIds.Select(id => id.Full)),
        };
    }

    internal string ToPreview() => PlainTextParser.PreviewSegments(Blocks.SelectMany(PreviewSegments));

    private static IEnumerable<string> PreviewSegments(MessageBlock block)
    {
        IEnumerable<string> segments = block switch
        {
            ParagraphBlock paragraph => InlineText(paragraph.Inlines),
            HeadingBlock heading => InlineText(heading.Inlines),
            CodeBlock code => [code.Code],
            QuoteBlock quote => quote.Blocks.SelectMany(PreviewSegments),
            ListBlock list => list.Items.SelectMany(item => item.Blocks).SelectMany(PreviewSegments),
            TableBlock table => table.Rows.SelectMany(row => row.Cells).SelectMany(cell => InlineText(cell).Append(" ")),
            ImageBlock image => [image.Image.Description ?? ""],
            _ => [],
        };
        return segments.Append(" ");
    }

    internal static IEnumerable<string> InlineText(IReadOnlyList<MessageInline> inlines, int start = 0, int end = int.MaxValue,
        Func<TextInline, bool>? isRevealed = null)
    {
        var inSpoiler = false;
        var position = 0;
        foreach (var inline in inlines)
        {
            if (position >= end)
                yield break;
            // An embedded image occupies one layout position regardless of its description.
            var length = inline is TextInline run ? run.Text.Length : 1;
            var left = Math.Max(0, start - position);
            var right = Math.Min(length, end - position);
            position += length;
            if (left >= right)
                continue;
            if (inline is TextInline text && text.Style.HasFlag(InlineStyle.Spoiler) && isRevealed?.Invoke(text) != true)
            {
                if (!inSpoiler)
                {
                    inSpoiler = true;
                    yield return "[spoiler]";
                }
                continue;
            }
            inSpoiler = false;
            if (inline is TextInline plain)
                yield return plain.Text[left..right];
            else if (inline is ImageInline image && image.Image.Description is { } description)
                yield return description;
        }
    }

    internal MessageDocument WithPrefix(TextInline prefix)
        => this with
        {
            Blocks = Blocks.FirstOrDefault() is ParagraphBlock first
                ? [new ParagraphBlock([prefix, .. first.Inlines]), .. Blocks.Skip(1)]
                : [new ParagraphBlock([prefix]), .. Blocks],
        };
}

public abstract record MessageBlock;

public sealed record ParagraphBlock(IReadOnlyList<MessageInline> Inlines) : MessageBlock;

public sealed record HeadingBlock(int Level, IReadOnlyList<MessageInline> Inlines) : MessageBlock;

public sealed record CodeBlock(string Code, string? Language) : MessageBlock;

public sealed record QuoteBlock(IReadOnlyList<MessageBlock> Blocks) : MessageBlock;

public sealed record ListBlock(bool IsOrdered, int Start, IReadOnlyList<ListItem> Items) : MessageBlock;

public sealed record ListItem(IReadOnlyList<MessageBlock> Blocks);

public sealed record TableBlock(IReadOnlyList<TableRow> Rows) : MessageBlock;

public sealed record TableRow(bool IsHeader, IReadOnlyList<IReadOnlyList<MessageInline>> Cells);

public sealed record RuleBlock : MessageBlock;

public sealed record ImageBlock(MediaReference Image, bool IsSticker = false) : MessageBlock;

/// <summary>A file attached to a message, shown as a row to save it.</summary>
/// <param name="FileName">The name the sender gave. Strip directories before using it as a path.</param>
/// <param name="Size">The size in bytes the sender stated, if any.</param>
public sealed record FileBlock(MediaReference Media, string FileName, long? Size) : MessageBlock;

/// <summary>A video attached to a message, shown with its thumbnail if one was sent, duration, play and save actions.</summary>
/// <param name="FileName">The name the sender gave. Strip directories before using it as a path.</param>
/// <param name="Size">The size in bytes the sender stated, if any.</param>
public sealed record VideoBlock(MediaReference Media, string FileName, long? Size, int? Width = null, int? Height = null,
    TimeSpan? Duration = null, string? MimeType = null) : MessageBlock;

public abstract record MessageInline;

/// <param name="Link">Target for links. Only absolute URLs with an allowed scheme get here.</param>
/// <param name="Color">#RRGGBB from data-mx-color.</param>
/// <param name="BackgroundColor">#RRGGBB from data-mx-bg-color.</param>
public sealed record TextInline(string Text, InlineStyle Style = InlineStyle.None, string? Link = null,
    string? Color = null, string? BackgroundColor = null) : MessageInline;

/// <summary>Small images inside text, mostly custom emoji.</summary>
public sealed record ImageInline(MediaReference Image) : MessageInline;

[Flags]
public enum InlineStyle
{
    None = 0,
    Bold = 1 << 0,
    Italic = 1 << 1,
    Underline = 1 << 2,
    Strikethrough = 1 << 3,
    Code = 1 << 4,
    Superscript = 1 << 5,
    Subscript = 1 << 6,
    Spoiler = 1 << 7,
    Mention = 1 << 8,
}

/// <summary>An attachment, inline image, avatar or local upload.</summary>
public sealed record MediaReference(string MxcUri, string? Description = null, int? Width = null, int? Height = null)
{
    public MediaReference(Attachment attachment, string eventId)
        : this(attachment.MxcUri, attachment.FileName, attachment.Width, attachment.Height)
    {
        Attachment = attachment;
        CacheKey = $"{eventId} {attachment.MxcUri}";
    }

    public Attachment? Attachment { get; }

    // Two messages can refer to the same URI with different thumbnails or encryption metadata, and an edit can replace
    // the file while the event ID stays the same.
    public string CacheKey { get; } = MxcUri;
}
