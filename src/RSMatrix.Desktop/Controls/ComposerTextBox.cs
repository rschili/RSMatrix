using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.Controls;

/// <summary>
/// The message text box. Mentions behave like one letter: Backspace and Delete remove the whole name, and the caret
/// doesn't stop inside one. Its template draws the text with a <see cref="ComposerTextPresenter"/>.
/// </summary>
public sealed class ComposerTextBox : TextBox
{
    public static readonly StyledProperty<IReadOnlyList<TextMention>> MentionsProperty =
        AvaloniaProperty.Register<ComposerTextBox, IReadOnlyList<TextMention>>(nameof(Mentions), []);

    protected override Type StyleKeyOverride => typeof(TextBox);

    public IReadOnlyList<TextMention> Mentions
    {
        get => GetValue(MentionsProperty);
        set => SetValue(MentionsProperty, value);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var hasSelection = SelectionStart != SelectionEnd;
        if (!hasSelection && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Control)
        {
            var mention = e.Key switch
            {
                Key.Back => Mentions.FirstOrDefault(m => m.End == CaretIndex),
                Key.Delete => Mentions.FirstOrDefault(m => m.Start == CaretIndex),
                _ => null,
            };
            // Selected, so the text box deletes it as a whole.
            if (mention != null)
            {
                SelectionStart = mention.Start;
                SelectionEnd = mention.End;
            }
        }
        base.OnKeyDown(e);
        if (e.Key is Key.Left or Key.Up or Key.Home or Key.PageUp)
            MoveCaretOutOfMention(forward: false);
        else if (e.Key is Key.Right or Key.Down or Key.End or Key.PageDown)
            MoveCaretOutOfMention(forward: true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (FindMentionAroundCaret() is { } mention)
            MoveCaretOutOfMention(forward: CaretIndex - mention.Start >= mention.End - CaretIndex);
    }

    private void MoveCaretOutOfMention(bool forward)
    {
        if (FindMentionAroundCaret() is { } mention)
            CaretIndex = forward ? mention.End : mention.Start;
    }

    private TextMention? FindMentionAroundCaret()
        => SelectionStart == SelectionEnd ? Mentions.FirstOrDefault(m => m.Start < CaretIndex && CaretIndex < m.End) : null;
}
