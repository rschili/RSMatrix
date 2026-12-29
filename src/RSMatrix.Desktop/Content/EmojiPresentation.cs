using System.Globalization;

namespace RSMatrix.Desktop.Content;

/// <summary>
/// Finds the parts of a text that should be drawn as color emoji. Text fonts like Inter have their own black and white
/// glyphs for some emoji (⬜, ✅, ⚡), and Avalonia prefers those over the emoji font.
/// </summary>
public static class EmojiPresentation
{
    private const int TextSelector = 0xFE0E;
    private const int EmojiSelector = 0xFE0F;
    private const int Keycap = 0x20E3;

    /// <summary>Characters below U+1F000 that are emoji by default (Emoji_Presentation in Unicode's emoji-data.txt).</summary>
    private static readonly (int First, int Last)[] BmpEmoji =
    [
        (0x231A, 0x231B), (0x23E9, 0x23EC), (0x23F0, 0x23F0), (0x23F3, 0x23F3), (0x25FD, 0x25FE), (0x2614, 0x2615),
        (0x2648, 0x2653), (0x267F, 0x267F), (0x2693, 0x2693), (0x26A1, 0x26A1), (0x26AA, 0x26AB), (0x26BD, 0x26BE),
        (0x26C4, 0x26C5), (0x26CE, 0x26CE), (0x26D4, 0x26D4), (0x26EA, 0x26EA), (0x26F2, 0x26F3), (0x26F5, 0x26F5),
        (0x26FA, 0x26FA), (0x26FD, 0x26FD), (0x2705, 0x2705), (0x270A, 0x270B), (0x2728, 0x2728), (0x274C, 0x274C),
        (0x274E, 0x274E), (0x2753, 0x2755), (0x2757, 0x2757), (0x2795, 0x2797), (0x27B0, 0x27B0), (0x27BF, 0x27BF),
        (0x2B1B, 0x2B1C), (0x2B50, 0x2B50), (0x2B55, 0x2B55),
    ];

    /// <summary>Splits text into pieces that are either all emoji or all regular text.</summary>
    public static IEnumerable<(string Text, bool IsEmoji)> Split(string text)
    {
        var start = 0;
        var startIsEmoji = false;
        var position = 0;
        while (position < text.Length)
        {
            var length = StringInfo.GetNextTextElementLength(text, position);
            var isEmoji = IsEmoji(text.AsSpan(position, length));
            if (isEmoji != startIsEmoji && position > start)
            {
                yield return (text[start..position], startIsEmoji);
                start = position;
            }
            startIsEmoji = isEmoji;
            position += length;
        }
        if (position > start)
            yield return (text[start..position], startIsEmoji);
    }

    public static bool IsSingleEmoji(string text)
        => StringInfo.GetNextTextElementLength(text) == text.Length && IsEmoji(text);

    /// <summary>Whether one user-perceived character, like 👍🏽 or 🏳️‍🌈, is drawn as color emoji.</summary>
    private static bool IsEmoji(ReadOnlySpan<char> textElement)
    {
        var isEmoji = false;
        foreach (var rune in textElement.EnumerateRunes())
        {
            if (rune.Value == TextSelector)
                return false;
            if (rune.Value is EmojiSelector or Keycap || IsEmojiByDefault(rune.Value))
                isEmoji = true;
        }
        return isEmoji;
    }

    /// <summary>
    /// Nearly everything from U+1F000 up to the end of the emoji blocks is emoji. Counting all of it keeps new emoji
    /// working; the few symbols there that aren't emoji fall back to the text font.
    /// </summary>
    private static bool IsEmojiByDefault(int codepoint)
        => codepoint is >= 0x1F000 and <= 0x1FAFF
            || codepoint is >= 0x231A and <= 0x2B55 && BmpEmoji.Any(range => codepoint >= range.First && codepoint <= range.Last);
}
