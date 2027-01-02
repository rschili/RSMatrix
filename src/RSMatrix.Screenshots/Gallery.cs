using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace RSMatrix.Screenshots;

internal static class Gallery
{
    // Insets around the client area in the KDE frame, including the shadow.
    private const int Left = 84, Top = 105, Right = 85, Bottom = 100;

    public static void Save(string path, params (Window Window, int X, int Y)[] windows)
    {
        var width = windows.Max(w => w.X + (int)Math.Ceiling(w.Window.ClientSize.Width * w.Window.RenderScaling)) + Left + Right;
        var height = windows.Max(w => w.Y + (int)Math.Ceiling(w.Window.ClientSize.Height * w.Window.RenderScaling)) + Top + Bottom;
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        using var frame = SKImage.FromEncodedData(Path.Combine(AppContext.BaseDirectory, "WindowFrame.png"));
        using var font = new SKFont(SKTypeface.Default, 17);
        using var text = new SKPaint { Color = new SKColor(35, 38, 41), IsAntialias = true };
        foreach (var (window, x, y) in windows)
        {
            using var capture = window.CaptureRenderedFrame() ?? throw new InvalidOperationException($"No frame for {window.Title}");
            using var stream = new MemoryStream();
            capture.Save(stream, new PngBitmapEncoderOptions());
            stream.Position = 0;
            using var image = SKImage.FromEncodedData(stream);
            var bounds = SKRect.Create(x, y, image.Width + Left + Right, image.Height + Top + Bottom);
            canvas.DrawImageNinePatch(frame, new SKRectI(255, 191, 257, 193), bounds, SKFilterMode.Nearest);
            canvas.DrawText(window.Title, x + Left + image.Width / 2f, y + 93, SKTextAlign.Center, font, text);
            canvas.DrawImage(image, x + Left, y + Top);
        }
        using var result = surface.Snapshot();
        using var png = result.Encode(SKEncodedImageFormat.Png, 100);
        using var output = File.Create(path);
        png.SaveTo(output);
        Console.WriteLine($"Saved {path}");
    }
}
