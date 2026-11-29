namespace RSMatrix.Models;

/// <summary>
/// A room to join: a room ID, an alias, a matrix.to link or a matrix: URI, with the servers to join through (via).
/// Links may point at an event in the room; the event is ignored. <see cref="MatrixClient.JoinRoomAsync"/> takes the
/// same text, so apps only need this to recognize room links, for example when the user clicks one.
/// </summary>
public sealed record RoomLink(MatrixId RoomIdOrAlias, IReadOnlyList<string> Via)
{
    /// <summary>Reads a room ID, an alias or a link to a room. False for anything else, like a link to a user.</summary>
    private const string MatrixToPrefix = "https://matrix.to/#/";
    private const string MatrixUriPrefix = "matrix:";

    public static bool TryParse(string? input, out RoomLink? link)
    {
        link = null;
        if (string.IsNullOrWhiteSpace(input))
            return false;
        var text = input.Trim();
        string target;
        string? query = null;
        if (text.StartsWith(MatrixToPrefix, StringComparison.OrdinalIgnoreCase))
        {
            (var path, query) = SplitQuery(text[MatrixToPrefix.Length..]);
            // Split before decoding: an encoded slash belongs to the identifier.
            target = Uri.UnescapeDataString(path.Split('/')[0]);
        }
        else if (text.StartsWith(MatrixUriPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = text[MatrixUriPrefix.Length..];
            var fragment = rest.IndexOf('#');
            if (fragment >= 0)
                rest = rest[..fragment];
            (rest, query) = SplitQuery(rest);
            // The authority is reserved and unused so far.
            if (rest.StartsWith("//", StringComparison.Ordinal))
                rest = rest.IndexOf('/', 2) is var end and >= 0 ? rest[(end + 1)..] : "";
            var segments = rest.Split('/');
            // "room" is from drafts of the scheme and still found in the wild.
            var sigil = segments[0] switch
            {
                "r" or "room" => "#",
                "roomid" => "!",
                _ => null,
            };
            if (sigil == null || segments.Length < 2)
                return false;
            target = sigil + Uri.UnescapeDataString(segments[1]);
        }
        else
        {
            target = text;
        }

        if (!MatrixId.TryParse(target, out var id) || id!.Kind == IdKind.User)
            return false;
        var via = (query ?? "").Split('&')
            .Where(item => item.StartsWith("via=", StringComparison.Ordinal) && item.Length > 4)
            .Select(item => Uri.UnescapeDataString(item[4..]))
            .ToList();
        link = new RoomLink(id, via);
        return true;
    }

    private static (string Path, string? Query) SplitQuery(string text)
    {
        var index = text.IndexOf('?');
        return index < 0 ? (text, null) : (text[..index], text[(index + 1)..]);
    }
}
