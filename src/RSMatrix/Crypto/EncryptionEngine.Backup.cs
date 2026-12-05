using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Crypto;

/// <summary>
/// Server-side key backup: creating a backup version, restoring older Megolm sessions after verification, and
/// uploading new sessions in batches.
/// </summary>
internal sealed partial class EncryptionEngine
{
    private const int BackupUploadBatchSize = 50;

    private (string Version, byte[] PublicKey)? _activeBackup;
    private bool _backupDisabled;
    private bool _backupChecked;

    /// <summary>
    /// Creates a new Curve25519 backup key and registers a new backup version on the server, signed with the account's
    /// master key. Marks the backup enabled in <c>m.key_backup</c> account data.
    /// </summary>
    private async Task<Curve25519KeyPair> CreateBackupAsync(Ed25519KeyPair master, CancellationToken cancellationToken = default)
    {
        var backupKey = Curve25519KeyPair.Generate();
        var body = new JsonObject
        {
            ["algorithm"] = KeyBackup.Algorithm,
            ["auth_data"] = KeyBackup.CreateAuthData(backupKey, _userId, master)
        };
        var response = await RequestAsync("Creating server key backup", "/_matrix/client/v3/room_keys/version",
            HttpMethod.Post, body, retry: true, cancellationToken).ConfigureAwait(false);
        var version = GetString(response, "version");

        _store.Data.Secrets[KeyBackup.SecretName] = CryptoPrimitives.ToBase64(backupKey.PrivateKey);
        _store.Data.BackupVersion = version;
        _store.Data.BackupRestoredVersion = version;
        foreach (var session in _store.Data.InboundGroupSessions.Values)
            session.BackedUpVersion = null;
        _store.Save();

        _activeBackup = version != null ? (version, backupKey.PublicKey) : null;
        _backupDisabled = false;
        _backupChecked = true;

        await PutAccountDataAsync(KeyBackup.PreferenceAccountDataType, new JsonObject { ["enabled"] = true }, cancellationToken)
            .ConfigureAwait(false);
        if (version != null)
            Logger.LogInformation("Created server key backup version {Version}.", version);
        return backupKey;
    }

    /// <summary>
    /// Downloads and imports Megolm sessions from the server key backup when this device holds the matching backup key
    /// and has not restored the current backup version yet. Transient errors are logged and retried later.
    /// </summary>
    private async Task TryRestoreBackupAsync(CancellationToken cancellationToken = default)
    {
        if (State != EncryptionState.Operational)
            return;
        if (KeyBackup.TryParsePrivateKey(_store.Data.Secrets.GetValueOrDefault(KeyBackup.SecretName)) is not { } backupKey)
            return;
        try
        {
            var resolved = await ResolveActiveBackupAsync(backupKey, cancellationToken).ConfigureAwait(false);
            if (resolved == null)
                return;
            var (version, _) = resolved.Value;
            if (_store.Data.BackupRestoredVersion == version)
                return;

            var response = await RequestAsync("Restoring room keys from server backup",
                $"/_matrix/client/v3/room_keys/keys?version={Uri.EscapeDataString(version)}",
                HttpMethod.Get, null, retry: false, cancellationToken).ConfigureAwait(false);

            var restoredCount = 0;
            if (response.TryGetProperty("rooms", out var rooms) && rooms.ValueKind == JsonValueKind.Object)
            {
                foreach (var roomEntry in rooms.EnumerateObject())
                {
                    if (roomEntry.Value.ValueKind != JsonValueKind.Object ||
                        !roomEntry.Value.TryGetProperty("sessions", out var sessions) || sessions.ValueKind != JsonValueKind.Object)
                        continue;
                    foreach (var sessionEntry in sessions.EnumerateObject())
                    {
                        var restored = KeyBackup.DecryptSession(backupKey, roomEntry.Name, sessionEntry.Name, sessionEntry.Value);
                        if (restored == null)
                            continue;
                        if (MergeRestoredSession(sessionEntry.Name, restored, version))
                            restoredCount++;
                    }
                }
            }

            _store.Data.BackupRestoredVersion = version;
            _store.Save();
            Logger.LogInformation("Restored {Count} room key(s) from server backup version {Version}.", restoredCount, version);
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Could not restore room keys from server backup. Will retry later.");
        }
    }

    private bool MergeRestoredSession(string sessionId, InboundGroupSession restored, string version)
    {
        if (_store.Data.InboundGroupSessions.TryGetValue(sessionId, out var existing))
        {
            if (existing.RoomId != restored.RoomId || existing.SenderKey != restored.SenderKey)
                return false;
            if (existing.Session.FirstKnownIndex <= restored.Session.FirstKnownIndex)
            {
                if (existing.SenderCrossSigned == true && existing.Session.FirstKnownIndex == restored.Session.FirstKnownIndex)
                    existing.BackedUpVersion = version;
                return false;
            }
            restored.SenderUserId = existing.SenderUserId;
            restored.SenderEd25519Key ??= existing.SenderEd25519Key;
        }
        restored.BackedUpVersion = version;
        _store.Data.InboundGroupSessions[sessionId] = restored;
        return true;
    }

    /// <summary>Uploads local cross-signed Megolm sessions that haven't been backed up to the active backup version yet.</summary>
    private async Task TryUploadPendingBackupKeysAsync(CancellationToken cancellationToken = default)
    {
        if (State != EncryptionState.Operational || _backupDisabled)
            return;
        if (KeyBackup.TryParsePrivateKey(_store.Data.Secrets.GetValueOrDefault(KeyBackup.SecretName)) is not { } backupKey)
            return;

        try
        {
            if (_activeBackup == null)
            {
                if (_backupChecked)
                    return;
                await ResolveActiveBackupAsync(backupKey, cancellationToken).ConfigureAwait(false);
                if (_activeBackup == null || _backupDisabled)
                    return;
            }

            var (version, publicKey) = _activeBackup.Value;
            var pending = _store.Data.InboundGroupSessions
                .Where(kv => kv.Value.SenderCrossSigned == true && kv.Value.BackedUpVersion != version)
                .ToList();
            if (pending.Count == 0)
                return;

            foreach (var batch in pending.Chunk(BackupUploadBatchSize))
            {
                var rooms = new JsonObject();
                foreach (var (sessionId, session) in batch)
                {
                    if (rooms[session.RoomId] is not JsonObject roomObj)
                    {
                        roomObj = new JsonObject { ["sessions"] = new JsonObject() };
                        rooms[session.RoomId] = roomObj;
                    }
                    roomObj["sessions"]![sessionId] = KeyBackup.EncryptSession(publicKey, session);
                }

                await RequestAsync("Uploading room keys to server backup",
                    $"/_matrix/client/v3/room_keys/keys?version={Uri.EscapeDataString(version)}",
                    HttpMethod.Put, new JsonObject { ["rooms"] = rooms }, retry: false, cancellationToken).ConfigureAwait(false);

                foreach (var (_, session) in batch)
                    session.BackedUpVersion = version;
                _store.Save();
            }
            Logger.LogDebug("Uploaded {Count} room key(s) to server backup version {Version}.", pending.Count, version);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_WRONG_ROOM_KEYS_VERSION")
        {
            _activeBackup = null;
            _backupChecked = false;
            Logger.LogInformation("Server key backup version changed; re-checking on next sync.");
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Uploading room keys to server backup failed. Will retry after the next sync.");
        }
    }

    /// <summary>
    /// Queries the server's latest backup version and checks that it matches our trusted backup private key.
    /// Also reads the <c>m.key_backup</c> preference (v1.19).
    /// </summary>
    private async Task<(string Version, byte[] PublicKey)?> ResolveActiveBackupAsync(Curve25519KeyPair backupKey,
        CancellationToken cancellationToken)
    {
        _backupChecked = true;
        _backupDisabled = await IsBackupDisabledAsync(cancellationToken).ConfigureAwait(false);

        JsonElement response;
        try
        {
            response = await RequestAsync("Reading server key backup version", "/_matrix/client/v3/room_keys/version",
                HttpMethod.Get, null, retry: false, cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_NOT_FOUND")
        {
            _activeBackup = null;
            return null;
        }

        if (GetString(response, "algorithm") != KeyBackup.Algorithm ||
            GetString(response, "version") is not { Length: > 0 } version ||
            !response.TryGetProperty("auth_data", out var authData) ||
            !KeyBackup.MatchesPublicKey(backupKey, authData))
        {
            Logger.LogWarning("The server's key backup does not match this device's backup key.");
            _activeBackup = null;
            return null;
        }

        _store.Data.BackupVersion = version;
        _activeBackup = (version, backupKey.PublicKey);
        return _activeBackup;
    }

    private async Task<bool> IsBackupDisabledAsync(CancellationToken cancellationToken)
    {
        var pref = await GetAccountDataAsync(KeyBackup.PreferenceAccountDataType, cancellationToken).ConfigureAwait(false);
        return pref is { ValueKind: JsonValueKind.Object } obj &&
               obj.TryGetProperty("enabled", out var enabled) &&
               enabled.ValueKind == JsonValueKind.False;
    }

    private void ResetBackupState()
    {
        _activeBackup = null;
        _backupChecked = false;
        _backupDisabled = false;
    }
}
