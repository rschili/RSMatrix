using System.Globalization;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Controls;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class VideoViewTests
{
    [Test]
    [Arguments(0, "0:00")]
    [Arguments(5, "0:05")]
    [Arguments(74, "1:14")]
    [Arguments(3665, "1:01:05")]
    public async Task FormatDuration_FormatsShortAndLongVideos(int seconds, string expected)
        => await Assert.That(VideoView.FormatDuration(TimeSpan.FromSeconds(seconds))).IsEqualTo(expected);

    [Test]
    public async Task FormatDuration_RoundsSubSecondDurations()
        => await Assert.That(VideoView.FormatDuration(TimeSpan.FromMilliseconds(59_600))).IsEqualTo("1:00");

    [Test]
    public async Task FormatMetadata_IncludesDurationOnlyWhenAsked()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            var duration = TimeSpan.FromSeconds(14);
            await Assert.That(VideoView.FormatMetadata(duration, 13 * 1024 * 1024, includeDuration: true)).IsEqualTo("0:14 · 13 MB");
            await Assert.That(VideoView.FormatMetadata(duration, 13 * 1024 * 1024, includeDuration: false)).IsEqualTo("13 MB");
            await Assert.That(VideoView.FormatMetadata(duration, null, includeDuration: true)).IsEqualTo("0:14");
            await Assert.That(VideoView.FormatMetadata(duration, null, includeDuration: false)).IsNull();
            await Assert.That(VideoView.FormatMetadata(TimeSpan.Zero, 2048, includeDuration: true)).IsEqualTo("2 KB");
            await Assert.That(VideoView.FormatMetadata(null, null, includeDuration: true)).IsNull();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Test]
    [Arguments("clip.mp4", "video/mp4", "clip.mp4")]
    [Arguments("clip.mkv", "video/mp4", "clip.mkv")]
    [Arguments("clip", "video/mp4", "clip.mp4")]
    [Arguments("clip", "video/mp4; codecs=\"avc1.42E01E\"", "clip.mp4")]
    [Arguments("clip", "video/quicktime", "clip.mov")]
    [Arguments("../../clip", "video/webm", "clip.webm")]
    [Arguments("clip", "application/octet-stream", "clip")]
    public async Task TempFileName_AddsExtensionFromMimeTypeOnlyWhenMissing(string fileName, string mimeType, string expected)
        => await Assert.That(MediaLoader.ToTempFileName(fileName, mimeType)).IsEqualTo(expected);

    [Test]
    public async Task VideoMessage_IsNotEditable_AndShowsVideoInPreviews()
    {
        var session = new TestChatSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var roomInfo = new ChatRoomInfo("!room:example.org", "Room", IsEncrypted: false, IsDirect: false);
        var video = new VideoBlock("mxc://example.org/wildcam", "wildcam.mp4", 13 * 1024 * 1024, 1920, 1080, TimeSpan.FromSeconds(14), "video/mp4");
        var message = new ChatMessage(roomInfo.RoomId, "$video1", session.CurrentUser, DateTimeOffset.Now, ChatMessageKind.Video,
            "wildcam.mp4", new MessageDocument([video]), IsEncrypted: false);

        chat.Apply(new MessageReceived(roomInfo, message));

        var room = chat.Rooms.Single();
        var item = room.Timeline.Items.OfType<MessageViewModel>().Single();
        await Assert.That(item.CanEdit).IsFalse();
        await Assert.That(item.PreviewText).IsEqualTo("Video");
        await Assert.That(room.LastMessagePreview).IsEqualTo("You: Video");
    }
}
