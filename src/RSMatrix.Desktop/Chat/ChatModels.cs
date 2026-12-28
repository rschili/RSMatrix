using RSMatrix.Desktop.Content;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Chat;

public sealed record ChatUserEncryption(bool IsVerified, UserEncryptionNotice? Notice = null)
{
    public static ChatUserEncryption From(User user) => new(user.IsVerified, user.EncryptionNotice);
}

/// <summary>A file to send.</summary>
/// <param name="OpenContent">Opens the content for reading; called again when sending is retried.</param>
/// <param name="Image">Set for images, which others see in the timeline.</param>
public sealed record OutgoingFile(string FileName, string MimeType, long Size, Func<Stream> OpenContent, OutgoingImage? Image = null);

/// <param name="Thumbnail">A smaller version for previews, or null when the image is small itself.</param>
public sealed record OutgoingImage(int Width, int Height, EncodedImage? Thumbnail);

/// <param name="AvatarUrl">The user's picture as an mxc:// URI, or null to show a letter.</param>
public sealed record ChatUser(string UserId, string DisplayName, string? AvatarUrl = null)
{
    public static ChatUser From(User user) => new(user.UserId.Full, user.DisplayName, user.AvatarUrl);
    public static ChatUser From(RoomUser user) => new(user.User.UserId.Full, user.DisplayName, user.AvatarUrl);

    internal static ChatUser FromMember(Room room, RoomUser member)
        => room.IsDirect && room.JoinedMemberCount + room.InvitedMemberCount == 2 && member.Membership is not (Membership.Leave or Membership.Ban)
            ? FromDirectProfile(member.User.UserId, member.User, member) : From(member);

    internal static ChatUser FromDirectProfile(MatrixId id, User? profile, RoomUser? member)
    {
        var name = string.IsNullOrWhiteSpace(profile?.ProfileName) ? member?.RoomName : profile.ProfileName;
        return new(id.Full, string.IsNullOrWhiteSpace(name) ? id.Full : name, profile?.AvatarUrl ?? member?.AvatarUrl);
    }

    internal MatrixId MatrixId => ToUserId(UserId);

    internal static MatrixId ToUserId(string userId)
        => Models.UserId.TryParse(userId.Trim(), out var id) && id != null
            ? id : throw new ArgumentException($"\"{userId}\" isn't a Matrix ID like @alice:example.org.", nameof(userId));
}

/// <param name="Presence">Null while the server hasn't told.</param>
/// <param name="CanKick">The current user may remove the member, or withdraw their invite.</param>
public sealed record ChatMember(ChatUser User, bool IsInvited, ChatPresence? Presence = null, RoomRole Role = RoomRole.User,
    bool IsIgnored = false, bool CanKick = false, bool CanBan = false, bool IsMuted = false, ChatUserEncryption? Encryption = null);

/// <summary>A user's presence as the server reported it.</summary>
/// <param name="StatusMessage">A text the user set, like "lunch".</param>
/// <param name="LastActiveAt">When the user was last active, as of the report.</param>
/// <param name="IsCurrentlyActive">The user is active right now, whatever <paramref name="LastActiveAt"/> says.</param>
public sealed record ChatPresence(Presence State, string? StatusMessage = null, DateTimeOffset? LastActiveAt = null,
    bool IsCurrentlyActive = false)
{
    public static ChatPresence? From(User user) => user.Presence is { } state
        ? new(state, user.StatusMessage, user.LastActiveAt, user.CurrentlyActive == true) : null;
}

/// <summary>A joined space and its position in the sidebar hierarchy.</summary>
public sealed record ChatSpaceInfo(Room Space, IReadOnlyList<string> RoomIds, IReadOnlyList<string> Subspaces,
    IReadOnlyList<string> ParentSpaces)
{
    public string SpaceId => Space.RoomId.Full;
    public string Name => Space.DisplayName;
    public string? AvatarUrl => Space.AvatarUrl;
    public string? Topic => Space.Topic;
    public bool IsUpgraded => Space.ReplacementRoomId != null;
    public RoomPermissions Permissions => Space.Permissions;
}

public enum ConnectionState
{
    Connecting,
    Online,
    Reconnecting,
    Stopped,
    /// <summary>The server's administrator locked the account. The detail says why; the stored session stays.</summary>
    Locked,
}
