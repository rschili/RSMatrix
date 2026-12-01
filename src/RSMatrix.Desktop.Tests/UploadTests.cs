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
}
