using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;

namespace RSMatrix.Desktop.Controls;

/// <summary>Text with every occurrence of the given words marked, ignoring case. For search results.</summary>
public sealed class HighlightedTextBlock : TextBlock
{
    public static readonly StyledProperty<string?> SourceTextProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, string?>(nameof(SourceText));

    public static readonly StyledProperty<IReadOnlyList<string>?> WordsProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, IReadOnlyList<string>?>(nameof(Words));

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public string? SourceText
    {
        get => GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public IReadOnlyList<string>? Words
    {
        get => GetValue(WordsProperty);
        set => SetValue(WordsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceTextProperty || change.Property == WordsProperty)
            Rebuild();
    }

    private void Rebuild()
    {
        var inlines = new InlineCollection();
        var text = SourceText ?? "";
        var position = 0;
        foreach (var (start, length) in FindMatches(text, Words ?? []))
        {
            if (start > position)
                inlines.Add(new Run(text[position..start]));
            var match = new Run(text.Substring(start, length));
            match.Bind(Run.BackgroundProperty, this.GetResourceObservable("SearchMatchBrush"));
            inlines.Add(match);
            position = start + length;
        }
        if (position < text.Length)
            inlines.Add(new Run(text[position..]));
        Inlines = inlines;
    }

    /// <summary>Matches in order, without overlaps. At the same position the longest word wins.</summary>
    internal static List<(int Start, int Length)> FindMatches(string text, IReadOnlyList<string> words)
    {
        List<(int Start, int Length)> matches = [];
        var position = 0;
        while (position < text.Length)
        {
            (int Start, int Length)? next = null;
            foreach (var word in words)
            {
                if (word.Length == 0)
                    continue;
                var index = text.IndexOf(word, position, StringComparison.CurrentCultureIgnoreCase);
                if (index >= 0 && (next == null || index < next.Value.Start || index == next.Value.Start && word.Length > next.Value.Length))
                    next = (index, Math.Min(word.Length, text.Length - index));
            }
            if (next is not { } found)
                break;
            matches.Add(found);
            position = found.Start + found.Length;
        }
        return matches;
    }
}
