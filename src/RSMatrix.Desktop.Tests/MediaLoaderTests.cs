using System.Buffers.Binary;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;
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
        var session = new MediaSession();
        using var loader = new MediaLoader(session);
        for (var i = 0; i < MediaLoader.MaxCachedImages; i++)
            await loader.LoadImageAsync(Image(i));
        await loader.LoadImageAsync(Image(0));

        await loader.LoadImageAsync(Image(MediaLoader.MaxCachedImages));
        await Assert.That(session.Thumbnails).IsEqualTo(MediaLoader.MaxCachedImages + 1);

        await loader.LoadImageAsync(Image(0));
        await Assert.That(session.Thumbnails).IsEqualTo(MediaLoader.MaxCachedImages + 1);
        await loader.LoadImageAsync(Image(1));
        await Assert.That(session.Thumbnails).IsEqualTo(MediaLoader.MaxCachedImages + 2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SentImage_ShowsTheServersCopy_OnceItArrives(bool echoBeforeTheSendReturns)
    {
        var session = new MediaSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Receive(Room, chat.Message(Room, "$alice", new ChatUser("@alice:example.org", "Alice"), "Hi", DateTimeOffset.Now));
        var room = chat.Rooms.Single();
        var sending = room.SendFileAsync(new OutgoingFile("cat.png", "image/png", 3, () => new MemoryStream([1, 2, 3]),
            new OutgoingImage(10, 10, null)));
        var sent = room.Timeline.Items.OfType<MessageViewModel>().Last();
        var localUri = ((ImageBlock)sent.Content.Blocks.Single()).Image.MxcUri;
        await chat.Media.LoadImageAsync(new MediaReference(localUri));
        var attachment = Attachment.FromContent(session.Context.Client, MessageKind.Image, new MessageBodyContent
        {
            MsgType = "m.image", Body = "cat.png", Url = ServerUri, Info = new MediaInfoContent { Width = 10, Height = 10 },
        });
        var echo = chat.Message(Room, "$cat", session.CurrentUser, "", DateTimeOffset.Now, Models.MessageKind.Image,
            transactionId: sent.TransactionId, attachment: attachment);

        if (echoBeforeTheSendReturns)
            chat.Receive(Room, echo);
        session.Sent.SetResult("$cat");
        await sending;
        if (!echoBeforeTheSendReturns)
            chat.Receive(Room, echo);

        var serverMedia = ((ImageBlock)sent.Content.Blocks.Single()).Image;
        await Assert.That(serverMedia.MxcUri).IsEqualTo(ServerUri);
        await Assert.That(room.Timeline.MessageCount).IsEqualTo(2);
        // The picture moved to the server's URI and isn't downloaded again; the local file is gone.
        await chat.Media.LoadImageAsync(serverMedia);
        await Assert.That(session.Thumbnails).IsEqualTo(0);
        await Assert.That(chat.Media.HandOverLocalFile(localUri, "mxc://example.org/other")).IsFalse();
    }

    [Test]
    public async Task Avatar_IsKeptOnDisk_AndLoadsFromThereInTheNextRun()
    {
        var directory = NewDirectory();
        try
        {
            var session = new AvatarSession();
            using (var loader = new MediaLoader(session, new AvatarCache(directory)))
                await loader.LoadAvatarAsync(AvatarUri);
            using (var loader = new MediaLoader(session, new AvatarCache(directory)))
                await loader.LoadAvatarAsync(AvatarUri);

            await Assert.That(session.Thumbnails).IsEqualTo(1);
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
            var session = new AvatarSession();
            using (var loader = new MediaLoader(session, cache))
                await loader.LoadAvatarAsync(AvatarUri);
            await Assert.That(session.Thumbnails).IsEqualTo(1);
            await Assert.That(cache.TryRead(AvatarUri)).IsEquivalentTo(AvatarSession.Png);

            var broken = new AvatarSession { Content = [4, 5, 6] };
            using (var loader = new MediaLoader(broken, cache))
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
        var session = new MediaSession();
        using var loader = new MediaLoader(session);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localUri = loader.AddLocalFile(() => new BlockingStream(AvatarSession.Png, readStarted, releaseRead));

        var loadTask = loader.LoadImageAsync(new MediaReference(localUri));
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        loader.RemoveLocalFile(localUri);
        releaseRead.SetResult();

        var bitmap = await loadTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(bitmap).IsNull();
    }

    [Test]
    public async Task LoadThumbnailAsync_DoesNotDownloadFullFile_WhenNoThumbnailExists()
    {
        var session = new VideoMediaSession();
        var media = new MediaReference("mxc://example.org/video");
        using var loader = new MediaLoader(session);

        var first = await loader.LoadThumbnailAsync(media);
        var second = await loader.LoadThumbnailAsync(media);

        await Assert.That(first).IsNull();
        await Assert.That(second).IsNull();
        await Assert.That(session.Thumbnails).IsEqualTo(1);
        await Assert.That(session.FullDownloads).IsEqualTo(0);
    }

    [Test]
    public async Task DownloadToTempAsync_CachesForTheSession_AndCleansUpOnDispose()
    {
        var tempDirectory = NewDirectory();
        var session = new VideoMediaSession { FileBytes = [10, 20, 30, 40] };
        string path;
        var media = new MediaReference("mxc://example.org/clip");
        using (var loader = new MediaLoader(session, tempDirectory: tempDirectory))
        {
            await Assert.That(loader.TryGetTempFile(media, "clip.mp4", "video/mp4")).IsNull();

            var reported = new List<long>();
            path = await loader.DownloadToTempAsync(media, "clip.mp4", "video/mp4",
                new Progress<long>(reported.Add), CancellationToken.None);
            var second = await loader.DownloadToTempAsync(media, "clip.mp4", "video/mp4",
                new Progress<long>(_ => { }), CancellationToken.None);

            await Assert.That(second).IsEqualTo(path);
            await Assert.That(loader.TryGetTempFile(media, "clip.mp4", "video/mp4")).IsEqualTo(path);
            await Assert.That(session.StreamDownloads).IsEqualTo(1);
            await Assert.That(await File.ReadAllBytesAsync(path)).IsEquivalentTo(session.FileBytes);
        }

        await Assert.That(Directory.Exists(tempDirectory)).IsFalse();
    }

    [Test]
    public async Task DownloadToTempAsync_DeletesPartialFile_WhenDownloadFails()
    {
        var tempDirectory = NewDirectory();
        try
        {
            var session = new VideoMediaSession { FailStreamDownload = true };
            var media = new MediaReference("mxc://example.org/bad");
            using var loader = new MediaLoader(session, tempDirectory: tempDirectory);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                loader.DownloadToTempAsync(media, "bad.mp4", "video/mp4",
                    new Progress<long>(_ => { }), CancellationToken.None));

            await Assert.That(loader.TryGetTempFile(media, "bad.mp4", "video/mp4")).IsNull();
            var remainingFiles = Directory.Exists(tempDirectory) ? Directory.GetFiles(tempDirectory, "*", SearchOption.AllDirectories) : [];
            await Assert.That(remainingFiles).IsEmpty();
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Test]
    public async Task DownloadToTempAsync_RejectsUnsupportedVideoFormat_WithoutDownloading()
    {
        var tempDirectory = NewDirectory();
        var session = new VideoMediaSession();
        var media = new MediaReference("mxc://example.org/evil");
        using var loader = new MediaLoader(session, tempDirectory: tempDirectory);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            loader.DownloadToTempAsync(media, "holiday.mp4.exe", "application/octet-stream",
                new Progress<long>(_ => { }), CancellationToken.None));

        await Assert.That(loader.TryGetTempFile(media, "holiday.mp4.exe", "application/octet-stream")).IsNull();
        await Assert.That(session.StreamDownloads).IsEqualTo(0);
        await Assert.That(Directory.Exists(tempDirectory)).IsFalse();
    }

    private sealed class VideoMediaSession : TestChatSession
    {
        public int Thumbnails { get; private set; }
        public int FullDownloads { get; private set; }
        public int StreamDownloads { get; private set; }
        public byte[] FileBytes { get; init; } = [1, 2, 3];
        public bool FailStreamDownload { get; init; }

        public override Task<byte[]?> DownloadThumbnailAsync(MediaReference media, int width, int height, bool crop, CancellationToken cancellationToken)
        {
            Thumbnails++;
            return Task.FromResult<byte[]?>(null);
        }

        public override Task<byte[]?> DownloadMediaAsync(MediaReference media, CancellationToken cancellationToken)
        {
            FullDownloads++;
            return Task.FromResult<byte[]?>(FileBytes);
        }

        public override async Task DownloadMediaAsync(MediaReference media, Stream destination, CancellationToken cancellationToken)
        {
            StreamDownloads++;
            await destination.WriteAsync(FileBytes, cancellationToken);
            if (FailStreamDownload)
                throw new InvalidDataException("Hash mismatch.");
        }
    }

    private sealed class BlockingStream(byte[] data, TaskCompletionSource started, TaskCompletionSource release) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return await _inner.ReadAsync(buffer, cancellationToken);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private const string AvatarUri = "mxc://example.org/avatar";

    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), $"rsmatrix-avatars-{Guid.NewGuid():N}");

    /// <summary>Counts thumbnail downloads, which return <see cref="Content"/>.</summary>
    private sealed class AvatarSession : TestChatSession
    {
        public static readonly byte[] Png = CreatePng();

        public int Thumbnails { get; private set; }
        public byte[] Content { get; init; } = Png;

        public override Task<byte[]?> DownloadThumbnailAsync(MediaReference media, int width, int height, bool crop,
            CancellationToken cancellationToken)
        {
            Thumbnails++;
            return Task.FromResult<byte[]?>(Content);
        }

        private static byte[] CreatePng()
        {
            using var bitmap = new SKBitmap(2, 2);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return png.ToArray();
        }
    }

    private const string ServerUri = "mxc://example.org/cat";
    private static readonly TestRoom Room = new("!room:example.org", "Room");

    private static MediaReference Image(int number) => new($"mxc://example.org/{number}");

    /// <summary>Counts thumbnail downloads, which find nothing. A sent file waits for <see cref="Sent"/>.</summary>
    private sealed class MediaSession : TestChatSession
    {
        public int Thumbnails { get; private set; }
        public TaskCompletionSource<string> Sent { get; } = new();

        public override Task<byte[]?> DownloadThumbnailAsync(MediaReference media, int width, int height, bool crop,
            CancellationToken cancellationToken)
        {
            Thumbnails++;
            return Task.FromResult<byte[]?>(null);
        }

        public override Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
            string transactionId, CancellationToken cancellationToken) => Sent.Task;
    }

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
