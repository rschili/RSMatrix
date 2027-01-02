using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

internal sealed record TimelineTextPosition(MessageViewModel Message, MessageTextPosition Position)
{
    private readonly MessageDocument _document = Message.Content;

    public bool IsCurrent => ReferenceEquals(_document, Message.Content) && Message.ShowContent && !Message.IsHiddenCompletely;
}

/// <summary>Resolve both ends against the current rows each time. Prepending history moves row indices.</summary>
internal sealed class TimelineTextRange
{
    private readonly IList<TimelineItemViewModel> _items;
    private readonly MessageViewModel? _root;
    private readonly (int Row, MessageTextPosition Position) _start;
    private readonly (int Row, MessageTextPosition Position) _end;

    public TimelineTextRange(IList<TimelineItemViewModel> items, MessageViewModel? root, TimelineTextPosition anchor, TimelineTextPosition active)
    {
        _items = items;
        _root = root;
        _start = (Row(anchor.Message), anchor.Position);
        _end = (Row(active.Message), active.Position);
        if (_start.CompareTo(_end) > 0)
            (_start, _end) = (_end, _start);
        IsValid = _start.Row >= 0 && anchor.IsCurrent && active.IsCurrent;
    }

    public bool IsValid { get; }
    public bool IsEmpty => !IsValid || _start == _end;

    // The thread root is displayed above the items control.
    private int Row(MessageViewModel message)
    {
        if (message == _root)
            return 0;
        var index = _items.IndexOf(message);
        return index < 0 ? -1 : index + 1;
    }

    public MessageTextSelection SelectionFor(MessageViewModel message)
    {
        var row = Row(message);
        return !IsEmpty && row >= _start.Row && row <= _end.Row ? SelectionAt(row) : default;
    }

    private MessageTextSelection SelectionAt(int row) => new(
        row == _start.Row ? _start.Position : default,
        row == _end.Row ? _end.Position : MessageTextSelection.EndOfMessage);

    public string Copy(Func<TextInline, bool>? isRevealed = null)
    {
        if (IsEmpty)
            return "";
        var excerpts = new List<string>();
        for (var row = _start.Row; row <= _end.Row; row++)
        {
            var message = row == 0 ? _root : _items[row - 1] as MessageViewModel;
            if (message is not { ShowContent: true, IsHiddenCompletely: false })
                continue;
            var text = SelectionAt(row).Copy(message.Content, isRevealed);
            if (text.Length > 0)
                excerpts.Add(_start.Row == _end.Row ? text : $"{message.Sender.DisplayName} · {message.TimeText}\n{text}");
        }
        return string.Join("\n\n", excerpts);
    }
}
