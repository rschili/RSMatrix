using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.Tests;

public class EmojiPresentationTests
{
    [Test]
    public async Task Emoji_And_Text_Are_Split_Apart()
    {
        var pieces = EmojiPresentation.Split("Wordle\n⬜🟨⬜\nok ✅").ToList();

        await Assert.That(pieces).IsEquivalentTo(new List<(string, bool)>
        {
            ("Wordle\n", false), ("⬜🟨⬜", true), ("\nok ", false), ("✅", true),
        });
    }

    [Test]
    [Arguments("❤️")] // text symbol asking for emoji
    [Arguments("1️⃣")] // keycap
    [Arguments("👍🏽")] // skin tone
    [Arguments("🏳️‍🌈")] // joined sequence
    [Arguments("🇩🇪")] // flag
    public async Task Emoji_Sequences_Stay_Whole(string emoji)
    {
        await Assert.That(EmojiPresentation.Split(emoji).Single()).IsEqualTo((emoji, true));
    }

    [Test]
    [Arguments("❤")] // text by default
    [Arguments("⬜︎")] // emoji asking for text
    [Arguments("© 2024 #1 → ok")]
    public async Task Text_Symbols_Stay_Text(string text)
    {
        await Assert.That(EmojiPresentation.Split(text).Single()).IsEqualTo((text, false));
    }
}
