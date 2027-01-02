using static System.Buffers.Binary.BinaryPrimitives;

namespace RSMatrix.Desktop.Storage;

internal static class CustomSound
{
    private const int MaxBytes = 1024 * 1024;
    internal const string Requirements = "Choose a 16-bit PCM WAV file, mono or stereo, 8–48 kHz, up to 5 seconds and 1 MiB.";

    internal static async Task<byte[]> ImportAsync(Stream source)
    {
        var buffer = new byte[MaxBytes + 1];
        var length = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
        return Normalize(buffer.AsSpan(0, length));
    }

    internal static byte[]? Load(string directory)
    {
        var path = Path.Combine(directory, "custom.wav");
        if (!File.Exists(path))
            return null;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > MaxBytes)
                return null;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return Normalize(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    internal static void Save(string directory, byte[] bytes)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "custom.wav");
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    // Keep only PCM format and samples so all players see the same duration, without metadata or loop points.
    private static byte[] Normalize(ReadOnlySpan<byte> wav)
    {
        if (wav.Length is < 44 or > MaxBytes || !wav[..4].SequenceEqual("RIFF"u8)
            || ReadUInt32LittleEndian(wav[4..]) != wav.Length - 8 || !wav[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException(Requirements);

        ReadOnlySpan<byte> format = default, samples = default;
        var chunks = wav[12..];
        while (!chunks.IsEmpty)
        {
            if (chunks.Length < 8)
                throw new InvalidDataException(Requirements);
            var size = ReadInt32LittleEndian(chunks[4..]);
            // RIFF pads odd-sized chunks to an even byte boundary.
            var paddedSize = (long)size + (size & 1);
            if (size < 0 || paddedSize > chunks.Length - 8)
                throw new InvalidDataException(Requirements);
            var content = chunks.Slice(8, size);
            if (chunks[..4].SequenceEqual("fmt "u8))
            {
                if (!format.IsEmpty || size < 16)
                    throw new InvalidDataException(Requirements);
                format = content[..16];
            }
            else if (chunks[..4].SequenceEqual("data"u8))
            {
                if (!samples.IsEmpty || size == 0)
                    throw new InvalidDataException(Requirements);
                samples = content;
            }
            chunks = chunks[(8 + (int)paddedSize)..];
        }

        if (format.IsEmpty || samples.IsEmpty || ReadUInt16LittleEndian(format) != 1 || ReadUInt16LittleEndian(format[14..]) != 16)
            throw new InvalidDataException(Requirements);
        var channels = ReadUInt16LittleEndian(format[2..]);
        var rate = ReadInt32LittleEndian(format[4..]);
        var frameSize = channels * 2;
        if (channels is not (1 or 2) || rate is < 8000 or > 48000 || ReadUInt16LittleEndian(format[12..]) != frameSize
            || ReadInt32LittleEndian(format[8..]) != rate * frameSize || samples.Length % frameSize != 0 || samples.Length > 5 * rate * frameSize)
            throw new InvalidDataException(Requirements);

        var result = new byte[44 + samples.Length];
        "RIFF"u8.CopyTo(result);
        WriteInt32LittleEndian(result.AsSpan(4), result.Length - 8);
        "WAVEfmt "u8.CopyTo(result.AsSpan(8));
        WriteInt32LittleEndian(result.AsSpan(16), 16);
        format.CopyTo(result.AsSpan(20));
        "data"u8.CopyTo(result.AsSpan(36));
        WriteInt32LittleEndian(result.AsSpan(40), samples.Length);
        samples.CopyTo(result.AsSpan(44));
        return result;
    }
}
