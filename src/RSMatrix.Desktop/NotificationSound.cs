using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RSMatrix.Desktop;

public sealed class SoundOption
{
    private const string SoundFolder = "Sounds/";

    internal static IReadOnlyList<SoundOption> BuiltIn { get; } = typeof(SoundOption).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith(SoundFolder, StringComparison.Ordinal))
        .Select(name => new SoundOption(name[SoundFolder.Length..], Path.GetFileNameWithoutExtension(name)))
        .OrderByDescending(sound => sound.Id == "Default.wav")
        .ThenBy(sound => sound.Label, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    internal static SoundOption Default => BuiltIn[0];
    internal string Id { get; }
    public string Label { get; }
    internal byte[]? CustomAudio { get; }

    private SoundOption(string id, string label) => (Id, Label) = (id, label);
    internal SoundOption(byte[] audio) : this("custom", "Custom") => CustomAudio = audio;

    internal static SoundOption Resolve(string? id, SoundOption? custom)
        => custom != null && custom.Id == id ? custom : BuiltIn.FirstOrDefault(sound => sound.Id == id) ?? Default;

    internal Stream Open() => CustomAudio != null ? new MemoryStream(CustomAudio, writable: false)
        : typeof(SoundOption).Assembly.GetManifestResourceStream(SoundFolder + Id)!;
}

internal static class NotificationSound
{
    private static readonly string[] LinuxPlayers = ["pw-play", "paplay", "aplay"];

    /// <summary>A burst across accounts after waking up or reconnecting sounds once.</summary>
    internal static Action OncePerSecond(Action play, Func<DateTimeOffset> getNow)
    {
        var last = DateTimeOffset.MinValue;
        return () =>
        {
            var now = getNow();
            if (now - last < TimeSpan.FromSeconds(1))
                return;
            last = now;
            play();
        };
    }

    /// <summary>Only a user-requested preview reports playback failures.</summary>
    internal static Task<bool> PlayAsync(SoundOption sound) => Task.Run(async () =>
    {
        try
        {
            var directory = Directory.CreateTempSubdirectory("rsmatrix-sound-");
            try
            {
                var path = Path.Combine(directory.FullName, "notification.wav");
                using (var source = sound.Open())
                using (var target = File.Create(path))
                    source.CopyTo(target);

                return await PlayFileAsync(path);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
        catch (Exception)
        {
            return false;
        }
    });

    private static async Task<bool> PlayFileAsync(string path)
    {
        if (OperatingSystem.IsWindows())
            return PlaySound(path, IntPtr.Zero, SndFileName | SndNoDefault);
        if (OperatingSystem.IsMacOS())
            return await RunPlayerAsync("afplay", path);
        foreach (var player in LinuxPlayers)
        {
            try
            {
                if (await RunPlayerAsync(player, path))
                    return true;
            }
            catch (Win32Exception) { }
        }
        return false;
    }

    private static async Task<bool> RunPlayerAsync(string program, string path)
    {
        var startInfo = new ProcessStartInfo(program) { UseShellExecute = false };
        if (program == "aplay")
            startInfo.ArgumentList.Add("--quiet");
        startInfo.ArgumentList.Add(path);
        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync();
        return process.ExitCode == 0;
    }

    private const uint SndNoDefault = 0x0002;
    private const uint SndFileName = 0x00020000;

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string sound, IntPtr module, uint flags);
}
