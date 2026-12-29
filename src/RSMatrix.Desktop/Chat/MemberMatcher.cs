namespace RSMatrix.Desktop.Chat;

internal static class MemberMatcher
{
    /// <summary>Prefixes first, then substrings, then letters in order. Returns -1 for no match.</summary>
    internal static int Rank(ChatUser user, string query)
    {
        if (query.Length == 0)
            return 0;

        var colon = user.UserId.IndexOf(':');
        var idWithoutServer = colon < 0 ? user.UserId : user.UserId.AsSpan(0, colon);
        // Many members share a server, so its name only counts once the query contains the separator.
        var id = query.Contains(':') ? user.UserId : idWithoutServer;
        if (user.DisplayName.StartsWith(query, StringComparison.CurrentCultureIgnoreCase)
            || id.TrimStart('@').StartsWith(query, StringComparison.OrdinalIgnoreCase)
            || id.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (user.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || id.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 1;

        return IsSubsequence(user.DisplayName, query) || IsSubsequence(idWithoutServer, query) ? 2 : -1;
    }

    private static bool IsSubsequence(ReadOnlySpan<char> text, string query)
    {
        if (query.Length > text.Length)
            return false;
        var next = 0;
        foreach (var c in text)
        {
            if (char.ToUpperInvariant(c) != char.ToUpperInvariant(query[next]))
                continue;
            next++;
            if (next == query.Length)
                return true;
        }
        return false;
    }
}
