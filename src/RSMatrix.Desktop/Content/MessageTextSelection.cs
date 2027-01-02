namespace RSMatrix.Desktop.Content;

/// <summary>Positions count selectable blocks in reading order, including each table cell.</summary>
internal readonly record struct MessageTextPosition(int Block, int Offset) : IComparable<MessageTextPosition>
{
    public int CompareTo(MessageTextPosition other) => (Block, Offset).CompareTo((other.Block, other.Offset));

    public int OffsetIn(int block, int length) => block < Block ? length : block > Block ? 0 : Math.Min(Offset, length);
}

internal readonly record struct MessageTextSelection(MessageTextPosition Start, MessageTextPosition End)
{
    public static MessageTextPosition EndOfMessage => new(int.MaxValue, 0);

    public string Copy(MessageDocument document, Func<TextInline, bool>? isRevealed = null)
    {
        var block = 0;
        var (start, end) = this;
        return Blocks(document.Blocks);

        string Blocks(IReadOnlyList<MessageBlock> blocks) => Join("\n\n", blocks.Select(item => item switch
        {
            ParagraphBlock paragraph => Inlines(paragraph.Inlines),
            HeadingBlock heading => Inlines(heading.Inlines),
            CodeBlock code => Slice(code.Code, block++),
            QuoteBlock quote => Quote(Blocks(quote.Blocks)),
            ListBlock list => Join("\n", list.Items.Select((entry, i) => ListItem(entry, list, i))),
            TableBlock table => Join("\n", table.Rows.Select(row => Join("\t", row.Cells.Select(Inlines)))),
            _ => "",
        }));

        string ListItem(ListItem item, ListBlock list, int index)
        {
            var first = block;
            var text = Blocks(item.Blocks);
            if (text.Length == 0 || start.Block > first || start.Block == first && start.Offset > 0)
                return text;
            return (list.IsOrdered ? $"{list.Start + index}. " : "• ") + text;
        }

        string Slice(string text, int index) => text[start.OffsetIn(index, text.Length)..end.OffsetIn(index, text.Length)];

        string Inlines(IReadOnlyList<MessageInline> inlines)
        {
            var index = block++;
            if (index < start.Block || index > end.Block)
                return "";
            var from = start.Block == index ? start.Offset : 0;
            var to = end.Block == index ? end.Offset : int.MaxValue;
            return string.Concat(MessageDocument.InlineText(inlines, from, to, isRevealed));
        }
    }

    private static string Join(string separator, IEnumerable<string> parts) => string.Join(separator, parts.Where(p => p.Length > 0));

    private static string Quote(string text) => text.Length == 0 ? "" : "> " + text.Replace("\n", "\n> ");
}
