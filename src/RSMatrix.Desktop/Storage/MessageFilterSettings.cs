using System.Text.Json.Serialization;

namespace RSMatrix.Desktop.Storage;

/// <summary>Client-side message filters: words, phrases or characters whose messages are collapsed or hidden in chat.</summary>
public sealed record MessageFilterSettings
{
    public MessageFilterMode Mode { get; init; } = MessageFilterMode.Collapse;

    public IReadOnlyList<string> Terms { get; init; } = [];

    /// <summary>True while filters are active and there is at least one term to match.</summary>
    [JsonIgnore]
    public bool IsActive => Mode != MessageFilterMode.Off && Terms.Count > 0;

    /// <summary>True when <paramref name="body"/> contains any configured term, ignoring case.</summary>
    public bool Matches(string body)
        => IsActive && !string.IsNullOrEmpty(body) &&
           Terms.Any(term => body.Contains(term, StringComparison.OrdinalIgnoreCase));

    /// <summary>Replaces values the app can't use with defaults and drops blank or duplicate terms.</summary>
    public MessageFilterSettings Normalized() => new()
    {
        Mode = Enum.IsDefined(Mode) ? Mode : MessageFilterMode.Collapse,
        Terms = (Terms ?? [])
            .Where(term => !string.IsNullOrWhiteSpace(term))
            .Select(term => term.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList(),
    };

    public bool Equals(MessageFilterSettings? other)
        => other != null && Mode == other.Mode && Terms.SequenceEqual(other.Terms, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Mode);
        foreach (var term in Terms)
            hash.Add(term, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}

/// <summary>What happens to messages that match one of the user's filters.</summary>
[JsonConverter(typeof(LenientEnumConverter<MessageFilterMode>))]
public enum MessageFilterMode
{
    /// <summary>Replaces matching messages with a note and a Show link.</summary>
    Collapse,

    /// <summary>Omits matching messages from the timeline completely.</summary>
    Hide,

    /// <summary>Keeps the filter list without applying it.</summary>
    Off,
}
