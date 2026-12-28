using System.Text;
using System.Text.Json;
using RSMatrix.Http;

namespace RSMatrix;

internal static class IssueDetails
{
    internal static string FromJson(JsonElement json) => Limit(json.GetRawText());

    internal static string FromEvent<T>(T value)
    {
        try
        {
            return Limit(JsonSerializer.Serialize(value, HttpClientHelper.IgnoreNullsJsonOptions));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return "Couldn't reconstruct the event.";
        }
    }

    private static string Limit(string text)
    {
        const int maxBytes = 16 * 1024;
        const string suffix = "\n[truncated]";
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return text;

        var remaining = maxBytes - suffix.Length;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            remaining -= rune.Utf8SequenceLength;
            if (remaining < 0)
                break;
            length += rune.Utf16SequenceLength;
        }
        return string.Concat(text.AsSpan(0, length), suffix);
    }
}
