namespace RSMatrix.Models;

/// <summary>What the homeserver lets the current user do, from its capabilities and supported Matrix versions.</summary>
/// <param name="ChangePassword">Whether the server accepts password changes through <see cref="MatrixClient.ChangePasswordAsync"/>.</param>
/// <param name="SetDisplayName">Whether the server lets the user change their display name.</param>
/// <param name="BlockInvites">Whether the server enforces invite blocking through <see cref="MatrixClient.SetInvitesBlockedAsync"/>.</param>
/// <param name="DefaultRoomVersion">The server's default version for new rooms from <c>m.room_versions</c>, or null if not reported.</param>
/// <param name="ChangeContactAddresses">Whether the server lets the user add or remove contact addresses through <c>m.3pid_changes</c>.</param>
public sealed record ServerCapabilities(bool ChangePassword, bool SetDisplayName, bool BlockInvites, string? DefaultRoomVersion = null,
    bool ChangeContactAddresses = true);
