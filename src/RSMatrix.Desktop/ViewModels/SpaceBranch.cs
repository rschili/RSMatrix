using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>One occurrence of a joined space, with its own fold state and no links back to ancestors.</summary>
internal sealed class SpaceBranch
{
    public ChatSpaceInfo Space { get; }
    public SpaceBranch? Parent { get; }
    public string Key { get; }
    public bool IsCollapsed { get; }
    public bool HasSubspaces { get; private set; }
    public IReadOnlyList<SpaceBranch> Children { get; private set; } = [];

    private SpaceBranch(ChatSpaceInfo space, SpaceBranch? parent, string key, bool isCollapsed)
    {
        Space = space;
        Parent = parent;
        Key = key;
        IsCollapsed = isCollapsed;
    }

    internal static SpaceBranch Build(ChatViewModel chat, ChatSpaceInfo root, IReadOnlyDictionary<string, bool>? collapsed,
        string? selectedPath = null)
    {
        var path = new HashSet<string>();
        var visited = new HashSet<string>();
        return Visit(root, null);

        SpaceBranch Visit(ChatSpaceInfo space, SpaceBranch? parent)
        {
            // Matrix room IDs cannot contain spaces. Keep the same keys across restarts.
            var key = parent == null ? space.SpaceId : $"{parent.Key} {space.SpaceId}";
            var repeated = !visited.Add(space.SpaceId);
            var branch = new SpaceBranch(space, parent, key, collapsed?.GetValueOrDefault(key, repeated) ?? repeated);
            path.Add(space.SpaceId);
            var children = space.Subspaces.Where(id => !path.Contains(id)).Select(chat.FindSpace).OfType<ChatSpaceInfo>();
            // Keep the first path per root and the selected path even when folded. Other copies open on demand.
            if (repeated && branch.IsCollapsed && selectedPath?.StartsWith(key + " ", StringComparison.Ordinal) != true)
                branch.HasSubspaces = children.Any();
            else
            {
                branch.Children = children.Select(child => Visit(child, branch)).ToList();
                branch.HasSubspaces = branch.Children.Count > 0;
            }
            path.Remove(space.SpaceId);
            return branch;
        }
    }
}
