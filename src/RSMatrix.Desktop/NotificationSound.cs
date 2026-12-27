using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace RSMatrix.Desktop;

/// <summary>
/// Plays the notification sound with what each system brings along, since .NET has no audio of its own: PlaySound on
/// Windows, afplay on macOS, and on Linux the first of pw-play (PipeWire), paplay (PulseAudio) and aplay (ALSA) that is
/// installed. Failures are ignored; a missing sound isn't worth a message.
/// </summary>
internal static class NotificationSound
{
    private static readonly string[] LinuxPlayers = ["pw-play", "paplay", "aplay"];
    private static readonly Lock FileLock = new();
    private static string? _filePath;
    private static int _linuxPlayer;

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

    public static void Play() => Task.Run(() =>
    {
        try
        {
            var path = GetFilePath();
            if (OperatingSystem.IsWindows())
                PlaySound(path, IntPtr.Zero, SndFileName | SndAsync | SndNoDefault);
            else if (OperatingSystem.IsMacOS())
                Start("afplay", path);
            else
                PlayOnLinux(path);
        }
        catch (Exception)
        {
        }
    });

    private static void PlayOnLinux(string path)
    {
        while (_linuxPlayer < LinuxPlayers.Length)
        {
            try
            {
                Start(LinuxPlayers[_linuxPlayer], path);
                return;
            }
            catch (Win32Exception)
            {
                // Not installed; the next one is tried, now and for later sounds.
                _linuxPlayer++;
            }
        }
    }

    private static void Start(string program, string path)
    {
        var startInfo = new ProcessStartInfo(program) { UseShellExecute = false };
        if (program == "aplay")
            startInfo.ArgumentList.Add("--quiet");
        startInfo.ArgumentList.Add(path);
        using var process = Process.Start(startInfo);
    }

    /// <summary>The players need a file, so the sound is written to the temp folder once per run.</summary>
    private static string GetFilePath()
    {
        lock (FileLock)
        {
            if (_filePath != null)
                return _filePath;
            var path = Path.Combine(Path.GetTempPath(), $"rsmatrix-{Environment.UserName}-notification.wav");
            using (var source = AssetLoader.Open(new Uri("avares://RSMatrix.Desktop/Assets/Sounds/notification.wav")))
            using (var target = File.Create(path))
                source.CopyTo(target);
            return _filePath = path;
        }
    }

    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFileName = 0x00020000;

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string sound, IntPtr module, uint flags);
}
