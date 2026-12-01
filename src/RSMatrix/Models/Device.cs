namespace RSMatrix.Models;

/// <summary>A device of the current user's account. Each sign-in creates one.</summary>
/// <param name="DisplayName">The name the device has on the server, or null.</param>
/// <param name="LastSeen">When the device last talked to the server, as far as the server tracks it.</param>
/// <param name="LastSeenIp">The IP address it last used, or null.</param>
/// <param name="IsCurrent">Whether it's the device of this client.</param>
/// <param name="IsVerified">Whether the account's self-signing key signed it. Always false without encryption.</param>
public sealed record Device(string DeviceId, string? DisplayName, DateTimeOffset? LastSeen, string? LastSeenIp, bool IsCurrent,
    bool IsVerified);
