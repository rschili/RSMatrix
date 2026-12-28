using System.Text.Json;
using System.Text.Json.Nodes;

namespace RSMatrix.Crypto;

/// <summary>A user's published cross-signing keys, after checking that the master key signed the others.</summary>
/// <param name="SelfSigningKey">Null when the user has none, or its signature does not check out.</param>
/// <param name="UserSigningKey">Only published to the user themselves. Null when missing or its signature does not check out.</param>
internal sealed record UserIdentity(string MasterKey, string? SelfSigningKey, string? UserSigningKey = null);

/// <summary>Reads /keys/query maps without letting an invalid property name hide the other entries.</summary>
internal static class KeyQuery
{
    public static string? ReadName(JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static JsonElement GetDevice(JsonElement response, string userId, string deviceId)
        => GetProperty(GetUserKey(response, "device_keys", userId), deviceId);

    public static JsonElement GetUserKey(JsonElement response, string property, string userId)
        => GetProperty(GetProperty(response, property), userId);

    public static JsonElement GetProperty(JsonElement map, string name)
    {
        if (map.ValueKind != JsonValueKind.Object)
            return default;
        try
        {
            return map.TryGetProperty(name, out var value) ? value : default;
        }
        catch (InvalidOperationException)
        {
            // TryGetProperty can hit an unpaired surrogate in another entry. Keep its last-match behavior.
            JsonElement result = default;
            foreach (var property in map.EnumerateObject())
                if (ReadName(property) == name)
                    result = property.Value;
            return result;
        }
    }
}

/// <summary>The cross-signing key format and the checks for "is this device cross-signed by its owner".</summary>
internal static class CrossSigning
{
    public const string Master = "master";
    public const string SelfSigning = "self_signing";
    public const string UserSigning = "user_signing";

    /// <summary>Secret names in secret storage. The values are the unpadded base64 private keys.</summary>
    public static string SecretName(string usage) => $"m.cross_signing.{usage}";

    public static readonly string[] SecretNames = [SecretName(Master), SecretName(SelfSigning), SecretName(UserSigning)];

    /// <summary>Whether a secret is the private half of one of the identity's published keys.</summary>
    public static bool MatchesIdentity(UserIdentity identity, string secretName, string secret)
    {
        var publicKey = secretName == SecretName(Master) ? identity.MasterKey
            : secretName == SecretName(SelfSigning) ? identity.SelfSigningKey
            : secretName == SecretName(UserSigning) ? identity.UserSigningKey
            : null;
        if (publicKey == null)
            return false;
        try
        {
            return CryptoPrimitives.ToBase64(new Ed25519KeyPair(CryptoPrimitives.FromBase64(secret)).PublicKey) == publicKey;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return false;
        }
    }

    public static JsonObject CreateKey(string userId, string usage, Ed25519KeyPair key, Ed25519KeyPair? signedBy)
    {
        var publicKey = CryptoPrimitives.ToBase64(key.PublicKey);
        var value = new JsonObject
        {
            ["user_id"] = userId,
            ["usage"] = new JsonArray(usage),
            ["keys"] = new JsonObject { [$"ed25519:{publicKey}"] = publicKey },
            // Continuwuity needs this object even on a new master key to store other users' signatures later.
            ["signatures"] = new JsonObject()
        };
        if (signedBy != null)
            CanonicalJson.Sign(value, userId, $"ed25519:{CryptoPrimitives.ToBase64(signedBy.PublicKey)}", data => signedBy.Sign(data));
        return value;
    }

    /// <summary>Reads a user's identity from a <c>/keys/query</c> response, or null if the user has no valid master key.</summary>
    public static UserIdentity? ReadIdentity(JsonElement queryResponse, string userId)
    {
        var masterKey = KeyQuery.GetUserKey(queryResponse, "master_keys", userId);
        if (ReadPublicKey(masterKey, userId, Master) is not { } master)
            return null;

        return new UserIdentity(master, ReadSignedKey(queryResponse, "self_signing_keys", userId, SelfSigning, master),
            ReadSignedKey(queryResponse, "user_signing_keys", userId, UserSigning, master));
    }

    private static string? ReadSignedKey(JsonElement queryResponse, string property, string userId, string usage, string master)
    {
        var key = KeyQuery.GetUserKey(queryResponse, property, userId);
        return ReadPublicKey(key, userId, usage) is { } publicKey && IsSignedBy(key, userId, master) ? publicKey : null;
    }

    /// <summary>Whether the user's self-signing key signed these device keys.</summary>
    public static bool IsDeviceCrossSigned(JsonElement deviceKeys, string userId, string deviceId, UserIdentity? identity)
    {
        // Device IDs and cross-signing keys share a namespace; a device named like a key is an attack.
        if (identity?.SelfSigningKey is not { } selfSigningKey || deviceId == identity.MasterKey || deviceId == selfSigningKey)
            return false;
        return IsSignedBy(deviceKeys, userId, selfSigningKey);
    }

    /// <summary>Whether <paramref name="signerUserId"/>'s user-signing key signed <paramref name="targetUserId"/>'s master key.</summary>
    public static bool IsMasterKeySignedBy(JsonElement queryResponse, string targetUserId, string signerUserId, string userSigningPublicKey)
    {
        var masterKey = KeyQuery.GetUserKey(queryResponse, "master_keys", targetUserId);
        return IsSignedBy(masterKey, signerUserId, userSigningPublicKey);
    }

    public static bool IsSignedBy(JsonElement value, string userId, string publicKey)
    {
        try
        {
            return CanonicalJson.Verify(value, userId, $"ed25519:{publicKey}", CryptoPrimitives.FromBase64(publicKey));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>The single Ed25519 key of a cross-signing key object, if it belongs to the user and has the expected usage.</summary>
    private static string? ReadPublicKey(JsonElement value, string userId, string usage)
    {
        try
        {
            if (value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("user_id", out var user) || user.ValueKind != JsonValueKind.String || user.GetString() != userId ||
                !value.TryGetProperty("usage", out var usages) || usages.ValueKind != JsonValueKind.Array ||
                !usages.EnumerateArray().Any(u => u.ValueKind == JsonValueKind.String && u.GetString() == usage) ||
                !value.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Object)
                return null;

            var entries = keys.EnumerateObject().ToList();
            if (entries.Count != 1 || entries[0].Value.ValueKind != JsonValueKind.String)
                return null;
            var publicKey = entries[0].Value.GetString()!;
            if (entries[0].Name != $"ed25519:{publicKey}")
                return null;
            return CryptoPrimitives.FromBase64(publicKey).Length == 32 ? publicKey : null;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            return null;
        }
    }
}
