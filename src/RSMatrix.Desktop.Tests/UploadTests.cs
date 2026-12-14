using System.Buffers.Binary;
using System.Text;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using SkiaSharp;

namespace RSMatrix.Desktop.Tests;

public class UploadTests
{
    /// <summary>An image with a red left half and a blue right half, or with a transparent right half.</summary>
    private static byte[] TwoColorImage(int width, int height, SKEncodedImageFormat format, bool transparent = false)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Red);
            using var paint = new SKPaint { Color = transparent ? SKColors.Transparent : SKColors.Blue, BlendMode = SKBlendMode.Src };
            canvas.DrawRect(width / 2, 0, width - width / 2, height, paint);
        }
        using var data = bitmap.Encode(format, 90);
        return data.ToArray();
    }

    /// <summary>Random pixels, which compress badly: a PNG of a few megabytes.</summary>
    private static byte[] NoiseImage(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        var pixels = bitmap.GetPixelSpan();
        Random.Shared.NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Puts an EXIF block with the given orientation right after the JPEG's start marker.</summary>
    private static byte[] WithExifOrientation(byte[] jpeg, ushort orientation)
    {
        byte[] tiff =
        [
            (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, // little endian, first directory at offset 8
            1, 0, // one entry
            0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, (byte)(orientation >> 8), 0, 0, // orientation, SHORT, 1 value
            0, 0, 0, 0, // no next directory
        ];
        byte[] exif = [.. "Exif\0\0"u8, .. tiff];
        var length = exif.Length + 2;
        return [jpeg[0], jpeg[1], 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. exif, .. jpeg[2..]];
    }

    private static SKColor PixelAt(EncodedImage image, int x, int y)
    {
        using var bitmap = SKBitmap.Decode(image.Content);
        return bitmap.GetPixel(x, y);
    }

    [Test]
    public async Task Shrink_ScalesDown_AndMakesJpegOfOpaqueImages()
    {
        var shrunk = ImageShrinker.Shrink(TwoColorImage(3000, 1000, SKEncodedImageFormat.Png), 2048, 2048);

        await Assert.That(shrunk.MimeType).IsEqualTo("image/jpeg");
        await Assert.That((shrunk.Width, shrunk.Height)).IsEqualTo((2048, 683));
        await Assert.That(PixelAt(shrunk, 10, 300).Red).IsGreaterThan((byte)200);
        await Assert.That(PixelAt(shrunk, 2040, 300).Blue).IsGreaterThan((byte)200);
    }

    [Test]
    public async Task Shrink_RejectsHugeDimensionsBeforeDecoding()
    {
        var png = TwoColorImage(1, 1, SKEncodedImageFormat.Png);
        var claimsHuge = (byte[])png.Clone();
        BinaryPrimitives.WriteInt32BigEndian(claimsHuge.AsSpan(16), 30_000);
        BinaryPrimitives.WriteInt32BigEndian(claimsHuge.AsSpan(20), 30_000);
        // Update IHDR CRC so Skia accepts the header.
        var crc = 0xFFFFFFFFu;
        foreach (var b in claimsHuge.AsSpan(12, 17))
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(claimsHuge.AsSpan(29), ~crc);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(ImageShrinker.Shrink(claimsHuge, 1000, 1000)));
        await Assert.That(error!.Message).Contains("30000 × 30000");
    }

    [Test]
    public async Task Shrink_KeepsTransparentImagesPng_AndNeverEnlarges()
    {
        var shrunk = ImageShrinker.Shrink(TwoColorImage(300, 200, SKEncodedImageFormat.Png, transparent: true), 2048, 2048);

        await Assert.That(shrunk.MimeType).IsEqualTo("image/png");
        await Assert.That((shrunk.Width, shrunk.Height)).IsEqualTo((300, 200));
        await Assert.That(PixelAt(shrunk, 290, 100).Alpha).IsEqualTo((byte)0);
    }

    [Test]
    [Arguments((ushort)6, "top")]    // turned clockwise: the stored left half shows on top
    [Arguments((ushort)8, "bottom")] // turned counterclockwise: the stored left half shows at the bottom
    [Arguments((ushort)3, "right")]  // upside down
    [Arguments((ushort)2, "right")]  // mirrored
    public async Task Shrink_TurnsPhotosUpright(ushort orientation, string redSide)
    {
        var photo = WithExifOrientation(TwoColorImage(400, 200, SKEncodedImageFormat.Jpeg), orientation);

        var info = ImageShrinker.Inspect(new MemoryStream(photo))!;
        var shrunk = ImageShrinker.Shrink(photo, 2048, 2048);

        var sideways = orientation is 6 or 8;
        await Assert.That((info.Width, info.Height)).IsEqualTo(sideways ? (200, 400) : (400, 200));
        await Assert.That((shrunk.Width, shrunk.Height)).IsEqualTo((info.Width, info.Height));
        var (x, y) = redSide switch { "top" => (100, 20), "bottom" => (100, 380), _ => (380, 100) };
        await Assert.That(PixelAt(shrunk, x, y).Red).IsGreaterThan((byte)200);
    }

    [Test]
    public async Task Inspect_KnowsImagesAndAnimations_AndNothingElse()
    {
        var png = ImageShrinker.Inspect(new MemoryStream(TwoColorImage(30, 20, SKEncodedImageFormat.Png)));
        var text = ImageShrinker.Inspect(new MemoryStream("Hello"u8.ToArray()));

        await Assert.That(png).IsEqualTo(new ImageFileInfo("image/png", 30, 20, IsAnimated: false));
        await Assert.That(text).IsNull();
    }

    private static (UploadViewModel Upload, List<OutgoingFile> Sent, Func<bool> IsClosed) CreateUpload(string fileName, byte[] content,
        long? maxUploadSize = null)
    {
        var sent = new List<OutgoingFile>();
        var closed = false;
        var upload = new UploadViewModel(new UploadSource(fileName, content.Length, () => new MemoryStream(content)), maxUploadSize,
            file =>
            {
                sent.Add(file);
                return Task.CompletedTask;
            }, () => closed = true);
        return (upload, sent, () => closed);
    }

    private static async Task WaitUntilShrunkAsync(UploadViewModel upload)
    {
        for (var i = 0; i < 200 && !upload.UploadCommand.CanExecute(null); i++)
            await Task.Delay(25);
    }

    [Test]
    public async Task LargeImage_IsShrunkByDefault_AndSentWithThumbnail()
    {
        var original = NoiseImage(2500, 1500);
        var (upload, sent, isClosed) = CreateUpload("noise.png", original);

        await upload.LoadAsync();
        await WaitUntilShrunkAsync(upload);

        await Assert.That(original.Length).IsGreaterThan((int)UploadViewModel.ShrinkByDefaultAbove);
        await Assert.That(upload.IsImage).IsTrue();
        await Assert.That(upload.Shrink).IsTrue();
        await Assert.That(upload.DetailText).StartsWith("2048 × 1229 · ");
        await upload.UploadCommand.ExecuteAsync(null);

        await Assert.That(isClosed()).IsTrue();
        var file = sent.Single();
        await Assert.That(file.FileName).IsEqualTo("noise.jpg");
        await Assert.That(file.MimeType).IsEqualTo("image/jpeg");
        await Assert.That((file.Image!.Width, file.Image.Height)).IsEqualTo((2048, 1229));
        await Assert.That((file.Image.Thumbnail!.Width, file.Image.Thumbnail.Height)).IsEqualTo((800, 480));
        await using var content = file.OpenContent();
        await Assert.That(content.Length).IsEqualTo(file.Size);
    }

    [Test]
    public async Task SmallImage_GoesOutAsItIs_WithoutThumbnail()
    {
        var original = TwoColorImage(300, 200, SKEncodedImageFormat.Png);
        var (upload, sent, _) = CreateUpload("small.png", original);

        await upload.LoadAsync();
        await Assert.That(upload.Shrink).IsFalse();
        await Assert.That(upload.CanShrink).IsTrue();
        await upload.UploadCommand.ExecuteAsync(null);

        var file = sent.Single();
        await Assert.That((file.FileName, file.MimeType, file.Size)).IsEqualTo(("small.png", "image/png", (long)original.Length));
        await Assert.That(file.Image!.Thumbnail).IsNull();
    }

    [Test]
    public async Task FileOverTheLimit_CantBeUploaded()
    {
        var (upload, sent, _) = CreateUpload("notes.txt", new byte[2000], maxUploadSize: 1000);

        await upload.LoadAsync();

        await Assert.That(upload.IsImage).IsFalse();
        await Assert.That(upload.CanShrink).IsFalse();
        await Assert.That(upload.IsOverLimit).IsTrue();
        await Assert.That(upload.LimitText).IsEqualTo("The server accepts files up to 1000 bytes.");
        await Assert.That(upload.UploadCommand.CanExecute(null)).IsFalse();
        upload.CancelCommand.Execute(null);
        await Assert.That(sent.Count).IsEqualTo(0);
    }

    [Test]
    public async Task File_IsSentWithATypeFromItsExtension()
    {
        var (upload, sent, _) = CreateUpload("notes.txt", "Hello"u8.ToArray());

        await upload.LoadAsync();
        await upload.UploadCommand.ExecuteAsync(null);

        var file = sent.Single();
        await Assert.That((file.FileName, file.MimeType, file.Size, file.Image)).IsEqualTo(("notes.txt", "text/plain", 5L, (OutgoingImage?)null));
    }

    private static byte[] WithJpegComment(byte[] jpeg, string comment)
    {
        var bytes = Encoding.UTF8.GetBytes(comment);
        var length = bytes.Length + 2;
        return [jpeg[0], jpeg[1], 0xFF, 0xFE, (byte)(length >> 8), (byte)length, .. bytes, .. jpeg[2..]];
    }

    private static byte[] WithPngChunk(byte[] png, string type, byte[] payload)
    {
        // Insert right before IEND (the last 12 bytes of a standard PNG).
        var iend = png.Length - 12;
        var chunk = new byte[12 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0, 4), (uint)payload.Length);
        Encoding.ASCII.GetBytes(type, chunk.AsSpan(4, 4));
        payload.CopyTo(chunk, 8);
        return [.. png[..iend], .. chunk, .. png[iend..]];
    }

    private static byte[] WithWebpExif(byte[] webp, int width, int height, byte[] exifPayload)
    {
        // Wrap a simple VP8/VP8L WebP in VP8X with the EXIF flag (0x08) and canvas size, and append an EXIF chunk.
        var imageChunk = webp[12..];
        var vp8x = new byte[18];
        "VP8X"u8.CopyTo(vp8x);
        BinaryPrimitives.WriteUInt32LittleEndian(vp8x.AsSpan(4, 4), 10);
        vp8x[8] = 0x08; // EXIF flag
        var w = width - 1;
        var h = height - 1;
        vp8x[12] = (byte)w;
        vp8x[13] = (byte)(w >> 8);
        vp8x[14] = (byte)(w >> 16);
        vp8x[15] = (byte)h;
        vp8x[16] = (byte)(h >> 8);
        vp8x[17] = (byte)(h >> 16);
        var pad = exifPayload.Length & 1;
        var exifChunk = new byte[8 + exifPayload.Length + pad];
        "EXIF"u8.CopyTo(exifChunk);
        BinaryPrimitives.WriteUInt32LittleEndian(exifChunk.AsSpan(4, 4), (uint)exifPayload.Length);
        exifPayload.CopyTo(exifChunk, 8);
        byte[] result = [.. "RIFF\0\0\0\0WEBP"u8, .. vp8x, .. imageChunk, .. exifChunk];
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)(result.Length - 8));
        return result;
    }

    [Test]
    public async Task StripMetadata_RemovesJpegExifAndCommentsLosslessly()
    {
        var clean = TwoColorImage(200, 100, SKEncodedImageFormat.Jpeg);
        var withMeta = WithJpegComment(WithExifOrientation(clean, 1), "secret-gps-comment");

        var stripped = ImageShrinker.StripMetadata(withMeta);

        await Assert.That(stripped.Length).IsEqualTo(clean.Length);
        await Assert.That(Encoding.Latin1.GetString(stripped)).DoesNotContain("Exif");
        await Assert.That(Encoding.Latin1.GetString(stripped)).DoesNotContain("secret-gps-comment");
        using var decoded = SKBitmap.Decode(stripped);
        await Assert.That((decoded.Width, decoded.Height)).IsEqualTo((200, 100));
    }

    [Test]
    public async Task StripMetadata_TurnsRotatedJpegUpright_AndDropsExif()
    {
        var photo = WithExifOrientation(TwoColorImage(400, 200, SKEncodedImageFormat.Jpeg), 6);

        var stripped = ImageShrinker.StripMetadata(photo);

        await Assert.That(Encoding.Latin1.GetString(stripped)).DoesNotContain("Exif");
        using var codec = SKCodec.Create(new SKMemoryStream(stripped))!;
        await Assert.That(codec.EncodedOrigin).IsEqualTo(SKEncodedOrigin.TopLeft);
        await Assert.That((codec.Info.Width, codec.Info.Height)).IsEqualTo((200, 400));
        using var decoded = SKBitmap.Decode(codec);
        await Assert.That(decoded.GetPixel(100, 20).Red).IsGreaterThan((byte)200);
    }

    [Test]
    public async Task StripMetadata_RemovesPngAndWebpMetadataChunks()
    {
        var cleanPng = TwoColorImage(100, 80, SKEncodedImageFormat.Png);
        var pngWithText = WithPngChunk(cleanPng, "tEXt", Encoding.Latin1.GetBytes("Comment\0secret-location"));
        var strippedPng = ImageShrinker.StripMetadata(pngWithText);

        await Assert.That(strippedPng.SequenceEqual(cleanPng)).IsTrue();

        var cleanWebp = TwoColorImage(100, 80, SKEncodedImageFormat.Webp);
        var webpWithExif = WithWebpExif(cleanWebp, 100, 80, "Exif-GPS-123"u8.ToArray());
        var strippedWebp = ImageShrinker.StripMetadata(webpWithExif);

        await Assert.That(Encoding.Latin1.GetString(strippedWebp)).DoesNotContain("Exif-GPS-123");
        await Assert.That(strippedWebp[20] & 0x08).IsEqualTo(0); // EXIF flag cleared in VP8X
        using var decoded = SKBitmap.Decode(strippedWebp);
        await Assert.That((decoded.Width, decoded.Height)).IsEqualTo((100, 80));
    }

    [Test]
    public async Task UnshrunkImage_StripsExifBeforeSending()
    {
        var photo = WithExifOrientation(TwoColorImage(300, 200, SKEncodedImageFormat.Jpeg), 1);
        var (upload, sent, _) = CreateUpload("photo.jpg", photo);

        await upload.LoadAsync();
        await Assert.That(upload.Shrink).IsFalse();
        await upload.UploadCommand.ExecuteAsync(null);

        var file = sent.Single();
        await using var stream = file.OpenContent();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        await Assert.That(Encoding.Latin1.GetString(memory.ToArray())).DoesNotContain("Exif");
        await Assert.That(file.Size).IsEqualTo(memory.Length);
    }

    [Test]
    public async Task SendFile_ReportsUploadProgress_AndClearsOnCompletion()
    {
        var session = new ControllableUploadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var roomInfo = new ChatRoomInfo("!room:example.org", "General", IsEncrypted: false, IsDirect: false);
        chat.Apply(new RoomJoined(roomInfo, null));
        var room = chat.Rooms.Single();
        var data = new byte[4096];

        var sendTask = room.SendFileAsync(new OutgoingFile("report.pdf", "application/pdf", data.Length, () => new MemoryStream(data)));
        await session.UploadStarted.Task;

        var pending = room.Timeline.Items.OfType<MessageViewModel>().Single();
        await Assert.That(pending.Upload).IsNotNull();
        await Assert.That(pending.Upload!.TotalBytes).IsEqualTo(4096L);

        // Read half the stream, then seek back (as a 429 retry does), then finish reading.
        await session.ReadChunkAsync(2048);
        await WaitUntil(() => pending.Upload.UploadedBytes == 2048);
        await Assert.That(pending.Upload.StatusText).IsEqualTo("Uploading 2 KB of 4 KB");

        session.SeekToStart();
        await WaitUntil(() => pending.Upload.UploadedBytes == 0);

        await session.ReadChunkAsync(4096);
        await WaitUntil(() => pending.Upload.UploadedBytes == 4096);

        session.Complete("$file1");
        await sendTask;

        await Assert.That(pending.IsSent).IsTrue();
        await Assert.That(pending.Upload).IsNull();
    }

    [Test]
    public async Task SendFile_Cancel_StopsUpload_AndRemovesPendingMessage()
    {
        var session = new ControllableUploadSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var roomInfo = new ChatRoomInfo("!room:example.org", "General", IsEncrypted: false, IsDirect: false);
        chat.Apply(new RoomJoined(roomInfo, null));
        var room = chat.Rooms.Single();
        var data = new byte[4096];

        var sendTask = room.SendFileAsync(new OutgoingFile("huge.zip", "application/zip", data.Length, () => new MemoryStream(data)));
        await session.UploadStarted.Task;

        var pending = room.Timeline.Items.OfType<MessageViewModel>().Single();
        pending.Upload!.CancelCommand.Execute(null);
        await sendTask;

        await Assert.That(session.WasCanceled).IsTrue();
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Count()).IsEqualTo(0);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(10);
    }

    private sealed class ControllableUploadSession : TestChatSession
    {
        private readonly TaskCompletionSource<string> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Stream? _stream;

        public TaskCompletionSource UploadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WasCanceled { get; private set; }

        public override async Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
            string transactionId, CancellationToken cancellationToken)
        {
            await using var stream = _stream = file.OpenContent();
            using var _ = cancellationToken.Register(() =>
            {
                WasCanceled = true;
                _result.TrySetCanceled(cancellationToken);
            });
            UploadStarted.TrySetResult();
            return await _result.Task;
        }

        public async Task ReadChunkAsync(int count)
        {
            var buffer = new byte[count];
            var total = 0;
            while (total < count)
            {
                var read = await _stream!.ReadAsync(buffer.AsMemory(total, count - total));
                if (read == 0)
                    break;
                total += read;
            }
        }

        public void SeekToStart() => _stream!.Position = 0;

        public void Complete(string eventId) => _result.TrySetResult(eventId);
    }
}
