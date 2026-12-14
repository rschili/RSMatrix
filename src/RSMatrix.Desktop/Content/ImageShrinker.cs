using System.Buffers.Binary;
using SkiaSharp;

namespace RSMatrix.Desktop.Content;

/// <summary>An encoded image and its size in pixels.</summary>
public sealed record EncodedImage(byte[] Content, string MimeType, int Width, int Height);

/// <summary>What an image file holds, with its size as shown, after the rotation stored in the file.</summary>
public sealed record ImageFileInfo(string MimeType, int Width, int Height, bool IsAnimated);

/// <summary>Reads and scales down images for upload.</summary>
public static class ImageShrinker
{
    private const int JpegQuality = 85;

    /// <summary>100 megapixels, up to 400 MB while decoding. Enough for photos of high-resolution cameras.</summary>
    internal const long MaxPixels = 100_000_000;

    /// <summary>Null if the content isn't an image that chat clients show inline: JPEG, PNG, GIF or WebP.</summary>
    public static ImageFileInfo? Inspect(Stream content)
    {
        using var codec = SKCodec.Create(content);
        if (codec == null)
            return null;
        var mimeType = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => "image/jpeg",
            SKEncodedImageFormat.Png => "image/png",
            SKEncodedImageFormat.Gif => "image/gif",
            SKEncodedImageFormat.Webp => "image/webp",
            _ => null,
        };
        if (mimeType == null)
            return null;
        var (width, height) = IsSideways(codec.EncodedOrigin) ? (codec.Info.Height, codec.Info.Width) : (codec.Info.Width, codec.Info.Height);
        return new ImageFileInfo(mimeType, width, height, codec.FrameCount > 1);
    }

    /// <summary>
    /// Scales the image to fit into the given size, upright, and encodes it: as PNG when it has transparent pixels,
    /// otherwise as JPEG. Never enlarges. Animated images keep only their first frame.
    /// </summary>
    /// <exception cref="InvalidDataException">The content isn't an image.</exception>
    public static EncodedImage Shrink(byte[] content, int maxWidth, int maxHeight)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(content)) ?? throw new InvalidDataException("The file isn't an image.");
        CheckPixelLimit(codec);
        using var decoded = SKBitmap.Decode(codec) ?? throw new InvalidDataException("The image can't be read.");
        var origin = codec.EncodedOrigin;
        var sideways = IsSideways(origin);
        var (boxWidth, boxHeight) = sideways ? (maxHeight, maxWidth) : (maxWidth, maxHeight);
        var scale = Math.Min(1, Math.Min((double)boxWidth / decoded.Width, (double)boxHeight / decoded.Height));
        var width = Math.Max(1, (int)Math.Round(decoded.Width * scale));
        var height = Math.Max(1, (int)Math.Round(decoded.Height * scale));

        using var scaled = Scale(decoded, width, height);
        using var upright = Orient(scaled, origin);
        var transparent = HasTransparency(upright);
        var format = transparent ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
        using var data = upright.Encode(format, JpegQuality) ?? throw new InvalidDataException("The image can't be encoded.");
        return new EncodedImage(data.ToArray(), transparent ? "image/png" : "image/jpeg", upright.Width, upright.Height);
    }

    private static void CheckPixelLimit(SKCodec codec)
    {
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("The image can't be read.");
        if ((long)width * height > MaxPixels)
            throw new InvalidDataException($"The image has {width} × {height} pixels, more than this app handles.");
    }

    /// <summary>
    /// Removes EXIF, XMP and similar metadata from JPEG, PNG and WebP images without re-encoding pixels when possible.
    /// Non-animated images with a stored rotation are turned upright first so removing EXIF doesn't leave them sideways.
    /// </summary>
    public static byte[] StripMetadata(byte[] content)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(content));
        if (codec == null)
            return content;
        if (codec.FrameCount <= 1 && codec.EncodedOrigin is not (SKEncodedOrigin.Default or SKEncodedOrigin.TopLeft)
            && TryReencodeUpright(codec) is { } oriented)
            return oriented;
        return codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => StripJpegMetadata(content) ?? (codec.FrameCount <= 1 ? TryReencodeUpright(codec) : null) ?? content,
            SKEncodedImageFormat.Png => StripPngMetadata(content),
            SKEncodedImageFormat.Webp => StripWebpMetadata(content),
            _ => content,
        };
    }

    private static byte[]? TryReencodeUpright(SKCodec codec)
    {
        var quality = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => JpegQuality,
            SKEncodedImageFormat.Png => 100,
            SKEncodedImageFormat.Webp => 90,
            _ => -1,
        };
        if (quality < 0 || codec.Info.Width <= 0 || codec.Info.Height <= 0 || (long)codec.Info.Width * codec.Info.Height > MaxPixels)
            return null;
        using var decoded = SKBitmap.Decode(codec);
        if (decoded == null)
            return null;
        using var rgba = ToRgba(decoded);
        using var upright = Orient(rgba, codec.EncodedOrigin);
        using var data = upright.Encode(codec.EncodedFormat, quality);
        return data?.ToArray();
    }

    private static byte[]? StripJpegMetadata(byte[] content)
    {
        if (content.Length < 4 || content[0] != 0xFF || content[1] != 0xD8)
            return null;
        using var output = new MemoryStream(content.Length);
        output.Write(content, 0, 2);
        var pos = 2;
        var stripped = false;
        while (pos < content.Length)
        {
            if (content[pos] != 0xFF)
                return null;
            while (pos < content.Length && content[pos] == 0xFF)
                pos++;
            if (pos >= content.Length)
                return null;
            var marker = content[pos++];
            if (marker == 0xD9)
            {
                output.WriteByte(0xFF);
                output.WriteByte(0xD9);
                return stripped || pos < content.Length ? output.ToArray() : content;
            }
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7) or 0xD8)
            {
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                continue;
            }
            if (pos + 2 > content.Length)
                return null;
            var length = (content[pos] << 8) | content[pos + 1];
            if (length < 2 || pos + length > content.Length)
                return null;
            var segmentStart = pos;
            pos += length;

            if (marker == 0xDA)
            {
                output.WriteByte(0xFF);
                output.WriteByte(0xDA);
                output.Write(content, segmentStart, length);
                var scanStart = pos;
                while (pos < content.Length)
                {
                    if (content[pos] != 0xFF)
                    {
                        pos++;
                        continue;
                    }
                    var ffPos = pos;
                    while (pos < content.Length && content[pos] == 0xFF)
                        pos++;
                    if (pos >= content.Length)
                        return null;
                    var next = content[pos];
                    // Byte stuffing (0x00) and restart markers (0xD0..0xD7) stay inside the scan data.
                    if (next == 0x00 || next is >= 0xD0 and <= 0xD7)
                    {
                        pos++;
                        continue;
                    }
                    pos = ffPos;
                    break;
                }
                output.Write(content, scanStart, pos - scanStart);
                continue;
            }

            if (ShouldStripJpegMarker(marker, content.AsSpan(segmentStart + 2, length - 2)))
            {
                stripped = true;
                continue;
            }
            output.WriteByte(0xFF);
            output.WriteByte(marker);
            output.Write(content, segmentStart, length);
        }
        return null;
    }

    private static bool ShouldStripJpegMarker(byte marker, ReadOnlySpan<byte> payload) => marker switch
    {
        0xE1 => true, // APP1: EXIF and XMP
        0xE2 => !payload.StartsWith("ICC_PROFILE\0"u8), // keep color profiles, drop thumbnails/MPF
        >= 0xE3 and <= 0xED => true, // APP3..APP13 (IPTC, Photoshop, etc.)
        0xEF => true, // APP15
        0xFE => true, // COM: comments
        _ => false, // keep APP0 (JFIF), APP14 (Adobe color transform) and coding tables
    };

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    private static byte[] StripPngMetadata(byte[] content)
    {
        if (content.Length < 8 || !content.AsSpan(0, 8).SequenceEqual(PngSignature))
            return content;
        using var output = new MemoryStream(content.Length);
        output.Write(content, 0, 8);
        var pos = 8;
        var stripped = false;
        while (pos + 12 <= content.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(content.AsSpan(pos, 4));
            if (length > content.Length - pos - 12)
                return content;
            var chunkSize = 12 + (int)length;
            var type = content.AsSpan(pos + 4, 4);
            if (type.SequenceEqual("eXIf"u8) || type.SequenceEqual("tEXt"u8) || type.SequenceEqual("zTXt"u8)
                || type.SequenceEqual("iTXt"u8) || type.SequenceEqual("tIME"u8))
                stripped = true;
            else
                output.Write(content, pos, chunkSize);
            pos += chunkSize;
            if (type.SequenceEqual("IEND"u8))
                break;
        }
        return stripped ? output.ToArray() : content;
    }

    private static byte[] StripWebpMetadata(byte[] content)
    {
        if (content.Length < 12 || !content.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !content.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            return content;
        using var output = new MemoryStream(content.Length);
        output.Write(content, 0, 12);
        var pos = 12;
        var stripped = false;
        var vp8xFlagsOffset = -1;
        while (pos + 8 <= content.Length)
        {
            var fourCc = content.AsSpan(pos, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(content.AsSpan(pos + 4, 4));
            var paddedSize = size + (size & 1);
            if (paddedSize > content.Length - pos - 8)
                return content;
            var chunkSize = 8 + (int)paddedSize;
            if (fourCc.SequenceEqual("EXIF"u8) || fourCc.SequenceEqual("XMP "u8))
            {
                stripped = true;
            }
            else
            {
                if (fourCc.SequenceEqual("VP8X"u8) && size >= 10)
                    vp8xFlagsOffset = (int)output.Position + 8;
                output.Write(content, pos, chunkSize);
            }
            pos += chunkSize;
        }
        if (!stripped)
            return content;
        var result = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)(result.Length - 8));
        if (vp8xFlagsOffset >= 0)
            result[vp8xFlagsOffset] = (byte)(result[vp8xFlagsOffset] & ~0x0C); // clear EXIF (0x08) and XMP (0x04) flags
        return result;
    }

    private static bool IsSideways(SKEncodedOrigin origin) => origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
        or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    private static SKBitmap ToRgba(SKBitmap source)
    {
        var info = new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var current = new SKBitmap(info);
        if (!source.CopyTo(current, SKColorType.Rgba8888))
        {
            current.Dispose();
            throw new InvalidDataException("The image can't be converted.");
        }
        return current;
    }

    /// <summary>Halves the size step by step before the last scaling, since a single big step would look grainy.</summary>
    private static SKBitmap Scale(SKBitmap source, int width, int height)
    {
        var current = ToRgba(source);
        var info = current.Info;
        while (current.Width / 2 >= width && current.Height / 2 >= height)
            current = Replace(current, current.Resize(info.WithSize(current.Width / 2, current.Height / 2), SKSamplingOptions.Default));
        if (current.Width != width || current.Height != height)
            current = Replace(current, current.Resize(info.WithSize(width, height), new SKSamplingOptions(SKCubicResampler.Mitchell)));
        return current;
    }

    private static SKBitmap Replace(SKBitmap old, SKBitmap? replacement)
    {
        old.Dispose();
        return replacement ?? throw new InvalidDataException("The image can't be scaled.");
    }

    /// <summary>Applies the rotation and mirroring that cameras store in the EXIF data instead of turning the pixels.</summary>
    private static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        float w = source.Width, h = source.Height;
        // Maps each stored pixel to where it shows: x' = ScaleX·x + SkewX·y + TransX, y' = SkewY·x + ScaleY·y + TransY.
        SKMatrix? matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => null,
        };
        if (matrix == null)
            return source.Copy();
        var sideways = IsSideways(origin);
        var result = new SKBitmap(source.Info.WithSize(sideways ? source.Height : source.Width, sideways ? source.Width : source.Height));
        using var canvas = new SKCanvas(result);
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(matrix.Value);
        canvas.DrawBitmap(source, 0, 0);
        return result;
    }

    private static bool HasTransparency(SKBitmap bitmap)
    {
        var pixels = bitmap.GetPixelSpan();
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 255)
                return true;
        }
        return false;
    }
}
