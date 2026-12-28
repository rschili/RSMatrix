namespace RSMatrix.Models;

/// <summary>
/// Removes the quote of the original message that older clients put into replies, so it doesn't show twice next to
/// the reply preview.
/// </summary>
internal static class ReplyFallback
{
    /// <summary>
    /// Removes the leading lines starting with "> " and the empty line after them. Only applies when the first line
    /// quotes a sender, like "> &lt;@alice:example.org&gt; Hi", so a reply that starts with its own quote keeps it.
    /// </summary>
    public static string StripFromBody(string body)
    {
        var prefix = body.StartsWith("> * ", StringComparison.Ordinal) ? "> * <" : "> <";
        if (!body.StartsWith(prefix, StringComparison.Ordinal))
            return body;

        var firstLineEnd = body.IndexOf('\n');
        if (firstLineEnd < 0)
            return body;
        var senderEnd = body.IndexOf('>', prefix.Length, firstLineEnd - prefix.Length);
        if (senderEnd < 0 || !UserId.TryParse(body[prefix.Length..senderEnd], out _))
            return body;

        var rest = body.AsSpan(firstLineEnd + 1);
        while (rest.StartsWith("> ", StringComparison.Ordinal))
        {
            var lineEnd = rest.IndexOf('\n');
            if (lineEnd < 0)
                return "";
            rest = rest[(lineEnd + 1)..];
        }
        if (rest.StartsWith("\n", StringComparison.Ordinal))
            rest = rest[1..];
        return rest.ToString();
    }

    /// <summary>Removes the mx-reply element the HTML starts with, including nested ones. Leaves an unclosed one alone.</summary>
    public static string StripFromHtml(string html)
    {
        const string open = "<mx-reply>";
        const string close = "</mx-reply>";
        var start = html.Length - html.TrimStart().Length;
        if (string.Compare(html, start, open, 0, open.Length, StringComparison.OrdinalIgnoreCase) != 0)
            return html;

        var depth = 0;
        var position = start;
        while (true)
        {
            var nextOpen = html.IndexOf(open, position, StringComparison.OrdinalIgnoreCase);
            var nextClose = html.IndexOf(close, position, StringComparison.OrdinalIgnoreCase);
            if (nextClose < 0)
                return html;
            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                position = nextOpen + open.Length;
                continue;
            }
            depth--;
            position = nextClose + close.Length;
            if (depth == 0)
                return html[position..];
        }
    }
}
