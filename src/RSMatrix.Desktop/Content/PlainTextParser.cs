using System.Text;
using System.Text.RegularExpressions;

namespace RSMatrix.Desktop.Content;

/// <summary>Finds bare http(s) URLs in plain text.</summary>
internal static partial class Linkifier
{
    public static IEnumerable<(string Text, string? Link)> Split(string text)
    {
        var position = 0;
        foreach (Match match in UrlPattern().Matches(text))
        {
            var url = TrimTrailingPunctuation(match.Value);
            if (!Uri.TryCreate(url, UriKind.Absolute, out _))
                continue;
            if (match.Index > position)
                yield return (text[position..match.Index], null);
            yield return (url, url);
            position = match.Index + url.Length;
        }
        if (position < text.Length)
            yield return (text[position..], null);
    }

    private static string TrimTrailingPunctuation(string url)
    {
        var end = url.Length;
        int? unmatchedClosingParens = null;
        while (end > 0)
        {
            var last = url[end - 1];
            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"')
                end--;
            // Keep closing parentheses that belong to the URL, like Wikipedia links.
            else if (last == ')')
            {
                unmatchedClosingParens ??= CountUnmatchedClosingParens(url.AsSpan(0, end));
                if (unmatchedClosingParens > 0)
                {
                    end--;
                    unmatchedClosingParens--;
                }
                else
                    break;
            }
            else
                break;
        }
        return end == url.Length ? url : url[..end];
    }

    private static int CountUnmatchedClosingParens(ReadOnlySpan<char> text)
    {
        var balance = 0;
        foreach (var c in text)
        {
            if (c == ')')
                balance++;
            else if (c == '(')
                balance--;
        }
        return balance;
    }

    [GeneratedRegex(@"\bhttps?://[^\s<>""]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();
}

public static class PlainTextParser
{
    /// <summary>Keeps line breaks as they are and turns bare URLs into links.</summary>
    public static MessageDocument Parse(string? body, InlineStyle style = InlineStyle.None)
    {
        if (string.IsNullOrEmpty(body))
            return MessageDocument.Empty;

        var builder = new BlockBuilder();
        var text = body.ReplaceLineEndings("\n").Trim('\n');
        builder.AddText(text, new InlineFormat(style, null, null, null), preserveWhitespace: true);
        return new MessageDocument(builder.Build());
    }

    private const int PreviewLength = 140;

    /// <summary>One line of text for previews like the room list.</summary>
    public static string ToPreview(string? body, int maxLength = PreviewLength)
        => string.IsNullOrEmpty(body) ? "" : PreviewSegments([body], maxLength);

    internal static string PreviewSegments(IEnumerable<string> segments, int maxLength = PreviewLength)
    {
        var builder = new StringBuilder(Math.Min(PreviewLength, maxLength));
        foreach (var segment in segments)
        {
            foreach (var c in segment)
            {
                var isSpace = char.IsWhiteSpace(c);
                if (isSpace && (builder.Length == 0 || builder[^1] == ' '))
                    continue;
                builder.Append(isSpace ? ' ' : c);
                if (builder.Length >= maxLength)
                {
                    if (char.IsHighSurrogate(c))
                        builder.Length--;
                    return builder.ToString().TrimEnd();
                }
            }
        }
        return builder.ToString().TrimEnd();
    }
}
