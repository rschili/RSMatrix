namespace RSMatrix.Desktop.Matrix;

/// <summary>The name other apps show for a new device, like "RSMatrix on Fedora Linux".</summary>
internal static class DefaultDeviceName
{
    public static string Get() => $"RSMatrix on {GetOperatingSystemName()}";

    private static string GetOperatingSystemName()
    {
        if (OperatingSystem.IsWindows())
            return "Windows";
        if (OperatingSystem.IsMacOS())
            return "macOS";
        try
        {
            return ReadDistributionName(File.ReadAllText("/etc/os-release")) ?? "Linux";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Linux";
        }
    }

    /// <summary>The NAME entry of an os-release file.</summary>
    internal static string? ReadDistributionName(string osRelease)
    {
        foreach (var line in osRelease.Split('\n'))
        {
            if (!line.StartsWith("NAME=", StringComparison.Ordinal))
                continue;
            var name = line["NAME=".Length..].Trim().Trim('"', '\'').Trim();
            return name.Length > 0 ? name : null;
        }
        return null;
    }
}
