using System.Globalization;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Controls;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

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
    [Arguments("clip.MP4", "application/octet-stream", "clip.MP4")]
    [Arguments("clip", "video/mp4", "clip.mp4")]
    [Arguments("clip", "video/mp4; codecs=\"avc1.42E01E\"", "clip.mp4")]
    [Arguments("clip", "video/quicktime", "clip.mov")]
    [Arguments("../../clip", "video/webm", "clip.webm")]
    [Arguments("holiday.mp4.exe", "video/mp4", "holiday.mp4")]
    [Arguments("holiday.mov.exe", "video/mp4", "holiday.mov.mp4")]
    [Arguments("payload.bat", "video/webm", "payload.webm")]
    [Arguments("payload.desktop", "video/mp4", "payload.mp4")]
    [Arguments("clip.mp4. .", null, "clip.mp4")]
    [Arguments("holiday.mp4.exe", "application/octet-stream", null)]
    [Arguments("holiday.mp4.exe", null, null)]
    [Arguments("payload.exe. .", "application/octet-stream", null)]
    [Arguments("clip", "application/octet-stream", null)]
    [Arguments("clip", null, null)]
    public async Task TempFileName_AllowsOnlyKnownVideoExtensions(string fileName, string? mimeType, string? expected)
        => await Assert.That(MediaLoader.ToTempFileName(fileName, mimeType)).IsEqualTo(expected);

    [Test]
    public async Task VideoMessage_IsNotEditable_AndShowsVideoInPreviews()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var roomInfo = new TestRoom("!room:example.org", "Room");
        var attachment = Attachment.FromContent(session.Context.Client, MessageKind.Video, new MessageBodyContent
        {
            MsgType = "m.video", Body = "wildcam.mp4", Url = "mxc://example.org/wildcam",
            Info = new MediaInfoContent { MimeType = "video/mp4", Size = 13 * 1024 * 1024, Width = 1920, Height = 1080, Duration = 14_000 },
        });
        chat.Receive(roomInfo, chat.Message(roomInfo, "$video1", session.CurrentUser, "wildcam.mp4", DateTimeOffset.Now,
            Models.MessageKind.Video, attachment: attachment));

        var room = chat.Rooms.Single();
        var item = room.Timeline.Items.OfType<MessageViewModel>().Single();
        await Assert.That(item.CanEdit).IsFalse();
        await Assert.That(item.PreviewText).IsEqualTo("Video");
        await Assert.That(room.LastMessagePreview).IsEqualTo("You: Video");
    }
}
