using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Markdig;
using Markdig.Extensions.AutoLinks;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Content;

internal sealed record FormattedMessage(string Body, string? Html, MessageDocument Document)
{
    public IReadOnlyList<MatrixId> UserIds => Document.MentionedUserIds;
}

internal static class MessageFormatter
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder { MaximumNestingDepth = 64 }
        .DisableHtml()
        .UseAutoLinks(new AutoLinkOptions { UseHttpsForWWWLinks = true })
        .UseSoftlineBreakAsHardlineBreak()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .Build();

    public static FormattedMessage Format(string draft, IReadOnlyList<TextMention> draftMentions)
    {
        var (text, mentions) = MentionText.Normalize(draft, draftMentions);
        FormattedMessage Plain() => new(text, null, PlainTextParser.Parse(text));

        var tokens = mentions.Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        var source = MaskNames(text, mentions, tokens);
        if (Render(source, mentions.Count > 0) is not { } rendered)
            return Plain();

        var body = new HtmlParser().ParseDocument(rendered).Body!;
        LimitToMatrixHtml(body);
        // A lone list marker, heading or quote would otherwise send an empty message.
        if (string.IsNullOrWhiteSpace(body.TextContent) && body.QuerySelector("hr") == null)
            return Plain();

        var active = LinkMentions(body, text, mentions, tokens);
        var html = body.InnerHtml;
        // A name in a link destination or fence info string isn't visible message text.
        if (tokens.Any(token => html.Contains(token, StringComparison.Ordinal)))
            return Plain();
        var document = MatrixHtmlParser.Parse(body.ChildNodes) with
        {
            SourceMentions = active,
            MentionedUserIds = active.Select(m => m.UserId).Distinct().Select(UserId.Parse).ToList(),
        };
        return new(text, html, document);
    }

    private static string? Render(string source, bool hasMentions)
    {
        try
        {
            var markdown = Markdown.Parse(source, Pipeline);
            return hasMentions || markdown.Descendants().Any(IsFormatting) ? markdown.ToHtml(Pipeline).TrimEnd() : null;
        }
        catch (ArgumentException)
        {
            // Markdig rejects input beyond its nesting limit.
            return null;
        }
    }

    private static bool IsFormatting(MarkdownObject node) => node is
        EmphasisInline or CodeInline or LinkInline { IsAutoLink: false } or AutolinkInline or Markdig.Syntax.CodeBlock or
        Markdig.Syntax.HeadingBlock or Markdig.Syntax.QuoteBlock or Markdig.Syntax.ListBlock or ThematicBreakBlock or
        LiteralInline { IsFirstCharacterEscaped: true };

    private static void LimitToMatrixHtml(IElement body)
    {
        // Entities in the language name can decode to spaces and introduce extra classes.
        foreach (var code in body.QuerySelectorAll("code[class]"))
        {
            var language = code.ClassList.FirstOrDefault(c =>
                c.StartsWith("language-", StringComparison.Ordinal) && c.Length > "language-".Length);
            if (language != null)
                code.ClassName = language;
            else
                code.RemoveAttribute("class");
        }
        foreach (var image in body.QuerySelectorAll("img"))
            image.ReplaceWith(body.Owner!.CreateTextNode(image.GetAttribute("alt") ?? ""));
        foreach (var link in body.QuerySelectorAll("a"))
        {
            link.RemoveAttribute("title");
            if (MatrixHtmlParser.AllowedLink(link.GetAttribute("href")) == null)
                link.ReplaceWith(link.ChildNodes.ToArray());
        }
    }

    // Parse names as single words, even if they contain Markdown delimiters or line breaks.
    private static string MaskNames(string text, IReadOnlyList<TextMention> mentions, string[] tokens)
    {
        if (mentions.Count == 0)
            return text;
        var source = new StringBuilder(text.Length);
        var position = 0;
        for (var i = 0; i < mentions.Count; i++)
        {
            source.Append(text, position, mentions[i].Start - position).Append(tokens[i]);
            position = mentions[i].End;
        }
        return source.Append(text, position, text.Length - position).ToString();
    }

    private static IReadOnlyList<TextMention> LinkMentions(IElement body, string text, IReadOnlyList<TextMention> mentions, string[] tokens)
    {
        var active = new List<TextMention>();
        for (var i = 0; i < mentions.Count; i++)
        {
            var mention = mentions[i];
            var token = tokens[i];
            var node = body.Descendants<IText>().FirstOrDefault(t => t.Data.Contains(token, StringComparison.Ordinal));
            if (node == null)
                continue;
            var name = text.Substring(mention.Start, mention.Length);
            var label = node.Split(node.Data.IndexOf(token, StringComparison.Ordinal));
            label.Split(token.Length);
            label.Data = name;
            if (label.ParentElement!.Closest("code, pre, a") != null)
                continue;
            var link = body.Owner!.CreateElement("a");
            link.SetAttribute("href", MentionText.ToLink(mention.UserId));
            link.TextContent = name;
            label.ReplaceWith(link);
            active.Add(mention);
        }
        return active;
    }
}
