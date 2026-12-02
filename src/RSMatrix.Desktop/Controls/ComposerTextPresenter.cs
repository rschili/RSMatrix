using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.Controls;

/// <summary>
/// Draws the composer's text like the timeline does: mentions highlighted, emoji in the emoji font. Text fonts have
/// their own black and white glyphs for some emoji like ⬜, which the text box would otherwise use.
/// </summary>
public sealed class ComposerTextPresenter : TextPresenter
{
    public static readonly StyledProperty<IReadOnlyList<TextMention>> MentionsProperty =
        ComposerTextBox.MentionsProperty.AddOwner<ComposerTextPresenter>();

    public IReadOnlyList<TextMention> Mentions
    {
        get => GetValue(MentionsProperty);
        set => SetValue(MentionsProperty, value);
    }

    public ComposerTextPresenter()
    {
        // The mention colors differ between light and dark.
        ActualThemeVariantChanged += (_, _) => InvalidateTextLayout();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MentionsProperty)
            InvalidateTextLayout();
    }

    protected override TextLayout CreateTextLayout()
    {
        var layout = base.CreateTextLayout();
        // While an input method composes text, the text box shows it underlined; that layout stays as it is.
        if (Text is not { Length: > 0 } text || !string.IsNullOrEmpty(PreeditText))
            return layout;
        var styles = CreateStyles(text);
        if (styles.Count == 0)
            return layout;
        var styled = new TextLayout(text, CreateTypeface(FontWeight), FontSize, Foreground, TextAlignment, TextWrapping, null, null,
            FlowDirection, layout.MaxWidth, layout.MaxHeight, LineHeight, LetterSpacing, 0, FontFeatures, styles);
        layout.Dispose();
        return styled;
    }

    private List<ValueSpan<TextRunProperties>> CreateStyles(string text)
    {
        var emoji = new List<(int Start, int End)>();
        var position = 0;
        foreach (var (piece, isEmoji) in EmojiPresentation.Split(text))
        {
            if (isEmoji)
                emoji.Add((position, position + piece.Length));
            position += piece.Length;
        }
        var mentions = Mentions.Where(m => m.End <= text.Length).ToList();
        if (emoji.Count == 0 && mentions.Count == 0)
            return [];

        var emojiFont = this.TryFindResource("EmojiFontFamily", ActualThemeVariant, out var font) ? font as FontFamily : null;
        var mentionForeground = FindBrush("MentionForegroundBrush");
        var mentionBackground = FindBrush("MentionBackgroundBrush");
        var selectionStart = Math.Min(SelectionStart, SelectionEnd);
        var selectionEnd = Math.Max(SelectionStart, SelectionEnd);

        // Cut the text where its look changes. Selected parts of a mention leave out its background, so the selection shows.
        var edges = emoji.SelectMany(e => new[] { e.Start, e.End })
            .Concat(mentions.SelectMany(m => new[] { m.Start, m.End }))
            .Concat([0, text.Length, selectionStart, selectionEnd])
            .Where(edge => edge >= 0 && edge <= text.Length)
            .Distinct()
            .Order()
            .ToList();
        var styles = new List<ValueSpan<TextRunProperties>>();
        for (var i = 0; i + 1 < edges.Count; i++)
        {
            var (start, end) = (edges[i], edges[i + 1]);
            var isEmoji = emoji.Any(e => e.Start <= start && start < e.End);
            var isMention = mentions.Any(m => m.Start <= start && start < m.End);
            if (!isEmoji && !isMention)
                continue;
            var isSelected = start >= selectionStart && start < selectionEnd;
            var typeface = isEmoji && emojiFont != null
                ? new Typeface(emojiFont, FontStyle, FontWeight, FontStretch)
                : CreateTypeface(isMention ? FontWeight.SemiBold : FontWeight);
            styles.Add(new ValueSpan<TextRunProperties>(start, end - start, new GenericTextRunProperties(typeface,
                isEmoji ? FontSize * 1.2 : FontSize,
                foregroundBrush: isMention ? mentionForeground : Foreground,
                backgroundBrush: isMention && !isSelected ? mentionBackground : null,
                fontFeatures: FontFeatures)));
        }
        return styles;
    }

    private Typeface CreateTypeface(FontWeight weight) => new(FontFamily, FontStyle, weight, FontStretch, FontVariations);

    private IBrush? FindBrush(string key) => this.TryFindResource(key, ActualThemeVariant, out var brush) ? brush as IBrush : null;
}
