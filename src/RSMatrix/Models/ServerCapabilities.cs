namespace RSMatrix.Models;

/// <summary>What the homeserver lets the current user do, from its capabilities and supported Matrix versions.</summary>
public sealed record ServerCapabilities
{
    internal ServerCapabilities() { }

    /// <summary>Whether the server accepts password changes through <see cref="MatrixClient.ChangePasswordAsync"/>.</summary>
    public bool ChangePassword { get; init; }

    /// <summary>Whether the server lets the user change their display name.</summary>
    public bool SetDisplayName { get; init; }

    /// <summary>Whether the server enforces invite blocking through <see cref="MatrixClient.SetInvitesBlockedAsync"/>.</summary>
    public bool BlockInvites { get; init; }

    /// <summary>The server's default version for new rooms from <c>m.room_versions</c>, or null if not reported.</summary>
    public string? DefaultRoomVersion { get; init; }

    /// <summary>Whether the server lets the user add or remove contact addresses through <c>m.3pid_changes</c>.</summary>
    public bool ChangeContactAddresses { get; init; } = true;
}
