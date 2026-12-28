using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.Tests;

public class MessageFormatterTests
{
    [Test]
    [Arguments("hey  there\njust checking\n\nback later")]
    [Arguments("<b>not HTML</b> &amp;")]
    [Arguments("https://example.org/one/_two_/three?x=1&y=2")]
    [Arguments("*")]
    [Arguments("-")]
    [Arguments("1.")]
    [Arguments(">")]
    [Arguments("#")]
    [Arguments("C:\\Users\\me")]
    public async Task Plain_Chat_Stays_Plain(string text)
    {
        var message = MessageFormatter.Format(text, []);
        await Assert.That(message.Html).IsNull();
        await Assert.That(message.Body).IsEqualTo(text);
    }

    [Test]
    [Arguments("\\*literal\\*", "*literal*")]
    [Arguments("1\\. not a list", "1. not a list")]
    public async Task Escaped_Markdown_Shows_Without_Backslashes(string text, string shown)
    {
        var message = MessageFormatter.Format(text, []);
        await Assert.That(message.Body).IsEqualTo(text);
        await Assert.That(message.Html).IsEqualTo($"<p>{shown}</p>");
        await Assert.That(message.Document.ToPreview()).IsEqualTo(shown);
    }

    [Test]
    public async Task Matching_Backticks_On_One_Line_Are_Inline_Code()
    {
        var message = MessageFormatter.Format("```https://example.org  *literal*```", []);
        var paragraph = (ParagraphBlock)message.Document.Blocks.Single();
        await Assert.That(paragraph.Inlines.Single()).IsEqualTo(new TextInline("https://example.org  *literal*", InlineStyle.Code));
    }

    [Test]
    public async Task Formats_Chat_Lines_And_Leaves_Bare_Urls_Clickable()
    {
        var message = MessageFormatter.Format("**one _two_**\r\n~~three~~ https://example.org/one/_two_/three", []);
        await Assert.That(message.Html).Contains("<strong>one <em>two</em></strong><br>");
        await Assert.That(message.Html).Contains("<del>three</del>");
        var paragraph = (ParagraphBlock)message.Document.Blocks.Single();
        await Assert.That(paragraph.Inlines.OfType<TextInline>().Last().Link).IsEqualTo("https://example.org/one/_two_/three");
    }

    [Test]
    public async Task Headings_Quotes_And_Lists_Keep_Their_Structure()
    {
        var message = MessageFormatter.Format("## Tasks\n\n> Before lunch\n\n3. **Cook**\n4. Serve\n\n- Enjoy!", []);
        await Assert.That(message.Document.Blocks is [HeadingBlock { Level: 2 }, QuoteBlock, ListBlock { Start: 3, Items.Count: 2 }, ListBlock { IsOrdered: false }]).IsTrue();
    }

    [Test]
    public async Task Only_Allowed_Links_Are_Active_And_Images_Are_Descriptions()
    {
        var message = MessageFormatter.Format("""
            [go](https://example.org "title") [file](file:///test) [relative](/example)
            [script](javascript:alert) <javascript:alert> ![picture](https://example.org/track.png)
            <img src="https://example.org/track.png"> <script>bad</script>
            """, []);
        await Assert.That(message.Html).Contains("<a href=\"https://example.org\">go</a> file relative");
        await Assert.That(message.Html).Contains("script javascript:alert picture");
        await Assert.That(message.Html).Contains("&lt;img");
        await Assert.That(message.Html).Contains("&lt;script&gt;bad&lt;/script&gt;");
        await Assert.That(message.Html).DoesNotContain("<img");
    }

    [Test]
    public async Task Selected_Names_Are_Literal_And_Only_Notify_Outside_Code()
    {
        const string name = "**A** <B> & `C`";
        const string text = $"Hi **{name}** `Bob`\n\n```\nEve\n```";
        var message = MessageFormatter.Format(text, [new(5, name.Length, "@a:example.org"),
            new(text.IndexOf("Bob", StringComparison.Ordinal), 3, "@bob:example.org"),
            new(text.IndexOf("Eve", StringComparison.Ordinal), 3, "@eve:example.org")]);
        await Assert.That(message.Html).Contains("<strong><a href=\"https://matrix.to/#/@a:example.org\">**A** &lt;B&gt; &amp; `C`</a></strong>");
        await Assert.That(message.Html).Contains("<code>Bob</code>");
        await Assert.That(message.Document.Blocks.Last()).IsEqualTo(new CodeBlock("Eve", null));
        await Assert.That(message.UserIds.Single().Full).IsEqualTo("@a:example.org");
    }

    [Test]
    public async Task Fence_Info_Only_Adds_A_Language_Class()
    {
        var message = MessageFormatter.Format("```csharp&#32;other more info\ntext\n```", []);
        await Assert.That(message.Html).Contains("<code class=\"language-csharp\">");

        var blankLanguage = MessageFormatter.Format("```&#32;csharp\ntext\n```", []);
        await Assert.That(blankLanguage.Html).Contains("<pre><code>text\n</code></pre>");
    }

    [Test]
    public async Task Www_Auto_Links_Use_Https()
    {
        var message = MessageFormatter.Format("**see** www.example.org", []);
        await Assert.That(message.Html).Contains("<a href=\"https://www.example.org\">www.example.org</a>");
    }

    [Test]
    public async Task Deeply_Nested_Quotes_Still_Send_As_Text()
    {
        var message = MessageFormatter.Format(new string('>', 200) + " hello", []);
        await Assert.That(message.Html).IsNull();
    }

    [Test]
    public async Task Code_Samples_Keep_Their_Language_And_Indentation()
    {
        const string text = """
            Try `dotnet run` and look for **this**:

            ```csharp
            if (count < 3)
                Console.WriteLine("A & B");
            ```
            """;
        var message = MessageFormatter.Format(text, []);

        await Assert.That(message.Html).Contains("<code>dotnet run</code>");
        await Assert.That(message.Html).Contains("<strong>this</strong>");
        await Assert.That(message.Html).Contains("<pre><code class=\"language-csharp\">if (count &lt; 3)");
        await Assert.That(message.Document.Blocks.Last()).IsEqualTo(new CodeBlock("if (count < 3)\n    Console.WriteLine(\"A & B\");", "csharp"));
    }
}
