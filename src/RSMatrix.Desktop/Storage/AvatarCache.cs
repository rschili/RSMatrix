using System.Security.Cryptography;
using System.Text;

namespace RSMatrix.Desktop.Storage;

/// <summary>
/// Avatar thumbnails kept between runs, one file per mxc:// URI. The file behind a URI never changes, so a kept copy
/// stays valid; a new picture comes with a new URI. Files unused for <see cref="MaxUnusedAge"/> are deleted. Reading
/// and writing is best effort: a file that can't be read or written is downloaded again.
/// </summary>
public sealed class AvatarCache(string directory)
{
    internal static readonly TimeSpan MaxUnusedAge = TimeSpan.FromDays(30);

    public byte[]? TryRead(string mxcUri)
    {
        var path = GetPath(mxcUri);
        try
        {
            var content = File.ReadAllBytes(path);
            // The write time marks the last use. Updated once a day at most, so each start doesn't touch every file.
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(1))
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return content;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write(string mxcUri, byte[] content)
    {
        var path = GetPath(mxcUri);
        // A unique temporary name, so two loads or two app instances can't write into the same file.
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(temporaryPath, content);
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporaryPath);
        }
    }

    public void Delete(string mxcUri) => TryDelete(GetPath(mxcUri));

    /// <summary>Deletes the files not used for <see cref="MaxUnusedAge"/>. Leftovers of interrupted writes go the same way.</summary>
    public void DeleteUnused()
    {
        try
        {
            if (!Directory.Exists(directory))
                return;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                if (DateTime.UtcNow - file.LastWriteTimeUtc > MaxUnusedAge)
                    TryDelete(file.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string GetPath(string mxcUri)
        => Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(mxcUri))));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
