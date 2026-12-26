using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Controls;
using RSMatrix.Desktop.Storage;
using SkiaSharp;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// Downloads and decodes images of one session. Keeps the most recently used images and every avatar while the session
/// is open, and avatar thumbnails in <see cref="AvatarCache"/> between runs.
/// </summary>
public sealed class MediaLoader : IDisposable
{
    private readonly MatrixClient _client;
    private readonly AvatarCache? _avatarCache;
    private readonly string _tempDirectory;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private bool _tempDirectoryCreated;
    private bool _disposed;

    public MediaLoader(MatrixClient client, AvatarCache? avatarCache = null, string? tempDirectory = null)
    {
        _client = client;
        _avatarCache = avatarCache;
        _tempDirectory = tempDirectory ?? Path.Combine(Path.GetTempPath(), $"rsmatrix-media-{Guid.NewGuid():N}");
        _lifetimeToken = _lifetime.Token;
        if (avatarCache != null)
            _ = Task.Run(avatarCache.DeleteUnused);
    }

    internal const int MaxCachedImages = 50;

    /// <summary>Images are decoded no wider than this. The timeline shows them smaller.</summary>
    private const int MaxDecodeWidth = 1200;

    /// <summary>The viewer decodes up to this width, which is plenty for zooming in and bounds the memory.</summary>
    private const int MaxFullDecodeWidth = 4096;

    /// <summary>100 megapixels, up to 400 MB while decoding. Enough for photos of high-resolution cameras.</summary>
    internal const long MaxPixels = ImageShrinker.MaxPixels;

    // The timeline shows images at up to 400×320; twice that stays sharp on high-DPI screens. Servers keep 800×600 ready.
    private const int ImageThumbnailWidth = 800;
    private const int ImageThumbnailHeight = 600;

    // Avatars are 36 pixels at most; 96×96 is a size servers keep ready.
    private const int AvatarSize = 96;

    // The most recently used last. Images that drop out aren't disposed, since a view may still show them.
    private readonly OrderedDictionary<string, Task<Bitmap?>> _images = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<Bitmap?>> _avatars = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LocalFile> _localFiles = new(StringComparer.Ordinal);
    private int _nextLocalFile;

    private sealed class LocalFile(Func<Stream> openContent)
    {
        private volatile bool _isRemoved;
        public Func<Stream> OpenContent { get; } = openContent;
        public bool IsRemoved => _isRemoved;
        public void MarkRemoved() => _isRemoved = true;
    }

    /// <summary>
    /// Makes a file that is being sent available under a key that works like an mxc URI, so its message shows it
    /// before the server has it.
    /// </summary>
    public string AddLocalFile(Func<Stream> openContent)
    {
        var key = $"local:{Interlocked.Increment(ref _nextLocalFile)}";
        _localFiles[key] = new LocalFile(openContent);
        return key;
    }

    /// <summary>
    /// The picture of a sent file moves to the server message, and the local file is no longer needed.
    /// Returns false if <paramref name="localUri"/> is no local file.
    /// </summary>
    public bool HandOverLocalFile(string localUri, string cacheKey)
    {
        if (!_localFiles.TryRemove(localUri, out _))
            return false;
        if (_images.Remove(localUri, out var image))
            _images.TryAdd(cacheKey, image);
        return true;
    }

    /// <summary>Drops a local file whose upload was canceled.</summary>
    public void RemoveLocalFile(string localUri)
    {
        if (_localFiles.TryRemove(localUri, out var local))
            local.MarkRemoved();
        if (_images.Remove(localUri, out var image))
            DisposeWhenDone(image);
    }

    /// <summary>An image in a message. Call on the UI thread. Returns null when the image is not available.</summary>
    public Task<Bitmap?> LoadImageAsync(MediaReference media) => LoadPreviewAsync(media, thumbnailOnly: false);

    /// <summary>
    /// A preview thumbnail only, without falling back to downloading the full file. Used for videos, where a missing
    /// thumbnail should never pull a large file just to inspect it. Call on the UI thread.
    /// </summary>
    public Task<Bitmap?> LoadThumbnailAsync(MediaReference media) => LoadPreviewAsync(media, thumbnailOnly: true);

    private Task<Bitmap?> LoadPreviewAsync(MediaReference media, bool thumbnailOnly)
    {
        if (!_images.Remove(media.CacheKey, out var image))
        {
            var local = thumbnailOnly ? null : _localFiles.GetValueOrDefault(media.MxcUri);
            image = local != null
                ? DecodeAsync(token => ReadLocalAsync(local, token), local)
                : DecodeAsync(token => DownloadPreviewAsync(media, thumbnailOnly, token));
        }
        _images.Add(media.CacheKey, image);
        if (_images.Count > MaxCachedImages)
            _images.RemoveAt(0);
        return image;
    }

    /// <summary>A user's or room's picture, cut square. Call on the UI thread. Returns null when there is none.</summary>
    public Task<Bitmap?> LoadAvatarAsync(string mxcUri)
        => GetOrLoad(_avatars, mxcUri, uri => DecodeAsync(token => Task.Run(() => LoadAvatarContentAsync(uri, token), token)));

    private async Task<byte[]?> LoadAvatarContentAsync(string mxcUri, CancellationToken cancellationToken)
    {
        if (_avatarCache?.TryRead(mxcUri) is { } kept)
        {
            if (IsReadable(kept))
                return kept;
            _avatarCache.Delete(mxcUri);
        }
        var downloaded = await _client.DownloadThumbnailAsync(mxcUri, AvatarSize, AvatarSize, crop: true, cancellationToken).ConfigureAwait(false);
        // Only pictures that can be read are kept; anything else is asked for again next time.
        if (downloaded != null && _avatarCache != null && IsReadable(downloaded))
            _avatarCache.Write(mxcUri, downloaded);
        return downloaded;
    }

    private static bool IsReadable(byte[] content)
    {
        try
        {
            ReadDecodableWidth(content);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// The whole image for the viewer, and the file it came from. Not cached: the caller owns the bitmap.
    /// Returns null when the image is not available.
    /// </summary>
    public async Task<(byte[] Content, Bitmap Picture)?> LoadFullImageAsync(MediaReference media)
    {
        try
        {
            var content = _localFiles.TryGetValue(media.MxcUri, out var local)
                ? await ReadLocalAsync(local, _lifetimeToken).ConfigureAwait(false)
                : await DownloadAsync(media, _lifetimeToken).ConfigureAwait(false);
            if (content == null)
                return null;
            var bitmap = await Task.Run(() => Decode(content, MaxFullDecodeWidth)).ConfigureAwait(false);
            if (_lifetimeToken.IsCancellationRequested)
            {
                bitmap.Dispose();
                return null;
            }
            return (content, bitmap);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes a whole file into <paramref name="destination"/> and reports the bytes written so far. Throws when the
    /// file is not available or turns out damaged, possibly after writing part of it.
    /// </summary>
    public async Task SaveAsync(MediaReference media, Stream destination, IProgress<long> progress, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, cancellationToken);
        var output = new ProgressStream(destination, progress);
        if (_localFiles.TryGetValue(media.MxcUri, out var local))
        {
            await using var content = local.OpenContent();
            await content.CopyToAsync(output, linked.Token).ConfigureAwait(false);
            return;
        }
        if (media.Attachment is { } attachment)
        {
            await attachment.DownloadAsync(output, linked.Token).ConfigureAwait(false);
            return;
        }
        var file = await _client.DownloadAsync(media.MxcUri, linked.Token).ConfigureAwait(false)
            ?? throw new FileNotFoundException("The server doesn't have this file.");
        await output.WriteAsync(file.Content, linked.Token).ConfigureAwait(false);
    }

    /// <summary>Returns the session temp path of a file already downloaded for playback, or null if not cached yet.</summary>
    public string? TryGetTempFile(MediaReference media, string fileName, string? mimeType)
    {
        var path = GetTempFilePath(media.CacheKey, fileName, mimeType);
        return path != null && File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Downloads a file into a session-scoped temp folder so an external app can open it, reusing a copy already
    /// downloaded in this session. Removes partial files on failure or cancellation.
    /// </summary>
    public async Task<string> DownloadToTempAsync(MediaReference media, string fileName, string? mimeType,
        IProgress<long> progress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var targetPath = GetTempFilePath(media.CacheKey, fileName, mimeType)
            ?? throw new NotSupportedException("Unsupported video format.");
        if (File.Exists(targetPath))
            return targetPath;

        var itemDirectory = Path.GetDirectoryName(targetPath)!;
        CreateOwnerDirectory(_tempDirectory);
        _tempDirectoryCreated = true;
        CreateOwnerDirectory(itemDirectory);

        var partialPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = CreateOwnerFile(partialPath))
                await SaveAsync(media, stream, progress, cancellationToken).ConfigureAwait(false);
            if (File.Exists(targetPath))
                TryDeleteFile(partialPath);
            else
                File.Move(partialPath, targetPath);
            return targetPath;
        }
        catch
        {
            TryDeleteFile(partialPath);
            throw;
        }
    }

    private string? GetTempFilePath(string cacheKey, string fileName, string? mimeType)
    {
        var tempFileName = ToTempFileName(fileName, mimeType);
        if (tempFileName == null)
            return null;
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)))[..16];
        return Path.Combine(_tempDirectory, key, tempFileName);
    }

    private static readonly HashSet<string> AllowedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".webm", ".mov", ".mkv", ".ogv", ".avi", ".mpeg", ".mpg", ".3gp",
    };

    /// <summary>
    /// Returns a temp file name with a known video extension, or null when neither the sender's file name nor the MIME
    /// type identifies a video format safe to hand to the OS launcher.
    /// </summary>
    internal static string? ToTempFileName(string fileName, string? mimeType)
    {
        var safeName = MediaSaving.ToSafeFileName(fileName);
        var extension = Path.GetExtension(safeName);
        if (AllowedVideoExtensions.Contains(extension))
            return safeName;

        var mimeExtension = ExtensionForMimeType(mimeType);
        if (mimeExtension == null)
            return null;

        var stem = extension.Length > 0 ? Path.GetFileNameWithoutExtension(safeName) : safeName;
        if (string.IsNullOrEmpty(stem))
            stem = "video";
        return stem.EndsWith(mimeExtension, StringComparison.OrdinalIgnoreCase)
            ? stem
            : stem + mimeExtension;
    }

    private static string? ExtensionForMimeType(string? mimeType)
    {
        var normalized = mimeType?.Split(';', 2)[0].Trim().ToLowerInvariant();
        return normalized switch
        {
            "video/mp4" => ".mp4",
            "video/x-m4v" => ".m4v",
            "video/webm" => ".webm",
            "video/quicktime" => ".mov",
            "video/x-matroska" => ".mkv",
            "video/ogg" => ".ogv",
            "video/x-msvideo" => ".avi",
            "video/mpeg" => ".mpeg",
            "video/3gpp" => ".3gp",
            _ => null,
        };
    }

    private static void CreateOwnerDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static FileStream CreateOwnerFile(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Task<Bitmap?> GetOrLoad(Dictionary<string, Task<Bitmap?>> cache, string mxcUri, Func<string, Task<Bitmap?>> load)
    {
        if (!cache.TryGetValue(mxcUri, out var image))
        {
            image = load(mxcUri);
            cache.Add(mxcUri, image);
        }
        return image;
    }

    private async Task<byte[]?> DownloadPreviewAsync(MediaReference media, bool thumbnailOnly, CancellationToken token)
    {
        var thumbnail = media.Attachment is { } attachment
            ? await attachment.DownloadThumbnailAsync(ImageThumbnailWidth, ImageThumbnailHeight, token).ConfigureAwait(false)
            : await _client.DownloadThumbnailAsync(media.MxcUri, ImageThumbnailWidth, ImageThumbnailHeight, crop: false, token).ConfigureAwait(false);
        if (thumbnail != null || thumbnailOnly)
            return thumbnail;
        return await DownloadAsync(media, token).ConfigureAwait(false);
    }

    private async Task<byte[]?> DownloadAsync(MediaReference media, CancellationToken cancellationToken)
        => media.Attachment is { } attachment
            ? await attachment.DownloadAsync(cancellationToken).ConfigureAwait(false)
            : (await _client.DownloadAsync(media.MxcUri, cancellationToken).ConfigureAwait(false))?.Content;

    private static async Task<byte[]?> ReadLocalAsync(LocalFile local, CancellationToken cancellationToken)
    {
        if (local.IsRemoved)
            return null;
        await using var content = local.OpenContent();
        using var memory = new MemoryStream();
        await content.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return local.IsRemoved ? null : memory.ToArray();
    }

    private async Task<Bitmap?> DecodeAsync(Func<CancellationToken, Task<byte[]?>> download, LocalFile? local = null)
    {
        try
        {
            var bytes = await download(_lifetimeToken).ConfigureAwait(false);
            if (bytes == null || local?.IsRemoved == true || _lifetimeToken.IsCancellationRequested)
                return null;
            var bitmap = await Task.Run(() => Decode(bytes, MaxDecodeWidth)).ConfigureAwait(false);
            if (local?.IsRemoved == true || _lifetimeToken.IsCancellationRequested)
            {
                bitmap.Dispose();
                return null;
            }
            return bitmap;
        }
        catch (Exception)
        {
            // Broken or unsupported images show as unavailable, and so does everything after the session closed.
            return null;
        }
    }

    private static void DisposeWhenDone(Task<Bitmap?> image)
    {
        if (image.IsCompletedSuccessfully)
            image.Result?.Dispose();
        else if (!image.IsCompleted)
            _ = image.ContinueWith(static t => t.Result?.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    private static Bitmap Decode(byte[] bytes, int maxWidth)
    {
        var width = ReadDecodableWidth(bytes);
        using var stream = new MemoryStream(bytes);
        return width > maxWidth ? Bitmap.DecodeToWidth(stream, maxWidth) : new Bitmap(stream);
    }

    /// <summary>
    /// The image's width from its header, without decoding it. Throws for images that aren't readable or have more than
    /// <see cref="MaxPixels"/>: a small file can claim a huge size, and decoding it would take gigabytes of memory.
    /// </summary>
    internal static int ReadDecodableWidth(byte[] bytes)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(bytes)) ?? throw new InvalidDataException("The image can't be read.");
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if ((long)width * height > MaxPixels)
            throw new InvalidDataException($"The image has {width} × {height} pixels, more than this app shows.");
        return width;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        foreach (var image in _images.Values.Concat(_avatars.Values))
            DisposeWhenDone(image);
        _images.Clear();
        _avatars.Clear();
        if (_tempDirectoryCreated)
        {
            try { Directory.Delete(_tempDirectory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Passes writes on and counts them.</summary>
internal sealed class ProgressStream(Stream inner, IProgress<long> progress) : Stream
{
    private long _written;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _written; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count)
    {
        inner.Write(buffer, offset, count);
        Report(count);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        Report(buffer.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private void Report(int count)
    {
        _written += count;
        progress.Report(_written);
    }
}

/// <summary>Passes reads on and reports the bytes read so far, keeping seek support so retries can start over.</summary>
internal sealed class ReadProgressStream : Stream
{
    private readonly Stream _inner;
    private readonly IProgress<long> _progress;
    private readonly long _start;
    private long _read;

    public ReadProgressStream(Stream inner, IProgress<long> progress)
    {
        _inner = inner;
        _progress = progress;
        _start = inner.CanSeek ? inner.Position : 0;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set
        {
            _inner.Position = value;
            ResetProgress();
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        Report(read);
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = _inner.Read(buffer);
        Report(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Report(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin)
    {
        var position = _inner.Seek(offset, origin);
        ResetProgress();
        return position;
    }

    public override void Flush() => _inner.Flush();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void Report(int count)
    {
        if (count <= 0)
            return;
        _read += count;
        _progress.Report(_read);
    }

    private void ResetProgress()
    {
        _read = Math.Max(0, _inner.Position - _start);
        _progress.Report(_read);
    }
}
