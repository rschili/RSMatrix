using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Desktop.Views;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

public class TimelineTextSelectionTests
{
    [Test]
    public async Task Backwards_Selection_Uses_Visible_Link_Text_And_Keeps_Code_Indentation()
    {
        var message = Message("<p>See <a href='https://example.org'>this guide</a></p><pre>run\n  next</pre><p>Then finish</p>");
        var range = new TimelineTextRange([message], null, new(message, new(2, 4)), new(message, new(0, 9)));

        await Assert.That(range.Copy()).IsEqualTo("guide\n\nrun\n  next\n\nThen");
    }

    [Test]
    public async Task Inline_Images_Count_As_One_Position_And_Adjacent_Spoiler_Runs_Stay_Hidden()
    {
        var message = Message("<p>🐈 <img src='mxc://example.org/emoji' alt=':cat:' height='24'> <span data-mx-spoiler>one <b>two</b></span> end</p>");
        var range = new TimelineTextRange([message], null, new(message, new(0, 3)), new(message, new(0, 14)));

        await Assert.That(range.Copy()).IsEqualTo(":cat: [spoiler] e");
        await Assert.That(range.Copy(_ => true)).IsEqualTo(":cat: one two e");
        var inside = new TimelineTextRange([message], null, new(message, new(0, 6)), new(message, new(0, 10)));
        await Assert.That(inside.Copy()).IsEqualTo("[spoiler]");
    }

    [Test]
    public async Task Nested_Blocks_And_Table_Cells_Follow_Reading_Order()
    {
        var message = Message("<blockquote><p>note</p></blockquote><ol start='3'><li>one</li><li>two</li></ol>" +
            "<table><tr><th>A</th><th>B</th></tr><tr><td>red</td><td>blue</td></tr></table>");
        var range = new TimelineTextRange([message], null, new(message, new(0, 0)), new(message, new(6, 2)));

        await Assert.That(range.Copy()).IsEqualTo("> note\n\n3. one\n4. two\n\nA\tB\nred\tbl");
    }

    [Test]
    public async Task Thread_Root_And_Reply_Get_Headings_But_Filtered_And_Empty_Excerpts_Do_Not()
    {
        var root = Message("question?");
        var collapsed = Message("secret");
        var hidden = Message("secret");
        collapsed.ApplyFilter(new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("secret")] });
        hidden.ApplyFilter(new MessageFilterSettings { Mode = MessageFilterMode.Hide, Rules = [new("secret")] });
        var reply = Message("answer", "Bob");
        var next = Message("unselected");
        var range = new TimelineTextRange([collapsed, hidden, new UnreadLineViewModel(), reply, next], root,
            new(root, new(0, 4)), new(next, new(0, 0)));

        await Assert.That(range.Copy()).IsEqualTo($"Alice · {root.TimeText}\ntion?\n\nBob · {reply.TimeText}\nanswer");
    }

    [Test]
    public async Task Endpoints_Survive_A_Prepend_But_Not_Removal_Or_An_Edit()
    {
        var first = Message("start");
        var last = Message("end");
        var items = new List<TimelineItemViewModel> { first, last };
        var anchor = new TimelineTextPosition(last, new(0, 2));
        var active = new TimelineTextPosition(first, new(0, 3));
        TimelineTextRange Range() => new(items, null, anchor, active);
        var original = Range().Copy();

        items.Insert(0, Message("older"));
        items.Add(Message("newer"));
        await Assert.That(Range().Copy()).IsEqualTo(original);
        items.Remove(last);
        await Assert.That(Range().Copy()).IsEmpty();
        items.Insert(2, last);
        first.ApplyContent(Message("new text").Displayed);
        await Assert.That(Range().Copy()).IsEmpty();
    }

    private static MessageViewModel Message(string html, string name = "Alice") => new(
        new ChatUser($"@{name.ToLowerInvariant()}:example.org", name), DateTimeOffset.UnixEpoch,
        new DisplayedMessageContent(MessageKind.Text, html, MatrixHtmlParser.Parse(html), MessageEncryptionSource.Unencrypted), isOwn: false);
}
