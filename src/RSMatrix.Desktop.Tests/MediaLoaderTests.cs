using System.Buffers.Binary;
using System.Net;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;
using RSMatrix.Tests;
using SkiaSharp;

namespace RSMatrix.Desktop.Tests;

public class MediaLoaderTests
{
    [Test]
    public async Task ReadDecodableWidth_ReadsTheHeader()
    {
        using var bitmap = new SKBitmap(300, 200);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        await Assert.That(MediaLoader.ReadDecodableWidth(png.ToArray())).IsEqualTo(300);
    }

    [Test]
    public async Task ReadDecodableWidth_RejectsASmallFileThatClaimsAHugeImage()
    {
        using var bitmap = new SKBitmap(1, 1);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var claimsHuge = WithPngSize(png.ToArray(), 30000, 30000);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(MediaLoader.ReadDecodableWidth(claimsHuge)));
        await Assert.That(error!.Message).Contains("30000 × 30000");
    }

    [Test]
    public async Task ImageCache_KeepsTheMostRecentlyUsedImages()
    {
        using var context = new MatrixTestContext();
        using var loader = new MediaLoader(context.Client);
        for (var i = 0; i < MediaLoader.MaxCachedImages; i++)
            await loader.LoadImageAsync(Image(i));
        await loader.LoadImageAsync(Image(0));

        await loader.LoadImageAsync(Image(MediaLoader.MaxCachedImages));
        await loader.LoadImageAsync(Image(0));
        await Assert.That(context.Requests.Count).IsEqualTo(MediaLoader.MaxCachedImages + 1);
        await loader.LoadImageAsync(Image(1));
        await Assert.That(context.Requests.Count).IsEqualTo(MediaLoader.MaxCachedImages + 2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SentImage_ShowsTheServersCopy_OnceItArrives(bool echoBeforeTheSendReturns)
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Receive(Room, chat.Message(Room, "$alice", new ChatUser("@alice:example.org", "Alice"), "Hi", DateTimeOffset.Now));
        var room = chat.Rooms.Single();
        session.RespondOnce("/upload", new { content_uri = ServerUri });
        var response = session.DelayResponse("/send/m.room.message");
        var sending = room.SendFileAsync(new OutgoingFile("cat.png", "image/png", 3, () => new MemoryStream([1, 2, 3]),
            new OutgoingImage(10, 10, null)));
        var sent = room.Timeline.Items.OfType<MessageViewModel>().Last();
        var localUri = ((ImageBlock)sent.Content.Blocks.Single()).Image.MxcUri;
        await chat.Media.LoadImageAsync(new MediaReference(localUri));
        var attachment = Attachment.FromContent(session.Client, MessageKind.Image, new MessageBodyContent
        {
            MsgType = "m.image", Body = "cat.png", Url = ServerUri, Info = new MediaInfoContent { Width = 10, Height = 10 },
        });
        var echo = chat.Message(Room, "$cat", session.CurrentUser, "", DateTimeOffset.Now, Models.MessageKind.Image,
            transactionId: sent.TransactionId, attachment: attachment);

        if (echoBeforeTheSendReturns)
            chat.Receive(Room, echo);
        response.SetResult(DesktopTestContext.Json(new { event_id = "$cat" }));
        await sending;
        if (!echoBeforeTheSendReturns)
            chat.Receive(Room, echo);

        var serverMedia = ((ImageBlock)sent.Content.Blocks.Single()).Image;
        await Assert.That(serverMedia.MxcUri).IsEqualTo(ServerUri);
        await Assert.That(room.Timeline.MessageCount).IsEqualTo(2);
        // The picture moved to the server's URI and isn't downloaded again; the local file is gone.
        await chat.Media.LoadImageAsync(serverMedia);
        await Assert.That(session.Context.Requests.Where(r => r.Path.Contains("/example.org/cat"))).IsEmpty();
        await Assert.That(chat.Media.HandOverLocalFile(localUri, "mxc://example.org/other")).IsFalse();
    }

    [Test]
    public async Task Avatar_IsKeptOnDisk_AndLoadsFromThereInTheNextRun()
    {
        var directory = NewDirectory();
        try
        {
            using var context = Serving(Png);
            using (var loader = new MediaLoader(context.Client, new AvatarCache(directory)))
                await loader.LoadAvatarAsync(AvatarUri);
            using (var loader = new MediaLoader(context.Client, new AvatarCache(directory)))
                await loader.LoadAvatarAsync(AvatarUri);

            await Assert.That(context.Requests.Single().Path).Contains("method=crop");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Avatar_ThatCantBeRead_IsDownloadedAgain_AndNotKept()
    {
        var directory = NewDirectory();
        try
        {
            var cache = new AvatarCache(directory);
            cache.Write(AvatarUri, [1, 2, 3]);
            using var context = Serving(Png);
            using (var loader = new MediaLoader(context.Client, cache))
                await loader.LoadAvatarAsync(AvatarUri);
            await Assert.That(cache.TryRead(AvatarUri)).IsEquivalentTo(Png);

            using var broken = Serving([4, 5, 6]);
            using (var loader = new MediaLoader(broken.Client, cache))
                await loader.LoadAvatarAsync("mxc://example.org/broken");
            await Assert.That(cache.TryRead("mxc://example.org/broken")).IsNull();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task AvatarCache_DeletesFilesUnusedForAMonth()
    {
        var directory = NewDirectory();
        try
        {
            var cache = new AvatarCache(directory);
            cache.Write("mxc://example.org/old", [1]);
            cache.Write("mxc://example.org/recent", [2]);
            foreach (var file in Directory.GetFiles(directory))
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow - AvatarCache.MaxUnusedAge - TimeSpan.FromDays(1));
            // Reading counts as a use.
            cache.TryRead("mxc://example.org/recent");

            cache.DeleteUnused();

            await Assert.That(cache.TryRead("mxc://example.org/old")).IsNull();
            await Assert.That(cache.TryRead("mxc://example.org/recent")).IsNotNull();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RemoveLocalFile_WhileLoadIsInFlight_CancelsResultWithoutLeaking()
    {
        using var context = new MatrixTestContext();
        using var loader = new MediaLoader(context.Client);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localUri = loader.AddLocalFile(() => new IncompleteStream(Png, releaseRead.Task, readStarted));

        var loadTask = loader.LoadImageAsync(new MediaReference(localUri));
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        loader.RemoveLocalFile(localUri);
        releaseRead.SetResult();

        var bitmap = await loadTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(bitmap).IsNull();
    }

    [Test]
    public async Task MissingThumbnail_OnlyImagesFallBackToTheFullFile()
    {
        using var context = new MatrixTestContext
        {
            Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Not found"}""", HttpStatusCode.NotFound)),
        };
        using var loader = new MediaLoader(context.Client);
        var video = new MediaReference("mxc://example.org/video");
        await loader.LoadThumbnailAsync(video);
        await loader.LoadThumbnailAsync(video);
        await Assert.That(context.Requests.Single().Path).Contains("/thumbnail/example.org/video");

        await loader.LoadImageAsync(Image(1));
        await Assert.That(context.Requests[1].Path).Contains("/thumbnail/example.org/1");
        await Assert.That(context.Requests[2].Path).EndsWith("/download/example.org/1");
    }

    [Test]
    public async Task DownloadToTempAsync_CachesForTheSession_AndCleansUpOnDispose()
    {
        var tempDirectory = NewDirectory();
        byte[] content = [10, 20, 30, 40];
        using var context = Serving(content);
        var attachment = Attachment.FromContent(context.Client, MessageKind.Video, new MessageBodyContent
        {
            MsgType = "m.video", Body = "clip.mp4", Url = "mxc://example.org/clip",
        });
        var media = new MediaReference(attachment!, "$clip");
        using (var loader = new MediaLoader(context.Client, tempDirectory: tempDirectory))
        {
            await Assert.That(loader.TryGetTempFile(media, "clip.mp4", "video/mp4")).IsNull();

            var path = await loader.DownloadToTempAsync(media, "clip.mp4", "video/mp4", new Progress<long>(), CancellationToken.None);
            var second = await loader.DownloadToTempAsync(media, "clip.mp4", "video/mp4", new Progress<long>(), CancellationToken.None);

            await Assert.That(second).IsEqualTo(path);
            await Assert.That(loader.TryGetTempFile(media, "clip.mp4", "video/mp4")).IsEqualTo(path);
            await Assert.That(context.Requests.Count).IsEqualTo(1);
            await Assert.That(await File.ReadAllBytesAsync(path)).IsEquivalentTo(content);
        }

        await Assert.That(Directory.Exists(tempDirectory)).IsFalse();
    }

    [Test]
    public async Task DownloadToTempAsync_DeletesPartialFile_WhenDownloadFails()
    {
        var tempDirectory = NewDirectory();
        using var context = new MatrixTestContext();
        using var loader = new MediaLoader(context.Client, tempDirectory: tempDirectory);
        var localUri = loader.AddLocalFile(() => new IncompleteStream([1, 2, 3], Task.FromException(new InvalidDataException())));
        var media = new MediaReference(localUri);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            loader.DownloadToTempAsync(media, "bad.mp4", "video/mp4", new Progress<long>(), CancellationToken.None));

        await Assert.That(Directory.GetFiles(tempDirectory, "*", SearchOption.AllDirectories)).IsEmpty();
    }

    [Test]
    public async Task DownloadToTempAsync_RejectsUnsupportedVideoFormat_WithoutDownloading()
    {
        var tempDirectory = NewDirectory();
        using var context = new MatrixTestContext();
        var media = new MediaReference("mxc://example.org/evil");
        using var loader = new MediaLoader(context.Client, tempDirectory: tempDirectory);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            loader.DownloadToTempAsync(media, "holiday.mp4.exe", "application/octet-stream", new Progress<long>(), CancellationToken.None));

        await Assert.That(loader.TryGetTempFile(media, "holiday.mp4.exe", "application/octet-stream")).IsNull();
        await Assert.That(context.Requests).IsEmpty();
        await Assert.That(Directory.Exists(tempDirectory)).IsFalse();
    }

    private sealed class IncompleteStream(byte[] data, Task finish, TaskCompletionSource? copied = null) : MemoryStream(data)
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
            copied?.SetResult();
            await finish.WaitAsync(cancellationToken);
        }
    }

    private const string AvatarUri = "mxc://example.org/avatar";

    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), $"rsmatrix-avatars-{Guid.NewGuid():N}");

    private static MatrixTestContext Serving(byte[] content) => new()
    {
        Send = (_, _) => Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(content) }),
    };

    private static readonly byte[] Png = CreatePng();

    private static byte[] CreatePng()
    {
        using var bitmap = new SKBitmap(2, 2);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private const string ServerUri = "mxc://example.org/cat";
    private static readonly TestRoom Room = new("!room:example.org", "Room");

    private static MediaReference Image(int number) => new($"mxc://example.org/{number}");

    /// <summary>Writes another size into the PNG's header and fixes the header's checksum. The pixel data stays as it is.</summary>
    private static byte[] WithPngSize(byte[] png, int width, int height)
    {
        // Signature (8 bytes), then the IHDR chunk: length (4), type (4), width (4), height (4), 5 more bytes, CRC (4).
        var result = (byte[])png.Clone();
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(20), height);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(29), Crc32(result.AsSpan(12, 17)));
        return result;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
