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
        using var data = upright.Encode(format, JpegQuality);
        return new EncodedImage(data.ToArray(), transparent ? "image/png" : "image/jpeg", upright.Width, upright.Height);
    }

    private static bool IsSideways(SKEncodedOrigin origin) => origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
        or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    /// <summary>Halves the size step by step before the last scaling, since a single big step would look grainy.</summary>
    private static SKBitmap Scale(SKBitmap source, int width, int height)
    {
        var info = new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var current = new SKBitmap(info);
        if (!source.CopyTo(current, SKColorType.Rgba8888))
        {
            current.Dispose();
            throw new InvalidDataException("The image can't be converted.");
        }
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
