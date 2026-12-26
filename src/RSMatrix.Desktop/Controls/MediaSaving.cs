using Avalonia.Controls;
using Avalonia.Platform.Storage;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Controls;

/// <summary>Saves media from messages through a save dialog.</summary>
internal static class MediaSaving
{
    public static Task<IStorageFile?> AskForTargetAsync(TopLevel topLevel, string fileName)
        => topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = ToSafeFileName(fileName),
            ShowOverwritePrompt = true,
        });

    /// <summary>Downloads into <paramref name="target"/>, deletes it when that fails, and returns how it ended as a text to show.</summary>
    public static async Task<string> DownloadAsync(MediaLoader loader, MediaReference media, IStorageFile target, Action<long> showProgress,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await target.OpenWriteAsync();
            if (stream.CanSeek)
                stream.SetLength(0);
            await loader.SaveAsync(media, stream, new Progress<long>(showProgress), cancellationToken);
            return "Saved";
        }
        catch (Exception ex)
        {
            await TryDeleteAsync(target);
            return ex is OperationCanceledException ? "Canceled" : "Download failed";
        }
    }

    private static async Task TryDeleteAsync(IStorageFile file)
    {
        try
        {
            await file.DeleteAsync();
        }
        catch (Exception)
        {
            // A partial file stays behind; nothing more to do about it.
        }
    }

    /// <summary>The name comes from another user: no directories, no characters the file system rejects.</summary>
    internal static string ToSafeFileName(string fileName)
    {
        var name = System.IO.Path.GetFileName(fileName.Replace('\\', '/'));
        foreach (var invalid in System.IO.Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');
        var trimmed = name.Trim();
        while (trimmed.Length > 0 && (trimmed[0] == '.' || trimmed[^1] == '.' || char.IsWhiteSpace(trimmed[0]) || char.IsWhiteSpace(trimmed[^1])))
            trimmed = trimmed.Trim().Trim('.');
        return trimmed.Length > 0 ? trimmed : "download";
    }
}
