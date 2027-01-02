using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.Tests;

public class CustomSoundTests
{
    [Test]
    public async Task Import_Keeps_The_Samples_And_Skips_Padded_Metadata()
    {
        var original = Wave(80000, metadata: true);
        original[^1] = 123;
        var sound = await CustomSound.ImportAsync(new MemoryStream(original));
        var expected = Wave(80000);
        expected[^1] = 123;
        await Assert.That(sound.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task Import_Rejects_Long_Empty_Or_Incomplete_Audio_And_Misleading_Headers()
    {
        var compressed = Wave(100);
        compressed[20] = 3;
        var wrongByteRate = Wave(80002);
        wrongByteRate[27] = 1;
        var badChunk = Wave(100);
        badChunk[43] = 0x7f;
        foreach (var invalid in new[] { Wave(80002), Wave(0), Wave(1), Wave(100)[..^1], compressed, wrongByteRate, badChunk })
            await Assert.ThrowsAsync<InvalidDataException>(() => CustomSound.ImportAsync(new MemoryStream(invalid)));
    }

    [Test]
    public async Task Import_Stops_Reading_After_The_Size_Limit()
    {
        using var stream = new MemoryStream(new byte[2 * 1024 * 1024]);
        await Assert.ThrowsAsync<InvalidDataException>(() => CustomSound.ImportAsync(stream));
        await Assert.That(stream.Position).IsLessThan(stream.Length);
    }

    [Test]
    public async Task Missing_Or_Damaged_Custom_Sound_Falls_Back_To_Default()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var audio = Wave(100);
            CustomSound.Save(directory.FullName, audio);
            var loaded = CustomSound.Load(directory.FullName)!;
            await Assert.That(loaded.SequenceEqual(audio)).IsTrue();
            var custom = new SoundOption(loaded);
            await Assert.That(SoundOption.Resolve(custom.Id, custom)).IsEqualTo(custom);
            File.WriteAllBytes(Path.Combine(directory.FullName, "custom.wav"), [1, 2]);
            await Assert.That(CustomSound.Load(directory.FullName)).IsNull();
            await Assert.That(SoundOption.Resolve(custom.Id, null)).IsEqualTo(SoundOption.Default);
            await Assert.That(SoundOption.Resolve("unknown", custom)).IsEqualTo(SoundOption.Default);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static byte[] Wave(int sampleBytes, bool metadata = false)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + sampleBytes + (metadata ? 10 : 0));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(16000);
        writer.Write((short)2);
        writer.Write((short)16);
        if (metadata)
            writer.Write("JUNK\x01\0\0\0X\0"u8);
        writer.Write("data"u8);
        writer.Write(sampleBytes);
        writer.Write(new byte[sampleBytes]);
        return stream.ToArray();
    }
}
