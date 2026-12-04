using System.Buffers.Binary;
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
