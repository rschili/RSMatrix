using System.Text.Json.Serialization;

namespace RSMatrix.Desktop.Storage;

/// <summary>One message filter rule: a word, phrase or character, optionally limited to a single sender.</summary>
public sealed record MessageFilterRule(
    string Term,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserId = null)
{
    [JsonIgnore]
    public bool HasUserId => UserId != null;
}

/// <summary>Client-side message filters: words, phrases or characters whose messages are collapsed or hidden in chat.</summary>
public sealed record MessageFilterSettings
{
    public MessageFilterMode Mode { get; init; } = MessageFilterMode.Collapse;

    public IReadOnlyList<MessageFilterRule> Rules { get; init; } = [];

    /// <summary>Flat term list from older settings files; merged into <see cref="Rules"/> by <see cref="Normalized"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Terms { get; init; }

    /// <summary>True while filters are active and there is at least one rule to match.</summary>
    [JsonIgnore]
    public bool IsActive => Mode != MessageFilterMode.Off && (Rules.Count > 0 || Terms is { Count: > 0 });

    /// <summary>True when <paramref name="body"/> from <paramref name="senderUserId"/> matches any configured rule.</summary>
    public bool Matches(string body, string senderUserId)
    {
        if (!IsActive || string.IsNullOrEmpty(body))
            return false;
        foreach (var rule in Rules)
        {
            if ((rule.UserId == null || string.Equals(rule.UserId, senderUserId, StringComparison.Ordinal))
                && body.Contains(rule.Term, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return Terms != null && Terms.Any(term => body.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Normalizes a Matrix user ID for a filter rule (adds the leading "@" when only that is missing).
    /// Blank input succeeds with <c>null</c> (applies to everyone). Invalid input returns false.
    /// </summary>
    public static bool TryNormalizeUserId(string? input, out string? userId)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            userId = null;
            return true;
        }
        var trimmed = input.Trim();
        if (!trimmed.StartsWith('@') && trimmed.Contains(':'))
            trimmed = "@" + trimmed;
        var colon = trimmed.IndexOf(':');
        if (!trimmed.StartsWith('@') || colon < 2 || colon == trimmed.Length - 1 || trimmed.Any(char.IsWhiteSpace))
        {
            userId = null;
            return false;
        }
        userId = trimmed;
        return true;
    }

    /// <summary>Replaces values the app can't use with defaults, migrates legacy terms, and drops blank, invalid or duplicate rules.</summary>
    public MessageFilterSettings Normalized()
    {
        List<MessageFilterRule> normalized = [];
        var seen = new HashSet<(string Term, string? UserId)>(RuleKeyComparer.Instance);
        foreach (var rule in (Rules ?? []).Concat((Terms ?? []).Select(t => new MessageFilterRule(t))))
        {
            if (rule == null || string.IsNullOrWhiteSpace(rule.Term))
                continue;
            if (!TryNormalizeUserId(rule.UserId, out var userId))
                continue;
            var term = rule.Term.Trim();
            if (seen.Add((term, userId)))
                normalized.Add(new MessageFilterRule(term, userId));
        }
        return new()
        {
            Mode = Enum.IsDefined(Mode) ? Mode : MessageFilterMode.Collapse,
            Rules = normalized,
        };
    }

    public bool Equals(MessageFilterSettings? other)
        => other != null && Mode == other.Mode
            && Rules.SequenceEqual(other.Rules)
            && (Terms ?? []).SequenceEqual(other.Terms ?? [], StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Mode);
        foreach (var rule in Rules)
            hash.Add(rule);
        if (Terms != null)
        {
            foreach (var term in Terms)
                hash.Add(term, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    private sealed class RuleKeyComparer : IEqualityComparer<(string Term, string? UserId)>
    {
        public static RuleKeyComparer Instance { get; } = new();

        public bool Equals((string Term, string? UserId) x, (string Term, string? UserId) y)
            => string.Equals(x.Term, y.Term, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.UserId, y.UserId, StringComparison.Ordinal);

        public int GetHashCode((string Term, string? UserId) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Term),
                obj.UserId == null ? 0 : StringComparer.Ordinal.GetHashCode(obj.UserId));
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
