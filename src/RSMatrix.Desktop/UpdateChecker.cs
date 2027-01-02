using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace RSMatrix.Desktop;

internal static class UpdateChecker
{
    private const string LatestRelease = "https://api.github.com/repos/rschili/RSMatrix/releases/latest";
    private sealed record Release([property: JsonPropertyName("tag_name")] string? Tag);

    internal static async Task<bool> IsUpdateAvailableAsync(string directory, ILogger logger)
    {
        var path = Path.Combine(directory, "latest-release.txt");
        Version? latest = null;
        try
        {
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
            if (age >= TimeSpan.Zero && age < TimeSpan.FromDays(1))
                latest = ParseTag(await File.ReadAllTextAsync(path));
            if (latest == null)
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                client.DefaultRequestHeaders.UserAgent.ParseAdd("RSMatrix-Desktop");
                var json = await client.GetStringAsync(LatestRelease);
                var tag = JsonSerializer.Deserialize<Release>(json)?.Tag;
                latest = ParseTag(tag);
                if (latest != null)
                {
                    Directory.CreateDirectory(directory);
                    await File.WriteAllTextAsync(path, tag);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not check for or cache the latest release.");
        }
        return latest > typeof(UpdateChecker).Assembly.GetName().Version;
    }

    internal static Version? ParseTag(string? tag)
    {
        if (tag?.StartsWith('v') != true || !Version.TryParse(tag.AsSpan(1), out var version) || version.Build < 0 || version.Revision >= 0)
            return null;
        // Release tags have three components, assembly versions have four.
        return new Version(version.Major, version.Minor, version.Build, 0);
    }
}
