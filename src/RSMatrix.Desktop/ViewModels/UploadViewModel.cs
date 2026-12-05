using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Controls;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>A file the user wants to send: picked, dropped or pasted.</summary>
/// <param name="OpenContent">Opens the file for reading; can be called more than once.</param>
public sealed record UploadSource(string FileName, long Size, Func<Stream> OpenContent);

/// <summary>
/// The dialog between choosing a file and sending it. Images can be shrunk first, which is on by default for large ones.
/// </summary>
public sealed partial class UploadViewModel : ObservableObject
{
    /// <summary>Shrinking scales images to fit into a square of this size.</summary>
    internal const int ShrinkSize = 2048;

    /// <summary>Shrinking is on by default for images larger than this.</summary>
    internal const long ShrinkByDefaultAbove = 2_000_000;

    // Receivers in encrypted rooms only get this preview; servers make their own for other rooms.
    private const int ThumbnailWidth = 800;
    private const int ThumbnailHeight = 600;

    private readonly UploadSource _source;
    private readonly long? _maxUploadSize;
    private readonly Func<OutgoingFile, Task> _send;
    private readonly Action _close;
    private byte[]? _original;
    private ImageFileInfo? _image;
    private EncodedImage? _shrunk;
    private bool _isShrinking;

    /// <param name="send">Sends the file; the dialog is closed by then.</param>
    /// <param name="close">Closes the dialog.</param>
    public UploadViewModel(UploadSource source, long? maxUploadSize, Func<OutgoingFile, Task> send, Action close)
    {
        _source = source;
        _maxUploadSize = maxUploadSize;
        _send = send;
        _close = close;
    }

    public string FileName => _source.FileName;

    public string Title => IsImage ? "Send image" : "Send file";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImage), nameof(Title), nameof(CanShrink), nameof(DetailText), nameof(PreviewContent), nameof(IsOverLimit),
        nameof(LimitText))]
    [NotifyCanExecuteChangedFor(nameof(UploadCommand))]
    public partial bool IsLoading { get; private set; } = true;

    public bool IsImage => _image != null;

    /// <summary>Animated images would lose their animation, so they are sent as they are.</summary>
    public bool CanShrink => _image is { IsAnimated: false };

    /// <summary>The image as the user chose it, for the preview. Null for other files.</summary>
    public byte[]? PreviewContent => _original;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailText), nameof(IsOverLimit), nameof(LimitText))]
    [NotifyCanExecuteChangedFor(nameof(UploadCommand))]
    public partial bool Shrink { get; set; }

    /// <summary>Size in pixels and bytes of what would be sent.</summary>
    public string DetailText
    {
        get
        {
            if (IsLoading)
                return "";
            var size = FileRowView.FormatSize(_source.Size);
            if (_image is not { } image)
                return size;
            if (!Shrink)
                return $"{image.Width} × {image.Height} · {size}";
            if (_shrunk is not { } shrunk)
                return $"{image.Width} × {image.Height} · {size} · shrinking…";
            return $"{shrunk.Width} × {shrunk.Height} · {FileRowView.FormatSize(shrunk.Content.Length)} (was {size})";
        }
    }

    public bool IsOverLimit => !IsLoading && !IsShrinkPending && SelectedSize > _maxUploadSize;

    private bool IsShrinkPending => Shrink && _shrunk == null;

    public string? LimitText => IsOverLimit
        ? $"The server accepts files up to {FileRowView.FormatSize(_maxUploadSize!.Value)}." + (CanShrink && !Shrink ? " Try shrinking it." : "")
        : null;

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    private long SelectedSize => Shrink && _shrunk != null ? _shrunk.Content.Length : _source.Size;

    /// <summary>Finds out whether the file is an image, which can take a moment for large ones.</summary>
    internal async Task LoadAsync()
    {
        try
        {
            (_original, _image) = await Task.Run(ReadImage);
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't read the file: {ex.Message}";
            return;
        }
        IsLoading = false;
        Shrink = CanShrink && (_source.Size > ShrinkByDefaultAbove || _source.Size > _maxUploadSize);
    }

    private (byte[]?, ImageFileInfo?) ReadImage()
    {
        ImageFileInfo? image;
        using (var content = _source.OpenContent())
            image = ImageShrinker.Inspect(content);
        if (image == null)
            return (null, null);
        using var again = _source.OpenContent();
        using var memory = new MemoryStream();
        again.CopyTo(memory);
        return (memory.ToArray(), image);
    }

    partial void OnShrinkChanged(bool value)
    {
        if (value && _shrunk == null && !_isShrinking && _original != null)
            _ = ShrinkAsync(_original);
    }

    private async Task ShrinkAsync(byte[] original)
    {
        _isShrinking = true;
        try
        {
            _shrunk = await Task.Run(() => ImageShrinker.Shrink(original, ShrinkSize, ShrinkSize));
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't shrink the image: {ex.Message}";
            Shrink = false;
        }
        finally
        {
            _isShrinking = false;
        }
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(IsOverLimit));
        OnPropertyChanged(nameof(LimitText));
        UploadCommand.NotifyCanExecuteChanged();
    }

    private bool CanUpload() => !IsLoading && !IsShrinkPending && !IsOverLimit;

    [RelayCommand(CanExecute = nameof(CanUpload))]
    private async Task UploadAsync()
    {
        var file = await Task.Run(CreateOutgoingFile);
        _close();
        await _send(file);
    }

    [RelayCommand]
    private void Cancel() => _close();

    private OutgoingFile CreateOutgoingFile()
    {
        if (_image is not { } image || _original is not { } original)
            return new OutgoingFile(FileName, GuessMimeType(FileName), _source.Size, _source.OpenContent);

        var shrunk = Shrink ? _shrunk : null;
        var content = shrunk?.Content ?? ImageShrinker.StripMetadata(original);
        var (width, height) = shrunk != null ? (shrunk.Width, shrunk.Height) : (image.Width, image.Height);
        var fileName = shrunk == null ? FileName : Path.ChangeExtension(FileName, shrunk.MimeType == "image/png" ? ".png" : ".jpg");
        EncodedImage? thumbnail = null;
        if (width > ThumbnailWidth || height > ThumbnailHeight)
        {
            try
            {
                thumbnail = ImageShrinker.Shrink(content, ThumbnailWidth, ThumbnailHeight);
            }
            catch (InvalidDataException)
            {
                // Receivers then load the whole image.
            }
        }
        return new OutgoingFile(fileName, shrunk?.MimeType ?? image.MimeType, content.Length,
            () => new MemoryStream(content, writable: false), new OutgoingImage(width, height, thumbnail));
    }

    /// <summary>The type of a file that isn't an image, from its extension. Receivers use it to pick an app.</summary>
    internal static string GuessMimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".txt" or ".log" => "text/plain",
        ".md" => "text/markdown",
        ".csv" => "text/csv",
        ".json" => "application/json",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".gz" => "application/gzip",
        ".svg" => "image/svg+xml",
        ".mp3" => "audio/mpeg",
        ".ogg" => "audio/ogg",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        _ => "application/octet-stream",
    };
}
