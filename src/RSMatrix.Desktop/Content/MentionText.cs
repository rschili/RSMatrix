using System.Text;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Content;

/// <summary>A user named in a text, by the position of the name in it.</summary>
public sealed record TextMention(int Start, int Length, string UserId)
{
    public int End => Start + Length;
}

/// <summary>The name the user is typing after an "@", up to the caret.</summary>
public sealed record MentionQuery(int Start, int Length, string Text);

/// <summary>Plain text with mentions: keeping them in place while the text changes, and turning them into a message.</summary>
public static class MentionText
{
    /// <summary>
    /// Moves the mentions along with an edit of the text. A mention whose name was changed is dropped, its text stays.
    /// </summary>
    public static IReadOnlyList<TextMention> Track(string oldText, string newText, IReadOnlyList<TextMention> mentions)
    {
        if (mentions.Count == 0 || oldText == newText)
            return mentions;

        var shorter = Math.Min(oldText.Length, newText.Length);
        var prefix = 0;
        while (prefix < shorter && oldText[prefix] == newText[prefix])
            prefix++;
        var suffix = 0;
        while (suffix < shorter && oldText[^(suffix + 1)] == newText[^(suffix + 1)])
            suffix++;

        // With repeated letters the edit can sit in several places, like typing "s" in front of "sikk". Prefer a place
        // that leaves all mentions whole.
        var unchanged = Math.Min(prefix + suffix, shorter);
        var removed = oldText.Length - unchanged;
        var start = prefix;
        for (var candidate = prefix; candidate >= unchanged - suffix; candidate--)
        {
            if (mentions.All(m => m.End <= candidate || m.Start >= candidate + removed))
            {
                start = candidate;
                break;
            }
        }

        var shift = newText.Length - oldText.Length;
        return mentions
            .Where(m => m.End <= start || m.Start >= start + removed)
            .Select(m => m.End <= start ? m : m with { Start = m.Start + shift })
            .ToList();
    }

    /// <summary>The text to send: line breaks as "\n", no whitespace around it.</summary>
    public static (string Text, IReadOnlyList<TextMention> Mentions) Normalize(string text, IReadOnlyList<TextMention> mentions)
    {
        var builder = new StringBuilder(text.Length);
        var moved = new List<TextMention>(mentions.Count);
        var position = 0;
        foreach (var mention in mentions.OrderBy(m => m.Start))
        {
            builder.Append(text[position..mention.Start].ReplaceLineEndings("\n"));
            moved.Add(mention with { Start = builder.Length });
            builder.Append(text, mention.Start, mention.Length);
            position = mention.End;
        }
        builder.Append(text[position..].ReplaceLineEndings("\n"));

        var joined = builder.ToString();
        var trimmedStart = joined.TrimStart();
        var removedAtStart = joined.Length - trimmedStart.Length;
        var trimmed = trimmedStart.TrimEnd();
        return (trimmed, moved
            .Select(m => m with { Start = m.Start - removedAtStart })
            .Where(m => m.Start >= 0 && m.End <= trimmed.Length)
            .ToList());
    }

    /// <summary>The name typed after an "@" that starts a word, or null when the caret isn't in one.</summary>
    public static MentionQuery? FindQuery(string text, int caretIndex, IReadOnlyList<TextMention> mentions)
    {
        if (caretIndex > text.Length)
            return null;
        var at = caretIndex - 1;
        while (at >= 0 && text[at] != '@')
        {
            if (char.IsWhiteSpace(text[at]))
                return null;
            at--;
        }
        if (at < 0 || at > 0 && !char.IsWhiteSpace(text[at - 1]))
            return null;
        if (mentions.Any(m => m.Start < caretIndex && m.End > at))
            return null;
        return new MentionQuery(at, caretIndex - at, text[(at + 1)..caretIndex]);
    }

    public static string ToLink(string userId) => $"https://matrix.to/#/{userId}";

    internal static List<MatrixId>? UserIds(IReadOnlyList<TextMention> mentions)
        => mentions.Count == 0 ? null : mentions.Select(m => m.UserId).Distinct().Select(UserId.Parse).ToList();

    /// <summary>Only messages with mentions need HTML, to link each name to its user.</summary>
    public static string? ToHtml(string text, IReadOnlyList<TextMention> mentions)
    {
        if (mentions.Count == 0)
            return null;
        var html = new StringBuilder(text.Length + mentions.Count * 64);
        var position = 0;
        foreach (var mention in mentions.OrderBy(m => m.Start))
        {
            AppendEscaped(html, text.AsSpan(position, mention.Start - position));
            html.Append("<a href=\"");
            AppendEscaped(html, ToLink(mention.UserId));
            html.Append("\">");
            AppendEscaped(html, text.AsSpan(mention.Start, mention.Length));
            html.Append("</a>");
            position = mention.End;
        }
        AppendEscaped(html, text.AsSpan(position));
        return html.ToString();
    }

    /// <summary>How the message shows in the timeline before the server sends it back.</summary>
    public static MessageDocument ToDocument(string text, IReadOnlyList<TextMention> mentions)
    {
        if (mentions.Count == 0)
            return PlainTextParser.Parse(text);
        var builder = new BlockBuilder();
        var plain = new InlineFormat(InlineStyle.None, null, null, null);
        var position = 0;
        foreach (var mention in mentions.OrderBy(m => m.Start))
        {
            builder.AddText(text[position..mention.Start], plain, preserveWhitespace: true);
            builder.AddText(text.Substring(mention.Start, mention.Length),
                new InlineFormat(InlineStyle.Mention, ToLink(mention.UserId), null, null), preserveWhitespace: true);
            position = mention.End;
        }
        builder.AddText(text[position..], plain, preserveWhitespace: true);
        return new MessageDocument(builder.Build());
    }

    private static void AppendEscaped(StringBuilder html, ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            switch (c)
            {
                case '&': html.Append("&amp;"); break;
                case '<': html.Append("&lt;"); break;
                case '>': html.Append("&gt;"); break;
                case '"': html.Append("&quot;"); break;
                case '\n': html.Append("<br>"); break;
                default: html.Append(c); break;
            }
        }
    }
}
