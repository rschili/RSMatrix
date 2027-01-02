using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.Controls;

/// <summary>
/// Selectable text built from message inlines. Links open on click, spoilers reveal on click.
/// </summary>
public sealed class RichTextBlock : SelectableTextBlock
{
    /// <summary>Raised when the user clicks a link. The browser opens it unless a handler marks it handled.</summary>
    public static readonly RoutedEvent<LinkClickedEventArgs> LinkClickedEvent =
        RoutedEvent.Register<RichTextBlock, LinkClickedEventArgs>("LinkClicked", RoutingStrategies.Bubble);

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor TextCursor = new(StandardCursorType.Ibeam);
    private IReadOnlyList<MessageInline> _content = [];
    private readonly List<(int Start, int End, TextInline Inline)> _clickableRanges = [];
    private readonly HashSet<TextInline> _revealedSpoilers = new(ReferenceEqualityComparer.Instance);

    internal int TextLength { get; private set; }
    internal bool IsRevealed(TextInline inline) => _revealedSpoilers.Contains(inline);

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    public RichTextBlock()
    {
        TextWrapping = TextWrapping.Wrap;
    }

    public void SetContent(IReadOnlyList<MessageInline> content)
    {
        _content = content;
        _revealedSpoilers.Clear();
        Rebuild();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Runs size themselves relative to the text, so they follow the chosen text size.
        if (change.Property == FontSizeProperty)
            Rebuild();
    }

    private void Rebuild()
    {
        _clickableRanges.Clear();
        var inlines = new InlineCollection();
        var position = 0;
        foreach (var item in _content)
        {
            switch (item)
            {
                case TextInline text:
                    foreach (var (piece, isEmoji) in EmojiPresentation.Split(text.Text))
                        inlines.Add(CreateRun(text, piece, isEmoji));
                    if (text.Link != null || IsHiddenSpoiler(text))
                        _clickableRanges.Add((position, position + text.Text.Length, text));
                    position += text.Text.Length;
                    break;
                case ImageInline image:
                    inlines.Add(new InlineUIContainer(new MediaImageView
                    {
                        Media = image.Image,
                        MaxImageHeight = 22,
                        Margin = new Thickness(1, 0),
                    })
                    { BaselineAlignment = BaselineAlignment.TextBottom });
                    position += 1; // An embedded control takes one text position.
                    break;
            }
        }
        TextLength = position;
        Inlines = inlines;
    }

    private bool IsHiddenSpoiler(TextInline text)
        => text.Style.HasFlag(InlineStyle.Spoiler) && !_revealedSpoilers.Contains(text);

    private Run CreateRun(TextInline text, string piece, bool isEmoji)
    {
        var run = new Run(piece);
        var style = text.Style;
        if (style.HasFlag(InlineStyle.Bold) || style.HasFlag(InlineStyle.Mention))
            run.FontWeight = FontWeight.SemiBold;
        if (style.HasFlag(InlineStyle.Italic))
            run.FontStyle = FontStyle.Italic;

        var decorations = new TextDecorationCollection();
        if (style.HasFlag(InlineStyle.Underline))
            decorations.AddRange(Avalonia.Media.TextDecorations.Underline);
        if (style.HasFlag(InlineStyle.Strikethrough))
            decorations.AddRange(Avalonia.Media.TextDecorations.Strikethrough);
        if (decorations.Count > 0)
            run.TextDecorations = decorations;

        if (style.HasFlag(InlineStyle.Code))
        {
            run.Bind(Run.FontFamilyProperty, this.GetResourceObservable("MonospaceFont"));
            run.Bind(Run.BackgroundProperty, this.GetResourceObservable("CodeBackgroundBrush"));
            run.FontSize = FontSize * 0.92;
        }
        if (isEmoji)
        {
            run.Bind(Run.FontFamilyProperty, this.GetResourceObservable("EmojiFontFamily"));
            run.FontSize = FontSize * 1.2;
        }
        if (style.HasFlag(InlineStyle.Superscript) || style.HasFlag(InlineStyle.Subscript))
        {
            run.BaselineAlignment = style.HasFlag(InlineStyle.Superscript) ? BaselineAlignment.Superscript : BaselineAlignment.Subscript;
            run.FontSize = FontSize * 0.75;
        }

        if (text.Color != null)
            run.Foreground = new SolidColorBrush(Color.Parse(text.Color));
        if (text.BackgroundColor != null)
            run.Background = new SolidColorBrush(Color.Parse(text.BackgroundColor));

        if (style.HasFlag(InlineStyle.Mention))
        {
            run.Bind(Run.ForegroundProperty, this.GetResourceObservable("MentionForegroundBrush"));
            run.Bind(Run.BackgroundProperty, this.GetResourceObservable("SubtleAccentBrush"));
        }
        else if (text.Link != null)
        {
            run.Bind(Run.ForegroundProperty, this.GetResourceObservable("LinkBrush"));
        }

        if (IsHiddenSpoiler(text))
        {
            run.Bind(Run.ForegroundProperty, this.GetResourceObservable("SpoilerBrush"));
            run.Bind(Run.BackgroundProperty, this.GetResourceObservable("SpoilerBrush"));
        }
        return run;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var position = e.GetPosition(this);
        Cursor = FindClickable(position) != null ? HandCursor
            : IsOverText(position) ? TextCursor
            : Cursor.Default;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        // A drag selects text and should not open the link it ends on.
        if (e.InitialPressMouseButton != MouseButton.Left || SelectionStart != SelectionEnd)
            return;
        if (FindClickable(e.GetPosition(this)) is not { } inline)
            return;

        if (IsHiddenSpoiler(inline))
        {
            _revealedSpoilers.Add(inline);
            Rebuild();
        }
        else if (inline.Link != null && Uri.TryCreate(inline.Link, UriKind.Absolute, out var uri))
        {
            var clicked = new LinkClickedEventArgs(inline.Link) { RoutedEvent = LinkClickedEvent, Source = this };
            RaiseEvent(clicked);
            if (!clicked.Handled)
                _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(uri);
        }
    }

    private TextInline? FindClickable(Point position)
    {
        if (_clickableRanges.Count == 0)
            return null;
        var hit = HitTest(position);
        if (!hit.IsInside)
            return null;
        var index = hit.CharacterHit.FirstCharacterIndex;
        foreach (var (start, end, inline) in _clickableRanges)
        {
            if (index >= start && index < end)
                return inline;
        }
        return null;
    }

    private bool IsOverText(Point position) => HitTest(position).IsInside;

    private TextHitTestResult HitTest(Point position)
        => TextLayout.HitTestPoint(position - new Point(Padding.Left, Padding.Top));
}

public sealed class LinkClickedEventArgs(string link) : RoutedEventArgs
{
    public string Link { get; } = link;
}
