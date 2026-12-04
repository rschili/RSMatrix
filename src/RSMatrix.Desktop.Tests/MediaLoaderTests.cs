using System.Buffers.Binary;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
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
        chat.Apply(new MessageReceived(Room, new ChatMessage(Room.RoomId, "$alice", new ChatUser("@alice:example.org", "Alice"),
            DateTimeOffset.Now, ChatMessageKind.Text, "Hi", PlainTextParser.Parse("Hi"), IsEncrypted: false)));
        var room = chat.Rooms.Single();
        var sending = room.SendFileAsync(new OutgoingFile("cat.png", "image/png", 3, () => new MemoryStream([1, 2, 3]),
            new OutgoingImage(10, 10, null)));
        var sent = room.Timeline.Items.OfType<MessageViewModel>().Last();
        var localUri = ((ImageBlock)sent.Content.Blocks.Single()).Image.MxcUri;
        await chat.Media.LoadImageAsync(new MediaReference(localUri));
        var echo = new ChatMessage(Room.RoomId, "$cat", session.CurrentUser, DateTimeOffset.Now, ChatMessageKind.Image, "",
            new MessageDocument([new ImageBlock(new MediaReference(ServerUri, "cat.png", 10, 10))]), IsEncrypted: false,
            TransactionId: sent.TransactionId);

        if (echoBeforeTheSendReturns)
            chat.Apply(new MessageReceived(Room, echo));
        session.Sent.SetResult("$cat");
        await sending;
        if (!echoBeforeTheSendReturns)
            chat.Apply(new MessageReceived(Room, echo));

        await Assert.That(((ImageBlock)sent.Content.Blocks.Single()).Image.MxcUri).IsEqualTo(ServerUri);
        await Assert.That(room.Timeline.MessageCount).IsEqualTo(2);
        // The picture moved to the server's URI and isn't downloaded again; the local file is gone.
        await chat.Media.LoadImageAsync(new MediaReference(ServerUri));
        await Assert.That(session.Thumbnails).IsEqualTo(0);
        await Assert.That(chat.Media.HandOverLocalFile(localUri, "mxc://example.org/other")).IsFalse();
    }

    private const string ServerUri = "mxc://example.org/cat";
    private static readonly ChatRoomInfo Room = new("!room:example.org", "Room", IsEncrypted: false, IsDirect: false);

    private static MediaReference Image(int number) => new($"mxc://example.org/{number}");

    /// <summary>Counts thumbnail downloads, which find nothing. A sent file waits for <see cref="Sent"/>.</summary>
    private sealed class MediaSession : TestChatSession
    {
        public int Thumbnails { get; private set; }
        public TaskCompletionSource<string> Sent { get; } = new();

        public override Task<byte[]?> DownloadThumbnailAsync(string mxcUri, int width, int height, bool crop,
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
