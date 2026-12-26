using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RSMatrix.Crypto;

/// <summary>Everything the device needs to keep across restarts. Contains private keys.</summary>
internal sealed class EncryptionStoreData
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    public required string UserId { get; init; }
    public required string DeviceId { get; init; }
    public required OlmAccount Account { get; init; }
    public bool DeviceKeysUploaded { get; set; }
    /// <summary>Olm sessions, keyed by the other device's Curve25519 identity key.</summary>
    public Dictionary<string, List<OlmSession>> OlmSessions { get; init; } = [];
    /// <summary>Megolm sessions for decrypting room messages, keyed by session ID.</summary>
    public ConcurrentDictionary<string, InboundGroupSession> InboundGroupSessions { get; init; } = new();
    /// <summary>The master cross-signing key we last accepted for each other user, so we notice when it changes.</summary>
    public Dictionary<string, string> PinnedMasterKeys { get; init; } = [];
    /// <summary>Other users whose pinned master key was previously verified by our user-signing key.</summary>
    public HashSet<string> VerifiedUsers { get; init; } = [];
    /// <summary>
    /// The account's master cross-signing key that this device verified (by setting up or resetting encryption,
    /// unlocking secret storage with the recovery key, or verifying with another verified device).
    /// </summary>
    public string? VerifiedMasterKey { get; set; }
    /// <summary>
    /// The account's secrets this device holds, by secret name, as secret storage and secret sharing carry them: the
    /// private cross-signing keys (<c>m.cross_signing.*</c>) and the key backup private key
    /// (<c>m.megolm_backup.v1</c>), all unpadded base64. Only on a verified device.
    /// </summary>
    public Dictionary<string, string> Secrets { get; init; } = [];
    /// <summary>The server-side key backup version this device last verified against its backup key.</summary>
    public string? BackupVersion { get; set; }
    /// <summary>The server-side key backup version whose keys this device has already restored.</summary>
    public string? BackupRestoredVersion { get; set; }
    /// <summary>Legacy sync token kept only for migrating older stores; new saves leave it out and reuse <c>session.json</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastSyncToken { get; set; }
    /// <summary>Tracked users' device lists and cross-signing identities, persisted across restarts.</summary>
    public Dictionary<string, TrackedUserDevices> TrackedUsers { get; init; } = [];
    /// <summary>Ed25519 signing keys pinned per device (<c>userId|deviceId</c>), persisted so a changed device key is rejected across restarts.</summary>
    public Dictionary<string, string> PinnedSigningKeys { get; init; } = [];
    /// <summary>IDs of all rooms we saw encrypted. They stay encrypted, even if the server stops saying so.</summary>
    public ImmutableHashSet<string> EncryptedRooms { get; set; } = [];
}

/// <summary>Persisted device list and cross-signing identity for one tracked user.</summary>
internal sealed class TrackedUserDevices
{
    /// <summary>True when the user's devices changed and must be queried again before use.</summary>
    public bool Outdated { get; set; } = true;
    public UserIdentity? Identity { get; set; }
    /// <summary>Whether our account's user-signing key signed <see cref="Identity"/>'s master key on the last query.</summary>
    public bool IsVerified { get; set; }
    public List<StoredDeviceKeys> Devices { get; set; } = [];
}

internal sealed record StoredDeviceKeys(string DeviceId, string Curve25519, string Ed25519, bool IsCrossSigned, string? DisplayName = null);

/// <summary>A received Megolm session and who it came from.</summary>
internal sealed class InboundGroupSession
{
    public required string RoomId { get; init; }
    /// <summary>Only a direct room key or our own session establishes a sender. Never populated from backup.</summary>
    public string? SenderUserId { get; init; }
    /// <summary>The sending device's Curve25519 key. For backup-only sessions this is a claim.</summary>
    public required string SenderKey { get; init; }
    /// <summary>Ed25519 signing key of the sending device, included when backing up the session.</summary>
    public string? SenderEd25519Key { get; init; }
    /// <summary>The unsigned Megolm export, starting at the earliest index we can decrypt.</summary>
    public required string Export { get; init; }
    /// <summary>Whether the owner cross-signed the device that shared this session directly.</summary>
    public bool? SenderCrossSigned { get; set; }
    /// <summary>The server-side backup version this session has been uploaded to or restored from.</summary>
    public string? BackedUpVersion { get; set; }

    [JsonIgnore]
    public bool IsBackupOnly => SenderUserId == null;
    // Older stores also set SenderCrossSigned for backup-only sessions, which have no sender ID.
    [JsonIgnore]
    public bool HasConfirmedSender => !IsBackupOnly && SenderCrossSigned == true;

    [JsonIgnore]
    public MegolmInboundSession Session => _session ??= MegolmInboundSession.FromExport(Export);
    private MegolmInboundSession? _session;

    /// <summary>Keep the earliest usable key and the sender confirmed by direct delivery, in either order.</summary>
    public InboundGroupSession Merge(InboundGroupSession incoming)
    {
        if (!Session.IsConnectedTo(incoming.Session))
            return IsBackupOnly && !incoming.IsBackupOnly ? incoming : this;
        // Any room member can pass on a key they received, so a conflicting owner must not replace what we have.
        if (RoomId != incoming.RoomId || SenderKey != incoming.SenderKey ||
            (!IsBackupOnly && !incoming.IsBackupOnly && SenderUserId != incoming.SenderUserId))
            return this;

        var earlier = Session.FirstKnownIndex < incoming.Session.FirstKnownIndex ? this : incoming;
        // Messages from an unconfirmed direct sender are hidden, so restored history stays backup-only until one is confirmed.
        var sender = HasConfirmedSender || (IsBackupOnly && !incoming.HasConfirmedSender) ? this : incoming;
        return new InboundGroupSession
        {
            RoomId = RoomId,
            SenderKey = SenderKey,
            SenderUserId = sender.SenderUserId,
            SenderEd25519Key = sender.SenderEd25519Key,
            SenderCrossSigned = sender.IsBackupOnly ? null : sender.HasConfirmedSender,
            Export = earlier.Export,
            BackedUpVersion = earlier.BackedUpVersion
        };
    }
}

/// <summary>
/// One JSON file in the user's folder of the store directory. The session store's lock keeps other clients away.
/// </summary>
internal sealed class EncryptionStore
{
    private const string StoreFileName = "encryption.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly string _path;

    public EncryptionStoreData Data { get; }

    private EncryptionStore(string path, EncryptionStoreData data)
    {
        _path = path;
        Data = data;
    }

    /// <summary>Creates a store with a new account, replacing what the directory held before.</summary>
    public static EncryptionStore Create(string directory, string userId, string deviceId)
    {
        PrivateFiles.CreateDirectory(directory);
        var store = new EncryptionStore(Path.Combine(directory, StoreFileName),
            new EncryptionStoreData { UserId = userId, DeviceId = deviceId, Account = OlmAccount.Create() });
        store.Save();
        return store;
    }

    /// <summary>Loads the store, or creates it if there is none. Throws if it belongs to another user or device.</summary>
    public static EncryptionStore Open(string directory, string userId, string deviceId)
    {
        var path = Path.Combine(directory, StoreFileName);
        if (!File.Exists(path))
            return Create(directory, userId, deviceId);

        var data = PrivateFiles.ReadVersionedJson<EncryptionStoreData>(path, EncryptionStoreData.CurrentVersion, JsonOptions,
            "encryption store");
        if (data.UserId != userId || data.DeviceId != deviceId)
            throw new InvalidOperationException($"The encryption store {path} belongs to {data.UserId} with device {data.DeviceId}.");
        return new EncryptionStore(path, data);
    }

    public static void Delete(string directory) => File.Delete(Path.Combine(directory, StoreFileName));

    public void Save() => PrivateFiles.WriteAtomically(_path, stream => JsonSerializer.Serialize(stream, Data, JsonOptions));
}
