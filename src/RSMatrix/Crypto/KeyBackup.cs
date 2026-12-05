using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RSMatrix.Crypto;

/// <summary>
/// Server-side key backup (<c>m.megolm_backup.v1.curve25519-aes-sha2</c>): encrypting and decrypting Megolm room keys
/// with the account's Curve25519 backup key.
/// </summary>
internal static class KeyBackup
{
    public const string Algorithm = "m.megolm_backup.v1.curve25519-aes-sha2";
    public const string SecretName = "m.megolm_backup.v1";
    public const string PreferenceAccountDataType = "m.key_backup";

    private static readonly byte[] HkdfSalt = new byte[32];

    /// <summary>Creates the <c>auth_data</c> for a new backup version, signed with the account's master key.</summary>
    public static JsonObject CreateAuthData(Curve25519KeyPair backupKey, string userId, Ed25519KeyPair masterKey)
    {
        var authData = new JsonObject
        {
            ["public_key"] = CryptoPrimitives.ToBase64(backupKey.PublicKey)
        };
        CanonicalJson.Sign(authData, userId, $"ed25519:{CryptoPrimitives.ToBase64(masterKey.PublicKey)}", data => masterKey.Sign(data));
        return authData;
    }

    /// <summary>Parses a base64-encoded 32-byte Curve25519 backup private key, or returns null if invalid.</summary>
    public static Curve25519KeyPair? TryParsePrivateKey(string? base64PrivateKey)
    {
        if (string.IsNullOrWhiteSpace(base64PrivateKey))
            return null;
        try
        {
            var bytes = CryptoPrimitives.FromBase64(base64PrivateKey);
            return bytes.Length == 32 ? new Curve25519KeyPair(bytes) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether the server's <c>auth_data.public_key</c> matches the given backup private key.</summary>
    public static bool MatchesPublicKey(Curve25519KeyPair backupKey, JsonElement authData)
        => GetString(authData, "public_key") is { } publicKey &&
           publicKey == CryptoPrimitives.ToBase64(backupKey.PublicKey);

    /// <summary>Encrypts one Megolm inbound session into the JSON entry accepted by <c>PUT /room_keys/keys</c>.</summary>
    public static JsonObject EncryptSession(byte[] backupPublicKey, InboundGroupSession session)
    {
        var claimedKeys = new JsonObject();
        if (!string.IsNullOrEmpty(session.SenderEd25519Key))
            claimedKeys["ed25519"] = session.SenderEd25519Key;

        var payload = new JsonObject
        {
            ["algorithm"] = EncryptionEngine.MegolmAlgorithm,
            ["forwarding_curve25519_key_chain"] = new JsonArray(),
            ["sender_key"] = session.SenderKey,
            ["sender_claimed_keys"] = claimedKeys,
            ["session_key"] = session.Export
        };

        var ephemeral = Curve25519KeyPair.Generate();
        var shared = ephemeral.Agree(backupPublicKey);
        var (aesKey, macKey, iv) = DeriveKeys(shared);
        var ciphertext = CryptoPrimitives.AesEncrypt(aesKey, iv, Encoding.UTF8.GetBytes(payload.ToJsonString()));
        // Per the Matrix spec (libolm compatibility), the MAC is computed over an empty string, truncated to 8 bytes.
        var mac = CryptoPrimitives.Hmac(macKey, ReadOnlySpan<byte>.Empty)[..8];

        return new JsonObject
        {
            ["first_message_index"] = session.Session.FirstKnownIndex,
            ["forwarded_count"] = 0,
            ["is_verified"] = session.SenderCrossSigned == true,
            ["session_data"] = new JsonObject
            {
                ["ephemeral"] = CryptoPrimitives.ToBase64(ephemeral.PublicKey),
                ["ciphertext"] = CryptoPrimitives.ToBase64(ciphertext),
                ["mac"] = CryptoPrimitives.ToBase64(mac)
            }
        };
    }

    /// <summary>
    /// Decrypts one backed-up session entry from <c>GET /room_keys/keys</c>. Returns null if the entry is malformed,
    /// fails MAC/decryption, or its Megolm session ID does not match <paramref name="sessionId"/>.
    /// </summary>
    public static InboundGroupSession? DecryptSession(Curve25519KeyPair backupKey, string roomId, string sessionId, JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("session_data", out var sessionData) || sessionData.ValueKind != JsonValueKind.Object ||
            GetString(sessionData, "ephemeral") is not { } ephemeralBase64 ||
            GetString(sessionData, "ciphertext") is not { } ciphertextBase64 ||
            GetString(sessionData, "mac") is not { } macBase64)
            return null;

        try
        {
            var ephemeralPublicKey = CryptoPrimitives.FromBase64(ephemeralBase64);
            var ciphertext = CryptoPrimitives.FromBase64(ciphertextBase64);
            var mac = CryptoPrimitives.FromBase64(macBase64);
            if (ephemeralPublicKey.Length != 32 || mac.Length != 8)
                return null;

            var shared = backupKey.Agree(ephemeralPublicKey);
            var (aesKey, macKey, iv) = DeriveKeys(shared);
            var expectedMac = CryptoPrimitives.Hmac(macKey, ReadOnlySpan<byte>.Empty)[..8];
            if (!CryptographicOperations.FixedTimeEquals(expectedMac, mac))
                return null;

            var plaintext = CryptoPrimitives.AesDecrypt(aesKey, iv, ciphertext);
            using var document = JsonDocument.Parse(plaintext);
            var payload = document.RootElement;
            if (payload.ValueKind != JsonValueKind.Object ||
                GetString(payload, "algorithm") != EncryptionEngine.MegolmAlgorithm ||
                GetString(payload, "sender_key") is not { } senderKey ||
                GetString(payload, "session_key") is not { } sessionKey)
                return null;

            var megolm = MegolmInboundSession.FromExport(sessionKey);
            if (megolm.SessionId != sessionId)
                return null;

            string? senderEd25519 = null;
            if (payload.TryGetProperty("sender_claimed_keys", out var claimed) && claimed.ValueKind == JsonValueKind.Object)
                senderEd25519 = GetString(claimed, "ed25519");

            return new InboundGroupSession
            {
                RoomId = roomId,
                SenderUserId = null,
                SenderKey = senderKey,
                SenderEd25519Key = senderEd25519,
                Export = megolm.Export(),
                SenderCrossSigned = true
            };
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static (byte[] AesKey, byte[] MacKey, byte[] Iv) DeriveKeys(byte[] sharedSecret)
    {
        var keys = CryptoPrimitives.Hkdf(sharedSecret, HkdfSalt, "", 80);
        return (keys[..32], keys[32..64], keys[64..80]);
    }

    private static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
           value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
