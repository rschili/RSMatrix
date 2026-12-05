namespace RSMatrix.Models;

/// <summary>What the homeserver lets the current user do, from its capabilities and supported Matrix versions.</summary>
/// <param name="ChangePassword">Whether the server accepts password changes through <see cref="MatrixClient.ChangePasswordAsync"/>.</param>
/// <param name="SetDisplayName">Whether the server lets the user change their display name.</param>
/// <param name="BlockInvites">Whether the server enforces invite blocking through <see cref="MatrixClient.SetInvitesBlockedAsync"/>.</param>
public sealed record ServerCapabilities(bool ChangePassword, bool SetDisplayName, bool BlockInvites);
