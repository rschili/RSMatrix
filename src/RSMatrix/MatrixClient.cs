using System.Net;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Models;
using RSMatrix.Http;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RSMatrix.Crypto;

namespace RSMatrix;

/// <summary>
/// The low level class for interacting with the Matrix server.
/// </summary>
public sealed class MatrixClient : IAsyncDisposable
{
    internal ILogger Logger => HttpClientParameters.Logger;
    /// <summary>
    /// The logged-in user. Its presence and status text are what the server reports, which is what others see; they can
    /// differ from what <see cref="SetPresenceAsync"/> asked for, for example while another device of the user is online.
    /// </summary>
    public User CurrentUser { get; }
    internal IList<SpecVersion> SupportedSpecVersions { get; }
    internal static SpecVersion CurrentSpecVersion { get; } = new SpecVersion(1, 19, null, null);

    /// <summary>The Matrix spec version RSMatrix is built for, like "v1.19".</summary>
    public static string TargetSpecVersion => CurrentSpecVersion.VersionString;

    /// <summary>
    /// The Matrix spec versions the server supports, oldest first, like "r0.6.1", "v1.1" … "v1.12". Read once at login and
    /// resume. Entries in a format RSMatrix doesn't know are left out.
    /// </summary>
    public IReadOnlyList<string> ServerSpecVersions => SupportedSpecVersions.Select(v => v.VersionString).ToList();

    /// <summary>The homeserver's address, like https://matrix.example.org.</summary>
    public Uri Homeserver => new(HttpClientParameters.BaseUri);
    internal HttpClientParameters HttpClientParameters { get; private set; }
    internal Capabilities ServerCapabilities { get; private set; }

    internal Filter? Filter { get; private set; }

    /// <summary>
    /// The largest file in bytes the server accepts, read once at login and resume. Null when the server doesn't say.
    /// Sending a larger file throws <see cref="MatrixResponseException"/> with M_TOO_LARGE.
    /// </summary>
    public long? MaxUploadSize { get; internal set; }

    /// <summary>Set when the client was logged in with a store directory.</summary>
    internal EncryptionEngine? Encryption { get; set; }

    /// <summary>
    /// Whether this client can read and send in encrypted rooms. Encryption needs a store directory, and the device takes
    /// part only after <see cref="SetUpEncryptionAsync"/>, <see cref="VerifyWithRecoveryKeyAsync"/>,
    /// <see cref="RequestDeviceVerificationAsync"/> or <see cref="ResetEncryptionAsync"/>: these publish its keys, logging
    /// in doesn't. Clients that follow the spec only share keys with devices verified with the account's keys, and only show
    /// encrypted messages from them, so this device works in encrypted rooms once it is <see cref="EncryptionState.Operational"/>.
    /// When another client sets up or resets the account's encryption, <see cref="Updates"/> reports <see cref="EncryptionChanged"/>.
    /// </summary>
    public EncryptionState EncryptionState => Encryption?.State ?? EncryptionState.NoStore;

    /// <summary>
    /// Creates the account's encryption keys, stores them on the server protected by a new recovery key, and verifies
    /// this device. Only for an account without keys (<see cref="EncryptionState.AccountNotSetUp"/>). Returns the recovery
    /// key: show it to the user. Other devices of the account can be verified with it, and it is the only way back to
    /// encrypted messages when no verified device is left. Nobody can recover it.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The client has no store directory, the account already has keys (<see cref="ResetEncryptionAsync"/> replaces them),
    /// or the server refused the keys.
    /// </exception>
    public Task<string> SetUpEncryptionAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return RequireEncryption().SetUpEncryptionAsync();
    }

    /// <summary>
    /// Replaces the account's encryption keys and recovery key with new ones, and verifies this device. For when the
    /// recovery key is lost and no verified device is left. Returns the new recovery key.
    /// </summary>
    /// <remarks>
    /// This device can't read older encrypted messages it doesn't hold the keys for. Other devices of the account are no
    /// longer verified and get <see cref="EncryptionChanged"/>. Other users' clients see that the account's keys changed.
    /// Servers ask for the password before they replace keys; servers that want a confirmation in the browser instead
    /// are not supported.
    /// </remarks>
    /// <exception cref="ArgumentException">The server refused the password.</exception>
    /// <exception cref="InvalidOperationException">The client has no store directory, or the server refused the new keys.</exception>
    public Task<string> ResetEncryptionAsync(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return RequireEncryption().ResetEncryptionAsync(password);
    }

    /// <summary>
    /// Verifies this device with the account's recovery key, in the format clients show it ("EsTc oGp8 ..."; spaces don't
    /// matter). Does nothing when the device is verified already.
    /// </summary>
    /// <exception cref="ArgumentException">The recovery key is malformed or doesn't belong to the account.</exception>
    /// <exception cref="InvalidOperationException">
    /// The client has no store directory, the account has no keys, its keys aren't stored under a recovery key (for
    /// example when another client created them without one), or the server refused the signature.
    /// </exception>
    public Task VerifyWithRecoveryKeyAsync(string recoveryKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recoveryKey);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return RequireEncryption().VerifyWithRecoveryKeyAsync(recoveryKey);
    }

    /// <summary>
    /// Asks the account's other verified devices to verify this one by comparing emojis, for a device in
    /// <see cref="EncryptionState.DeviceNotVerified"/>. The first device to accept takes part. Returns once the request is
    /// sent; <see cref="DeviceVerification.GetEmojisAsync"/> waits for the other device.
    /// </summary>
    /// <remarks>Only one verification runs at a time. Dispose the returned verification to cancel it.</remarks>
    /// <exception cref="InvalidOperationException">
    /// The client has no store directory, the device is verified already, the account has no keys, another verification
    /// is running, or the account has no other verified device.
    /// </exception>
    public Task<DeviceVerification> RequestDeviceVerificationAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return RequireEncryption().RequestOwnDeviceVerificationAsync(cancellationToken);
    }

    /// <summary>
    /// The current user's devices, this one first, then by last activity. The list isn't kept up to date; load it again
    /// to see changes.
    /// </summary>
    public async Task<IReadOnlyList<Device>> GetDevicesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var response = await MatrixHelper.GetDevicesAsync(HttpClientParameters, cancellationToken).ConfigureAwait(false);
        var verified = Encryption != null
            ? await Encryption.GetVerifiedOwnDeviceIdsAsync().WaitAsync(cancellationToken).ConfigureAwait(false)
            : new HashSet<string>();
        return response.Devices
            .Select(d => new Device(d.DeviceId, string.IsNullOrWhiteSpace(d.DisplayName) ? null : d.DisplayName,
                d.LastSeenTs is { } lastSeen ? DateTimeOffset.FromUnixTimeMilliseconds(lastSeen) : null, d.LastSeenIp,
                d.DeviceId == _deviceId, verified.Contains(d.DeviceId)))
            .OrderByDescending(d => d.IsCurrent)
            .ThenByDescending(d => d.LastSeen ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>Changes the name of one of the current user's devices, this one included.</summary>
    public Task RenameDeviceAsync(string deviceId, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return MatrixHelper.PutDeviceDisplayNameAsync(HttpClientParameters, deviceId, name.Trim(), cancellationToken);
    }

    /// <summary>
    /// Signs out another device of the current user and deletes it, with its encryption keys. A device that is gone
    /// already counts as deleted. Servers ask for the password; servers that want a confirmation in the browser instead
    /// are not supported. <see cref="LogoutAsync"/> signs out this device.
    /// </summary>
    /// <exception cref="ArgumentException">The server refused the password.</exception>
    /// <exception cref="InvalidOperationException">
    /// The device is this one, or the server wants a confirmation other than the password.
    /// </exception>
    public async Task DeleteDeviceAsync(string deviceId, string password, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrEmpty(password);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (deviceId == _deviceId)
            throw new InvalidOperationException("This is the client's own device. LogoutAsync signs it out.");
        try
        {
            await UserInteractiveAuth.SendWithPasswordAsync(
                auth => MatrixHelper.DeleteDeviceAsync(HttpClientParameters, deviceId, auth, cancellationToken),
                CurrentUser.UserId.Full, password, "delete a device").ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_NOT_FOUND")
        {
            Logger.LogInformation("Device {DeviceId} was deleted already.", deviceId);
            return;
        }
        Logger.LogInformation("Deleted device {DeviceId}.", deviceId);
    }

    private EncryptionEngine RequireEncryption()
        => Encryption ?? throw new InvalidOperationException("Encryption needs a store directory; log in with one.");

    internal void ReportEncryptionChanged(EncryptionState state) => _updates.Writer.TryWrite(new EncryptionChanged(state));

    internal void ReportRequest(DeviceVerificationRequest request) => _updates.Writer.TryWrite((Request)request);

    private ConcurrentDictionary<string, Room> _rooms = new(StringComparer.Ordinal);
    /// <summary>The direct chats m.direct lists, room IDs by the user ID of the other person. See <see cref="Room.IsDirect"/>.</summary>
    private ImmutableDictionary<string, ImmutableList<string>> _directRooms = ImmutableDictionary<string, ImmutableList<string>>.Empty;
    /// <summary>Completed by the first sync after which their condition holds, see <see cref="WaitForSyncAsync"/>.</summary>
    private readonly ConcurrentDictionary<TaskCompletionSource, Func<bool>> _syncWaiters = new();

    private ConcurrentDictionary<string, User> _users = new(StringComparer.Ordinal);

    /// <summary>
    /// The rooms the current user is in, without spaces and without upgraded rooms whose new room the user joined (see
    /// <see cref="Room.IsReplaced"/>). Filled by the first sync before <see cref="LoginAsync"/> and
    /// <see cref="ResumeAsync"/> return; it loads no further data per room. Changes come as <see cref="RoomChanged"/>.
    /// </summary>
    public IReadOnlyList<Room> Rooms => _rooms.Values.Where(IsListed).ToList();

    private static bool IsListed(Room room) => room.IsJoined && room.Space == null && !room.IsReplaced;

    /// <summary>
    /// The spaces the current user is in, in the order the user set in another client, then by name. Subspaces are
    /// listed like other spaces. Filled by the first sync like <see cref="Rooms"/>. Changes come as <see cref="SpaceChanged"/>.
    /// </summary>
    public IReadOnlyList<Space> Spaces => SortSpaces(_rooms.Values.Where(room => room.IsJoined).Select(room => room.Space).OfType<Space>());

    /// <summary>Whether the first sync of this session was handled. It fills in the rooms without reporting changes.</summary>
    private bool _hasSynced;
    /// <summary>
    /// False while handling a sync without a sync position. It fills the rooms' message cache, but its messages and
    /// their decryption failures happened before the login and aren't reported.
    /// </summary>
    private bool _reportMessages = true;
    /// <summary>Completes with null once the first sync was handled, or with the error that ended the sync before.</summary>
    private readonly TaskCompletionSource<Exception?> _firstSyncHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<Update> _updates = Channel.CreateUnbounded<Update>();

    /// <summary>Limits how many messages load their reactions from the server at once.</summary>
    internal SemaphoreSlim ReactionRequests { get; } = new(4, 4);

    /// <summary>
    /// Everything the client receives: new messages, edits, deletions, reactions, room changes, requests like invites, and problems the client keeps
    /// running through, like messages it could not decrypt. Read it continuously; the channel is unbounded and the sync
    /// never waits for the reader. It completes when the client is disposed and throws the error that ended the
    /// session, like <see cref="SessionEndedException"/>, <see cref="PasswordRequiredException"/> or <see cref="AccountLockedException"/>.
    /// Transient failures are retried with the existing session.
    /// </summary>
    public ChannelReader<Update> Updates => _updates.Reader;

    private volatile bool _isOnline = true;

    /// <summary>
    /// Whether the last sync with the server succeeded. <see cref="ConnectionChanged"/> reports each change. False once
    /// the client stopped.
    /// </summary>
    public bool IsOnline => _isOnline;

    /// <summary>
    /// Sets whether others see the current user online, away or offline. The client repeats it with every sync, so it
    /// stays until changed; with a store, a resumed session starts with it too. The server may still show something
    /// else, see <see cref="CurrentUser"/>. Servers don't mark a syncing client as away on their own; apps that want that
    /// call this after some idle time.
    /// </summary>
    public Task SetPresenceAsync(Presence presence, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(presence))
            throw new ArgumentOutOfRangeException(nameof(presence));
        _requestedPresence = presence;
        return PutPresenceAsync(cancellationToken);
    }

    /// <summary>Sets a text others see with the current user's presence, like "lunch". Null clears it.</summary>
    public Task SetStatusMessageAsync(string? statusMessage, CancellationToken cancellationToken = default)
    {
        _requestedStatusMessage = string.IsNullOrEmpty(statusMessage) ? null : statusMessage;
        return PutPresenceAsync(cancellationToken);
    }

    /// <summary>Sets the current user's name in their profile. The server shows it in every room they're in.</summary>
    public async Task SetDisplayNameAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        await MatrixHelper.PutProfileFieldAsync(HttpClientParameters, CurrentUser.UserId, "displayname", name, cancellationToken)
            .ConfigureAwait(false);
        lock (CurrentUser)
            CurrentUser.ProfileName = name;
    }

    /// <summary>
    /// Uploads a picture and sets it in the current user's profile. The server shows it in every room they're in. The SDK
    /// doesn't change images: scale them down before, if needed.
    /// </summary>
    /// <exception cref="MatrixResponseException">M_TOO_LARGE: the picture is over <see cref="MaxUploadSize"/>.</exception>
    public async Task SetAvatarAsync(Stream content, string mimeType, string? fileName = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var (file, _) = await MediaHelper.UploadAsync(HttpClientParameters, content, mimeType, fileName, encrypt: false, MaxUploadSize,
            cancellationToken).ConfigureAwait(false);
        var url = file.Uri.ToString();
        await MatrixHelper.PutProfileFieldAsync(HttpClientParameters, CurrentUser.UserId, "avatar_url", url, cancellationToken)
            .ConfigureAwait(false);
        lock (CurrentUser)
            CurrentUser.AvatarUrl = url;
    }

    /// <summary>Removes the picture from the current user's profile.</summary>
    public async Task RemoveAvatarAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        // Deleting a profile field came with v1.16. Before, an empty value removed it.
        if (SupportedSpecVersions.Any(v => v.CompareTo(ProfileFieldDeletionVersion) >= 0))
            await MatrixHelper.DeleteProfileFieldAsync(HttpClientParameters, CurrentUser.UserId, "avatar_url", cancellationToken).ConfigureAwait(false);
        else
            await MatrixHelper.PutProfileFieldAsync(HttpClientParameters, CurrentUser.UserId, "avatar_url", "", cancellationToken).ConfigureAwait(false);
        lock (CurrentUser)
            CurrentUser.AvatarUrl = null;
    }

    private static readonly SpecVersion ProfileFieldDeletionVersion = new(1, 16, null, null);

    private ImmutableHashSet<MatrixId> _ignoredUsers = [];

    /// <summary>
    /// The users the current user ignores, from m.ignored_user_list. The server sends no more events from them except
    /// room state, and drops their invites; the client hides their messages and reactions it already holds. Changes
    /// from other apps come as <see cref="IgnoredUsersChanged"/>.
    /// </summary>
    public IReadOnlySet<MatrixId> IgnoredUsers => _ignoredUsers;

    internal bool IsIgnored(MatrixId userId) => _ignoredUsers.Count > 0 && _ignoredUsers.Contains(userId);

    internal bool IsIgnored(string userId)
        => _ignoredUsers.Count > 0 && UserId.TryParse(userId, out var id) && id != null && _ignoredUsers.Contains(id);

    /// <summary>
    /// Ignores a user in every room. Their messages and reactions disappear from what the client returns right away;
    /// apps load their timelines again to drop what they show.
    /// </summary>
    public Task IgnoreUserAsync(MatrixId userId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        if (userId.Equals(CurrentUser.UserId))
            throw new ArgumentException("Users can't ignore themselves.", nameof(userId));
        return ChangeIgnoredUsersAsync(userId, ignore: true, cancellationToken);
    }

    /// <summary>
    /// Stops ignoring a user. Messages the client still holds come back; the server doesn't send those it held back
    /// while the user was ignored.
    /// </summary>
    public Task UnignoreUserAsync(MatrixId userId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        return ChangeIgnoredUsersAsync(userId, ignore: false, cancellationToken);
    }

    private async Task ChangeIgnoredUsersAsync(MatrixId userId, bool ignore, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        // Starts from the server's copy, so entries other apps added meanwhile stay.
        var current = await MatrixHelper.GetAccountDataAsync(HttpClientParameters, CurrentUser.UserId, "m.ignored_user_list", cancellationToken)
            .ConfigureAwait(false);
        var content = current is { ValueKind: JsonValueKind.Object } existing ? JsonObject.Create(existing)! : new JsonObject();
        if (content["ignored_users"] is not JsonObject users)
            content["ignored_users"] = users = [];
        if (ignore != users.ContainsKey(userId.Full))
        {
            if (ignore)
                users[userId.Full] = new JsonObject();
            else
                users.Remove(userId.Full);
            await MatrixHelper.PutAccountDataAsync(HttpClientParameters, CurrentUser.UserId, "m.ignored_user_list", content, cancellationToken)
                .ConfigureAwait(false);
        }
        _ignoredUsers = ToUserIds(users.Select(user => user.Key));
    }

    /// <summary>The user IDs in m.ignored_user_list.</summary>
    private static ImmutableHashSet<MatrixId> ReadIgnoredUsers(JsonElement? content)
        => content is { ValueKind: JsonValueKind.Object } list && list.TryGetProperty("ignored_users", out var users)
            && users.ValueKind == JsonValueKind.Object ? ToUserIds(users.EnumerateObject().Select(user => user.Name)) : [];

    /// <summary>Invalid user IDs are skipped.</summary>
    private static ImmutableHashSet<MatrixId> ToUserIds(IEnumerable<string> userIds)
        => [.. userIds.Select(id => UserId.TryParse(id, out var userId) ? userId : null).OfType<MatrixId>()];

    /// <summary>Reads the current user's name and picture from their profile. Returns whether they changed.</summary>
    private async Task<bool> FetchOwnProfileAsync()
    {
        ProfileResponse response;
        try
        {
            response = await MatrixHelper.GetProfileAsync(HttpClientParameters, CurrentUser.UserId, HttpClientParameters.CancellationToken)
                .ConfigureAwait(false);
        }
        // An account without name or picture may have no profile at all.
        catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            response = new ProfileResponse();
        }
        catch (MatrixResponseException ex) when (!ex.IsTransient)
        {
            Logger.LogWarning(ex, "Could not read our own profile.");
            return false;
        }
        var name = string.IsNullOrWhiteSpace(response.DisplayName) ? null : response.DisplayName;
        var avatarUrl = string.IsNullOrWhiteSpace(response.AvatarUrl) ? null : response.AvatarUrl;
        var user = CurrentUser;
        lock (user)
        {
            if (user.ProfileName == name && user.AvatarUrl == avatarUrl)
                return false;
            user.ProfileName = name;
            user.AvatarUrl = avatarUrl;
            return true;
        }
    }

    private async Task PutPresenceAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        // One at a time, so the last call is the one the server keeps.
        await _presenceRequests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var request = new PresenceRequest { Presence = _requestedPresence, StatusMsg = _requestedStatusMessage };
            await MatrixHelper.PutPresenceAsync(HttpClientParameters, CurrentUser.UserId, request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _presenceRequests.Release();
        }
    }

    // Completes with true when the server confirmed a logout, false when the logout failed.
    private TaskCompletionSource<bool>? _logout;

    // Kept to log in again after a soft logout.
    private string? _password;
    private OptionalUpdates _optionalUpdates = OptionalUpdates.All;
    // What we ask the server to show for us. The presence goes with every sync, since each sync sets it again; both go
    // with each PUT, since the server drops a status text the PUT leaves out.
    private volatile Presence _requestedPresence = Presence.Online;
    private volatile string? _requestedStatusMessage;
    private readonly SemaphoreSlim _presenceRequests = new(1, 1);
    // Null for clients created for tests, which don't own their lifetime.
    private CancellationTokenSource? _lifetime;
    private Task? _syncTask;
    private int _disposed;
    private string? _deviceId;
    private SessionStore? _sessionStore;
    private string? _resumeSyncToken;
    // Our filter without messages, for the sync that loads the current state of a resumed session.
    private string? _currentStateFilter;
    // Set while handling a sync when one of our own member events changed name or picture.
    private bool _ownMemberChanged;

    private MatrixClient(HttpClientParameters parameters,
        MatrixId userId,
        IList<SpecVersion> supportedSpecVersions,
        Capabilities capabilities)
    {
        HttpClientParameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        ArgumentNullException.ThrowIfNull(userId);
        if (userId.Kind != IdKind.User)
            throw new ArgumentException("User ID must be of type 'User'.", nameof(userId));
        CurrentUser = GetOrAddUser(userId);
        SupportedSpecVersions = supportedSpecVersions ?? throw new ArgumentNullException(nameof(supportedSpecVersions));
        ServerCapabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
    }

    /// <summary>
    /// Creates a MatrixClient for testing purposes without connecting to a server.
    /// </summary>
    internal static MatrixClient CreateForTesting(HttpClientParameters parameters, MatrixId userId, string? deviceId = null)
    {
        var versions = new List<SpecVersion> { CurrentSpecVersion };
        var capabilities = new Capabilities();
        return new MatrixClient(parameters, userId, versions, capabilities) { _deviceId = deviceId };
    }

    /// <summary>
    /// Exposes HandleSyncResponseAsync for testing.
    /// </summary>
    internal Task HandleSyncResponseForTestingAsync(SyncResponse response)
        => HandleSyncResponseAsync(response);

    /// <summary>
    /// Returns the session kept in <paramref name="storeDirectory"/> for the user, or null if there is none.
    /// Only reads the session file; doesn't check the session with the server.
    /// </summary>
    /// <param name="storeDirectory">The store directory given to <see cref="LoginAsync"/>.</param>
    /// <param name="userId">The user ID as the server confirmed it, see <see cref="CurrentUser"/>. Compared exactly.</param>
    public static StoredSession? GetStoredSession(string storeDirectory, string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var session = SessionStore.Read(storeDirectory, userId);
        return session == null ? null : new StoredSession(session.UserId, session.DeviceId, new Uri(session.Homeserver), storeDirectory);
    }

    /// <summary>
    /// Logs in with the password and creates a new session. The task finishes after the first sync: <see cref="Rooms"/>
    /// is filled, and messages sent from then on come through <see cref="Updates"/>. Older messages, including the ones
    /// the first sync brings, are in the rooms' history. Dispose the client to disconnect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Failures before the login, like a wrong homeserver or password, throw right away, since they more likely point to
    /// a wrong configuration than to an outage. Once logged in, transient failures (network errors, unavailable server,
    /// rate limits) are retried until the client is disposed.
    /// </para>
    /// <para>
    /// If the server ends the session but allows logging in again (soft logout), the client logs in again with the
    /// password and continues where it stopped. If the server deleted the device, <see cref="Updates"/> faults with
    /// <see cref="SessionEndedException"/>. Other terminal errors fault <see cref="Updates"/> as well.
    /// </para>
    /// </remarks>
    /// <param name="userId">User ID, like @user:example.org.</param>
    /// <param name="password">The account password. The client keeps it in memory to log in again after a soft logout.</param>
    /// <param name="cancellationToken">Cancels connecting. Once connected, the client runs until it is disposed.</param>
    /// <param name="deviceId">
    /// Identifies this client to the server. With a store directory it is optional: the server creates one, and the
    /// store keeps it. Without a store directory it is required; keep it across restarts, or every start creates
    /// another device on the account.
    /// </param>
    /// <param name="deviceDisplayName">The name other clients show for a new device. Defaults to "RSMatrix".</param>
    /// <param name="storeDirectory">
    /// Keeps the session (access token and sync position) and this device's encryption keys, so a restarted client
    /// can continue with <see cref="GetStoredSession"/> and <see cref="ResumeAsync"/>. The files are plain JSON and
    /// contain the access token and private keys; protect the directory like a password file. It holds one session per
    /// user, and only one client at a time can use it. A session the directory held for this user before is replaced;
    /// its device is logged out if the server still knows it. The device publishes no encryption keys until encryption is
    /// set up or verified, see <see cref="EncryptionState"/>. Without a store directory nothing is kept, encrypted
    /// messages are ignored and sending to encrypted rooms throws <see cref="NotSupportedException"/>.
    /// </param>
    /// <param name="homeserver">
    /// The homeserver's URL, like https://matrix.example.org. Without it, the client looks it up through the
    /// .well-known file of the user ID's domain.
    /// </param>
    /// <param name="logger">logger</param>
    /// <param name="recoveryKey">
    /// The account's recovery key, in the format other clients show it ("EsTc oGp8 ..."; spaces don't matter), to verify
    /// this new device when the account has encryption keys. For bots; apps can call
    /// <see cref="VerifyWithRecoveryKeyAsync"/> after logging in. Verifying publishes the device's keys. Without it, the
    /// device stays unverified and publishes no keys; see
    /// <see cref="EncryptionState"/>. A key that doesn't belong to the account makes LoginAsync throw
    /// <see cref="ArgumentException"/>; other reasons the device can't be verified are logged.
    /// </param>
    /// <exception cref="ArgumentException">Provided arguments not valid</exception>
    /// <exception cref="InvalidOperationException">Mostly if connection fails</exception>
    public static Task<MatrixClient> LoginAsync(string userId, string password, CancellationToken cancellationToken,
        string? deviceId = null, string? deviceDisplayName = null, string? storeDirectory = null, Uri? homeserver = null,
        ILogger? logger = null, string? recoveryKey = null, OptionalUpdates optionalUpdates = OptionalUpdates.All)
        => LoginWithHttpClientAsync(userId, password, cancellationToken, deviceId, deviceDisplayName, storeDirectory, homeserver, logger,
            recoveryKey, CreateHttpClient(), (delay, token) => Task.Delay(delay, token), optionalUpdates);

    /// <summary>Takes ownership of <paramref name="httpClient"/>, also when logging in fails.</summary>
    internal static Task<MatrixClient> LoginWithHttpClientAsync(string userId, string password, CancellationToken cancellationToken,
        string? deviceId, string? deviceDisplayName, string? storeDirectory, Uri? homeserver, ILogger? logger,
        string? recoveryKey, HttpClient httpClient, Func<TimeSpan, CancellationToken, Task> retryDelayAsync,
        OptionalUpdates optionalUpdates = OptionalUpdates.All)
        => StartAsync(httpClient, retryDelayAsync, logger, cancellationToken, (http, lifetime) => LoginCoreAsync(http, lifetime,
            userId, password, deviceId, deviceDisplayName, storeDirectory, homeserver, recoveryKey, optionalUpdates));

    /// <summary>
    /// Continues a stored session without logging in, at the stored sync position: messages sent while the client was
    /// offline are delivered after resuming, as many per room as the server includes in one sync. The rest are in the
    /// room's history. The task finishes after the first sync, with <see cref="Rooms"/> filled. Dispose the client to
    /// disconnect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Transient failures (network errors, unavailable server, rate limits) are retried until the client is disposed.
    /// </para>
    /// <para>
    /// If the server ended the session but allows logging in again (soft logout), the client logs in again with
    /// <paramref name="password"/> and the same device, and continues where it stopped. Without a password, ResumeAsync
    /// throws <see cref="PasswordRequiredException"/>, and <see cref="Updates"/> faults with it when that happens
    /// while the client runs. If the server deleted the device, for example after a password change, the store
    /// discards the session and the device's encryption keys, and ResumeAsync throws <see cref="SessionEndedException"/>
    /// (or <see cref="Updates"/> faults with it); log in again with <see cref="LoginAsync"/>.
    /// </para>
    /// <para>
    /// If the server's administrator locked the account, ResumeAsync throws <see cref="AccountLockedException"/>, and
    /// <see cref="Updates"/> faults with it when that happens while the client runs. The stored session stays; resume
    /// again once the lock is lifted.
    /// </para>
    /// </remarks>
    /// <param name="session">The session from <see cref="GetStoredSession"/>.</param>
    /// <param name="cancellationToken">Cancels connecting. Once connected, the client runs until it is disposed.</param>
    /// <param name="password">(optional) The account password, to log in again after a soft logout.</param>
    /// <param name="logger">logger</param>
    /// <param name="recoveryKey">
    /// The account's recovery key, to verify this device if it isn't verified yet. See <see cref="LoginAsync"/>.
    /// </param>
    /// <exception cref="PasswordRequiredException">The server ended the session, and no password was given.</exception>
    /// <exception cref="SessionEndedException">The server deleted the device.</exception>
    /// <exception cref="AccountLockedException">The server's administrator locked the account.</exception>
    /// <exception cref="InvalidOperationException">Mostly if connection fails</exception>
    public static Task<MatrixClient> ResumeAsync(StoredSession session, CancellationToken cancellationToken,
        string? password = null, ILogger? logger = null, string? recoveryKey = null, OptionalUpdates optionalUpdates = OptionalUpdates.All)
        => ResumeWithHttpClientAsync(session, cancellationToken, password, logger, recoveryKey, CreateHttpClient(),
            (delay, token) => Task.Delay(delay, token), optionalUpdates);

    /// <summary>Takes ownership of <paramref name="httpClient"/>, also when resuming fails.</summary>
    internal static Task<MatrixClient> ResumeWithHttpClientAsync(StoredSession session, CancellationToken cancellationToken,
        string? password, ILogger? logger, string? recoveryKey, HttpClient httpClient,
        Func<TimeSpan, CancellationToken, Task> retryDelayAsync, OptionalUpdates optionalUpdates = OptionalUpdates.All)
        => StartAsync(httpClient, retryDelayAsync, logger, cancellationToken, (http, lifetime) => ResumeCoreAsync(http, lifetime,
            session, password, recoveryKey, optionalUpdates));

    private static HttpClient CreateHttpClient()
        => new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) });

    private static async Task<MatrixClient> StartAsync(HttpClient httpClient, Func<TimeSpan, CancellationToken, Task> retryDelayAsync,
        ILogger? logger, CancellationToken cancellationToken,
        Func<HttpClientParameters, CancellationTokenSource, Task<MatrixClient>> startAsync)
    {
        logger ??= NullLogger<MatrixClient>.Instance;
        var lifetime = new CancellationTokenSource();
        try
        {
            MatrixDiagnostics.FromEnvironment.LogSetting(logger);
            HttpClientParameters http = new(httpClient, "", null, logger, lifetime.Token)
            {
                RetryDelayAsync = retryDelayAsync,
                Diagnostics = MatrixDiagnostics.FromEnvironment,
            };
            // The caller's token only cancels connecting. Afterwards, the client runs until it is disposed.
            using (cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), lifetime))
            {
                return await startAsync(http, lifetime).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (ex is not PasswordRequiredException and not SessionEndedException and not AccountLockedException and not OperationCanceledException and not ArgumentException)
                logger.LogError(ex, "Connecting to Matrix failed.");
            httpClient.Dispose();
            lifetime.Dispose();
            throw;
        }
    }

    private static async Task<MatrixClient> LoginCoreAsync(HttpClientParameters http, CancellationTokenSource lifetime,
        string userId, string password, string? deviceId, string? deviceDisplayName, string? storeDirectory, Uri? homeserver,
        string? recoveryKey, OptionalUpdates optionalUpdates)
    {
        var requestedUserId = ParseUserId(userId);
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (deviceId != null && string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device ID cannot be empty.", nameof(deviceId));
        if (deviceId == null && storeDirectory == null)
            throw new ArgumentException("Without a store directory, the device ID is required. Otherwise every start creates another device on the account.", nameof(deviceId));
        if (homeserver != null && (!homeserver.IsAbsoluteUri || (homeserver.Scheme != Uri.UriSchemeHttps && homeserver.Scheme != Uri.UriSchemeHttp)))
            throw new ArgumentException("The homeserver must be an absolute http or https URL, like https://matrix.example.org.", nameof(homeserver));

        // Fail on a busy store before creating a session on the server.
        var store = storeDirectory != null ? SessionStore.Open(storeDirectory, requestedUserId.Full) : null;
        try
        {
            // Without a session that worked before, a failure here is more likely a wrong configuration
            // than an outage, so it is reported right away instead of retried.
            http.BaseUri = homeserver != null ? ToBaseUri(homeserver) : await DiscoverHomeserverAsync(http, requestedUserId).ConfigureAwait(false);
            // Logged out first, so a login with the same device ID creates the device anew instead of taking over its keys.
            if (store?.Session is { } previous)
                await TryLogOutAsync(http with { BaseUri = previous.Homeserver, BearerToken = previous.AccessToken }, previous.DeviceId).ConfigureAwait(false);

            var login = await PasswordLoginAsync(http, requestedUserId, password, deviceId, deviceDisplayName ?? "RSMatrix", retry: false).ConfigureAwait(false);
            if (!UserId.TryParse(login.UserId, out var confirmedUserId) || confirmedUserId == null)
                throw new InvalidOperationException($"The server confirmed the login with an invalid user ID: {login.UserId}");

            // The server may spell the user ID differently than it was given, for example with other letter cases.
            if (store != null && confirmedUserId.Full != store.UserId)
            {
                store.Dispose();
                store = null;
                try
                {
                    store = SessionStore.Open(storeDirectory!, confirmedUserId.Full);
                }
                catch
                {
                    await TryLogOutAsync(http, login.DeviceId).ConfigureAwait(false);
                    throw;
                }
                if (store.Session is { } previousOfConfirmed && previousOfConfirmed.DeviceId != login.DeviceId)
                    await TryLogOutAsync(http with { BaseUri = previousOfConfirmed.Homeserver, BearerToken = previousOfConfirmed.AccessToken },
                        previousOfConfirmed.DeviceId).ConfigureAwait(false);
            }

            EncryptionStore? encryptionStore = null;
            if (store != null)
            {
                encryptionStore = EncryptionStore.Create(store.Directory, confirmedUserId.Full, login.DeviceId);
                store.Save(CreateSessionData(http, confirmedUserId, login.DeviceId, syncToken: null, presence: null));
            }
            return await CreateClientAsync(http, lifetime, confirmedUserId, login.DeviceId, password, recoveryKey, store,
                encryptionStore, syncToken: null, optionalUpdates).ConfigureAwait(false);
        }
        catch
        {
            store?.Dispose();
            throw;
        }
    }

    private static async Task<MatrixClient> ResumeCoreAsync(HttpClientParameters http, CancellationTokenSource lifetime,
        StoredSession session, string? password, string? recoveryKey, OptionalUpdates optionalUpdates)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrEmpty(password))
            password = null;
        var userId = ParseUserId(session.UserId);
        var store = SessionStore.Open(session.StoreDirectory, session.UserId);
        try
        {
            var stored = store.Session;
            if (stored == null || stored.DeviceId != session.DeviceId)
                throw new InvalidOperationException($"The store no longer holds the session of {session.UserId} with device {session.DeviceId}.");
            var deviceId = stored.DeviceId;
            http.BaseUri = stored.Homeserver;
            http.BearerToken = stored.AccessToken;
            http.Logger.LogInformation("Resuming the stored session at {Url}", http.BaseUri);
            try
            {
                var whoAmI = await MatrixRetry.ExecuteAsync(http, "Checking the stored session",
                    () => MatrixHelper.GetWhoAmIAsync(http)).ConfigureAwait(false);
                if (whoAmI.UserId != userId.Full || (whoAmI.DeviceId != null && whoAmI.DeviceId != deviceId))
                    throw new InvalidOperationException(
                        $"The stored session belongs to {whoAmI.UserId} with device {whoAmI.DeviceId}, not {userId.Full} with device {deviceId}.");
            }
            catch (MatrixResponseException ex) when (ex.ErrorCode == "M_UNKNOWN_TOKEN")
            {
                http.BearerToken = null;
                ThrowIfSessionEnded(ex, store);
                if (password == null)
                    throw new PasswordRequiredException("The server ended the stored session, so logging in again needs the password. Resume with the password.", ex);
                http.Logger.LogWarning("The server ended the stored session but allows logging in again (soft logout). Logging in with the same device.");
                await PasswordLoginAsync(http, userId, password, deviceId, deviceDisplayName: null, retry: true).ConfigureAwait(false);
            }
            store.Save(CreateSessionData(http, userId, deviceId, stored.SyncToken, stored.Presence));
            var encryptionStore = EncryptionStore.Open(store.Directory, userId.Full, deviceId);
            return await CreateClientAsync(http, lifetime, userId, deviceId, password, recoveryKey, store, encryptionStore,
                stored.SyncToken, optionalUpdates).ConfigureAwait(false);
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    private static MatrixId ParseUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("User ID cannot be null or empty.", nameof(userId));
        if (!UserId.TryParse(userId, out var parsedUserId) || parsedUserId == null)
            throw new ArgumentException("The user id seems invalid, it should look like: '@user:example.org'.", nameof(userId));
        return parsedUserId;
    }

    /// <summary>
    /// Throws <see cref="SessionEndedException"/> if the server deleted the device, after discarding the stored session
    /// and encryption keys, as the spec requires.
    /// </summary>
    private static void ThrowIfSessionEnded(MatrixResponseException error, SessionStore? store)
    {
        if (error.SoftLogout)
            return;
        store?.Delete();
        throw new SessionEndedException("The server logged out this device and deleted it. Log in again, which creates a new device.", error);
    }

    private static async Task<MatrixClient> CreateClientAsync(HttpClientParameters http, CancellationTokenSource lifetime,
        MatrixId userId, string deviceId, string? password, string? recoveryKey, SessionStore? sessionStore,
        EncryptionStore? encryptionStore, string? syncToken, OptionalUpdates optionalUpdates)
    {
        var logger = http.Logger;
        var versions = await MatrixRetry.ExecuteAsync(http, "Fetching spec versions",
            () => MatrixHelper.FetchSupportedSpecVersionsAsync(http)).ConfigureAwait(false);
        if (versions.Versions == null || versions.Versions.Count == 0)
        {
            logger.LogError("Failed to load supported spec versions from server.");
            throw new InvalidOperationException("Failed to load supported spec versions from server.");
        }

        var parsedVersions = new List<SpecVersion>();
        foreach (var entry in versions.Versions)
        {
            if (SpecVersion.TryParse(entry, out var parsed))
                parsedVersions.Add(parsed!);
            else
                logger.LogDebug("Skipping the server's spec version {Version}, RSMatrix doesn't know its format.", entry);
        }
        parsedVersions.Sort(SpecVersion.Comparer.Instance);

        if (!parsedVersions.Contains(CurrentSpecVersion))
            logger.LogWarning("The server supports Matrix up to {ServerVersion}, RSMatrix targets {ExpectedVersion}. Features from newer versions may not work.",
                parsedVersions.LastOrDefault()?.VersionString, CurrentSpecVersion.VersionString);

        var serverCapabilities = await MatrixRetry.ExecuteAsync(http, "Fetching capabilities",
            () => MatrixHelper.FetchCapabilitiesAsync(http)).ConfigureAwait(false);
        var maxUploadSize = await FetchMaxUploadSizeAsync(http).ConfigureAwait(false);
        var client = new MatrixClient(http, userId, parsedVersions, serverCapabilities.Capabilities)
        {
            MaxUploadSize = maxUploadSize,
            _password = password,
            _deviceId = deviceId,
            _sessionStore = sessionStore,
            _resumeSyncToken = syncToken,
            _requestedPresence = ParsePresence(sessionStore?.Session?.Presence),
            _lifetime = lifetime,
            _optionalUpdates = optionalUpdates,
        };
        if (encryptionStore != null)
            client.Encryption = await EncryptionEngine.StartAsync(encryptionStore, client, recoveryKey).ConfigureAwait(false);
        await MatrixRetry.ExecuteAsync(http, "Initializing Matrix", client.InitAsync).ConfigureAwait(false);
        client._syncTask = client.SyncAsync();
        if (await client._firstSyncHandled.Task.ConfigureAwait(false) is { } failure)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            ExceptionDispatchInfo.Throw(failure);
        }
        return client;
    }

    private static async Task<long?> FetchMaxUploadSizeAsync(HttpClientParameters http)
    {
        try
        {
            var config = await MatrixHelper.FetchMediaConfigAsync(http).ConfigureAwait(false);
            return config.UploadSize is > 0 ? config.UploadSize : null;
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException or System.Text.Json.JsonException)
        {
            http.Logger.LogWarning(ex, "Couldn't fetch the server's upload limit; uploads go out without checking it.");
            return null;
        }
    }

    private static string ToBaseUri(Uri homeserver) => homeserver.AbsoluteUri.TrimEnd('/');

    /// <summary>
    /// Stops syncing and waits until the client has stopped: running requests are cancelled, the session and keys
    /// are saved, <see cref="Updates"/> completes, and the store directory is released.
    /// Doesn't log out; <see cref="ResumeAsync"/> continues the stored session.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        HttpClientParameters.IsDisposed = true;
        _lifetime?.Cancel();
        if (_syncTask != null)
            await _syncTask.ConfigureAwait(false);
        HttpClientParameters.HttpClient.Dispose();
    }

    /// <summary>
    /// Logs out this device on the server, deletes the stored session and encryption keys, and disposes the client.
    /// <see cref="Updates"/> completes without an error. If the server can't be reached, this throws and the client keeps
    /// running.
    /// </summary>
    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var logout = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _logout = logout;
        try
        {
            await MatrixHelper.LogoutAsync(HttpClientParameters, cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_UNKNOWN_TOKEN")
        {
            if (ex.SoftLogout)
                Logger.LogWarning("The server had already ended the session, so device {DeviceId} stays on the account.", _deviceId);
        }
        catch
        {
            _logout = null;
            logout.SetResult(false);
            throw;
        }
        logout.SetResult(true);
        Logger.LogInformation("Logged out device {DeviceId}.", _deviceId);
        await DisposeAsync().ConfigureAwait(false);
        _sessionStore?.Delete();
    }

    /// <summary>
    /// A smaller version of an image by its mxc:// URI, like a room or member avatar. The server scales it to at least
    /// the given size, unless the original is smaller. Null if the URI is missing or invalid, or the server has no
    /// thumbnail for it.
    /// </summary>
    /// <param name="width">The width in pixels the image is shown at. Servers keep 32×32, 96×96, 320×240, 640×480 and 800×600 ready.</param>
    /// <param name="height">The height in pixels the image is shown at.</param>
    /// <param name="crop">Cuts the image to the given aspect ratio, for example square for avatars. Otherwise the aspect ratio stays.</param>
    public Task<byte[]?> DownloadThumbnailAsync(string? mxcUri, int width, int height, bool crop = false, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!MatrixContentUri.TryParse(mxcUri, out var uri))
            return Task.FromResult<byte[]?>(null);
        return MediaHelper.TryDownloadThumbnailAsync(HttpClientParameters, uri, width, height, crop, cancellationToken);
    }

    /// <summary>
    /// A whole file by its mxc:// URI, like an image in a message's HTML. Null if the URI is missing or invalid, or the
    /// server doesn't have the file. Files of image, file, audio and video messages come from <see cref="Message.Attachment"/>,
    /// which also decrypts them.
    /// </summary>
    public async Task<MediaFile?> DownloadAsync(string? mxcUri, CancellationToken cancellationToken = default)
    {
        if (!MatrixContentUri.TryParse(mxcUri, out var uri))
            return null;
        try
        {
            var (content, info) = await MediaHelper.DownloadAsync(HttpClientParameters, new MediaSource(uri, null), cancellationToken).ConfigureAwait(false);
            return new MediaFile(content, info.ContentType, info.FileName);
        }
        catch (MatrixResponseException ex) when (MediaHelper.IsNotFound(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// Finds the homeserver through the .well-known file on the user ID's host. Without that file, the host itself is
    /// tried. Either way, the address must answer /versions like a homeserver.
    /// </summary>
    private static async Task<string> DiscoverHomeserverAsync(HttpClientParameters http, MatrixId userId)
    {
        var logger = http.Logger;
        if (!Uri.TryCreate($"https://{userId.Domain}", UriKind.Absolute, out var serverName))
            throw new ArgumentException($"The user ID's server '{userId.Domain}' isn't a valid host name.", nameof(userId));
        // The .well-known file lives on the host without the server name's port.
        var hostUri = new UriBuilder(Uri.UriSchemeHttps, serverName.Host).Uri.AbsoluteUri.TrimEnd('/');
        logger.LogInformation("Looking up the homeserver of {Host}", hostUri);
        http.BaseUri = hostUri;

        string baseUri;
        try
        {
            var wellKnown = await MatrixHelper.FetchWellKnownUriAsync(http).ConfigureAwait(false);
            baseUri = wellKnown.HomeServer?.BaseUrl?.TrimEnd('/') ?? "";
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            logger.LogInformation("{Host} has no .well-known file, trying the host itself as homeserver.", hostUri);
            baseUri = hostUri;
        }
        catch (Exception ex) when (ex is MatrixResponseException { IsTransient: false } or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"The .well-known file of {hostUri} is broken, so the homeserver can't be found. Enter its address.", ex);
        }

        if (!Uri.TryCreate(baseUri, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("https" or "http"))
            throw new InvalidOperationException($"The .well-known file of {hostUri} names no valid homeserver address. Enter its address.");
        if (IsDowngrade(hostUri, parsed))
            throw new InvalidOperationException($"The .well-known file of {hostUri} names the unencrypted address {baseUri}. " +
                "If that is intended, enter it as the homeserver address.");

        logger.LogInformation("Checking the homeserver at {BaseUrl}", baseUri);
        http.BaseUri = baseUri;
        try
        {
            var versions = await MatrixHelper.FetchSupportedSpecVersionsAsync(http).ConfigureAwait(false);
            if (versions.Versions is not { Count: > 0 })
                throw new InvalidOperationException($"{baseUri} lists no Matrix versions.");
        }
        catch (Exception ex) when (ex is MatrixResponseException { IsTransient: false } or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"{baseUri} doesn't answer like a Matrix homeserver. Enter the homeserver's address.", ex);
        }
        return baseUri;
    }

    /// <summary>
    /// Logs in with the password and sets the new access token. Transient failures are only retried
    /// when <paramref name="retry"/> is set, i.e. when this server and these credentials worked before.
    /// </summary>
    private static async Task<LoginResponse> PasswordLoginAsync(HttpClientParameters http, MatrixId userId, string password,
        string? deviceId, string? deviceDisplayName, bool retry)
    {
        var logger = http.Logger;
        Task<T> SendAsync<T>(string operation, Func<Task<T>> action)
            => retry ? MatrixRetry.ExecuteAsync(http, operation, action) : action();

        var authFlows = await SendAsync("Fetching login flows",
            () => MatrixHelper.FetchSupportedAuthFlowsAsync(http)).ConfigureAwait(false);
        var authFlowsList = authFlows.Flows.Select(f => f.Type).ToList();
        if (!authFlowsList.Contains("m.login.password"))
        {
            logger.LogError("The server does not support password based authentication. Supported types: {Types}", string.Join(", ", authFlowsList));
            throw new InvalidOperationException("The server does not support password based authentication.");
        }

        var loginResponse = await SendAsync("Logging in",
            () => MatrixHelper.PasswordLoginAsync(http, userId.Full, password, deviceId, deviceDisplayName)).ConfigureAwait(false);
        if (string.IsNullOrEmpty(loginResponse.AccessToken) || string.IsNullOrEmpty(loginResponse.DeviceId))
        {
            logger.LogError("Failed to login to server.");
            throw new InvalidOperationException("Failed to login to server.");
        }
        http.BearerToken = loginResponse.AccessToken;
        logger.LogInformation("Logged in as {UserId} with device {DeviceId}", loginResponse.UserId, loginResponse.DeviceId);
        await UseLoginWellKnownAsync(http, loginResponse.WellKnown).ConfigureAwait(false);
        return loginResponse;
    }

    /// <summary>
    /// Switches to the homeserver address the login response names, if it differs and answers /versions. Otherwise
    /// the client stays at the address it logged in at.
    /// </summary>
    private static async Task UseLoginWellKnownAsync(HttpClientParameters http, WellKnownUriResponse? wellKnown)
    {
        if (wellKnown?.HomeServer?.BaseUrl is not { } baseUrl)
            return;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("https" or "http"))
        {
            http.Logger.LogWarning("The login response names an invalid homeserver address {BaseUrl}, staying at {Current}.", baseUrl, http.BaseUri);
            return;
        }
        var baseUri = ToBaseUri(parsed);
        if (string.Equals(baseUri, http.BaseUri, StringComparison.OrdinalIgnoreCase))
            return;
        if (IsDowngrade(http.BaseUri, parsed))
        {
            http.Logger.LogWarning("The login response names the unencrypted homeserver address {BaseUrl}. Staying at {Current}.",
                baseUri, http.BaseUri);
            return;
        }
        try
        {
            var versions = await MatrixHelper.FetchSupportedSpecVersionsAsync(http with { BaseUri = baseUri }).ConfigureAwait(false);
            if (versions.Versions is not { Count: > 0 })
                throw new InvalidOperationException($"{baseUri} lists no Matrix versions.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            http.Logger.LogWarning(ex, "The login response names the homeserver address {BaseUrl}, which doesn't answer like a homeserver. Staying at {Current}.",
                baseUri, http.BaseUri);
            return;
        }
        http.Logger.LogInformation("The login response moves the homeserver from {Current} to {BaseUrl}.", http.BaseUri, baseUri);
        http.BaseUri = baseUri;
    }

    /// <summary>Whether moving from <paramref name="current"/> to <paramref name="next"/> would drop TLS.</summary>
    private static bool IsDowngrade(string current, Uri next)
        => current.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && next.Scheme == Uri.UriSchemeHttp;

    /// <summary>Logs out a device we no longer use, so devices don't pile up on the account. Failures are only logged.</summary>
    private static async Task TryLogOutAsync(HttpClientParameters http, string deviceId)
    {
        try
        {
            await MatrixHelper.LogoutAsync(http).ConfigureAwait(false);
            http.Logger.LogInformation("Logged out device {DeviceId}.", deviceId);
        }
        catch (Exception ex) when (!http.CancellationToken.IsCancellationRequested)
        {
            http.Logger.LogWarning(ex, "Could not log out device {DeviceId}.", deviceId);
        }
    }

    private static SessionData CreateSessionData(HttpClientParameters http, MatrixId userId, string deviceId, string? syncToken,
        string? presence) => new()
    {
        UserId = userId.Full,
        DeviceId = deviceId,
        Homeserver = http.BaseUri,
        AccessToken = http.BearerToken!,
        SyncToken = syncToken,
        Presence = presence,
    };

    // Anything we don't know, like a value from a newer version, counts as online.
    private static Presence ParsePresence(string? presence)
        => Enum.TryParse<Presence>(presence, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : Presence.Online;

    internal async Task<Filter> SetFilterAsync(Filter filter)
    {
        Logger.LogInformation("Setting filter new filter");
        var filterResponse = await MatrixHelper.PostFilterAsync(HttpClientParameters, CurrentUser.UserId, filter).ConfigureAwait(false);
        var filterId = filterResponse.FilterId;
        if (string.IsNullOrEmpty(filterId))
        {
            Logger.LogError("Failed to set filter.");
            throw new InvalidOperationException("Failed to set filter.");
        }

        var updatedFilter = await MatrixHelper.GetFilterAsync(HttpClientParameters, CurrentUser.UserId, filterId).ConfigureAwait(false);
        if (updatedFilter != null)
        {
            updatedFilter.FilterId = filterId;
            Filter = updatedFilter;
            return updatedFilter;
        }

        Logger.LogError("Failed to get filter after setting it.");
        throw new InvalidOperationException("Failed to get filter after setting it.");
    }

    // Fills in our own presence before the first sync, which may not include it on a resumed session.
    private async Task FetchOwnPresenceAsync()
    {
        if (!_optionalUpdates.HasFlag(OptionalUpdates.Presence))
            return;
        PresenceResponse response;
        try
        {
            response = await MatrixHelper.GetPresenceAsync(HttpClientParameters, CurrentUser.UserId).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex)
        {
            Logger.LogWarning(ex, "Could not fetch our own presence.");
            return;
        }
        if (!Enum.IsDefined(response.Presence))
            return;
        var user = CurrentUser;
        lock (user)
        {
            user.Presence = response.Presence;
            user.StatusMessage = string.IsNullOrEmpty(response.StatusMessage) ? null : response.StatusMessage;
            user.CurrentlyActive = response.CurrentlyActive;
            user.LastActiveAt = response.LastActiveAgo is >= 0 and <= MaxLastActiveAgoMs and var ago ? DateTimeOffset.UtcNow.AddMilliseconds(-ago) : null;
        }
        _requestedStatusMessage = user.StatusMessage;
    }

    private async Task InitAsync()
    {
        await FetchOwnProfileAsync().ConfigureAwait(false);
        await FetchOwnPresenceAsync().ConfigureAwait(false);
        List<string> ephemeralNotTypes = [];
        if (!_optionalUpdates.HasFlag(OptionalUpdates.Receipts))
            ephemeralNotTypes.Add("m.receipt");
        if (!_optionalUpdates.HasFlag(OptionalUpdates.Typing))
            ephemeralNotTypes.Add("m.typing");
        // We only want to receive text messages, filter out spam we're not interested in
        Filter filter = new()
        {
            Presence = _optionalUpdates.HasFlag(OptionalUpdates.Presence) ? null : new() { NotTypes = ["*"] },
            Room = new()
            {
                Ephemeral = ephemeralNotTypes.Count == 0 ? null : new() { NotTypes = ephemeralNotTypes },
                Timeline = new()
                {
                    //LazyLoadMembers = true,
                },
                State = new()
                {
                    NotTypes = new() { "m.room.join_rules", "m.room.guest_access", "m.room.history_visibility", "im.vector.modular.widgets" },
                    LazyLoadMembers = true
                },
                AccountData = new()
                {
                    NotTypes = new() { "m.fully_read" }
                }
            }
        };

        var currentStateFilter = JsonSerializer.SerializeToNode(filter,
            new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull })!;
        currentStateFilter["room"]!["timeline"] = new JsonObject { ["limit"] = 0 };
        _currentStateFilter = currentStateFilter.ToJsonString();

        filter = await SetFilterAsync(filter).ConfigureAwait(false);
        if(filter.FilterId == null)
            Logger.LogWarning("No filter ID was returned after setting a filter. This should not happen. It won't break the client, but unnecessary events will be received.");
    }

    /// <remarks>
    /// <para>
    /// After a login there is no sync position yet. The first sync goes without one and brings the full picture:
    /// every joined room with its state, summary, receipts and unread counts, and the newest messages of each room,
    /// which aren't reported as new.
    /// </para>
    /// <para>
    /// A resumed session continues at the stored position, so callers get the messages sent while the client was
    /// offline. A sync from a position only brings what changed since then: changed state, changed summary fields,
    /// new receipts, and no entry at all for rooms where nothing happened. Clients that keep a cache add that to what
    /// they stored. We keep no cache, so that alone would leave us with an incomplete room list: quiet rooms missing,
    /// rooms without names, no receipts from before. So a resumed session first syncs without a position and without
    /// messages, which loads the current state of every room, and then continues at the stored position. That second
    /// sync brings the missed messages, the events sent to this device and the changes in between, which end at the
    /// same current state.
    /// </para>
    /// </remarks>
    internal async Task SyncAsync()
    {
        // No timeout at first: with nothing new since the stored position, the server would wait for news before
        // answering, and the client wouldn't be ready until then.
        var request = new SyncParameters
        {
            Since = _resumeSyncToken,
            Filter = Filter?.FilterId
        };
        // Set until the current state of a resumed session is loaded. A request of its own, so a soft logout or a
        // shutdown in the meantime keeps the stored position.
        SyncParameters? currentStateRequest = _resumeSyncToken == null ? null : new() { Filter = _currentStateFilter };
        // Where the current state ended, to continue from there if the server rejects the stored position.
        string? currentStatePosition = null;

        Exception? failure = null;
        var loggedInSinceLastSync = false;
        try
        {
            while (!HttpClientParameters.CancellationToken.IsCancellationRequested)
            {
                SyncResponse response;
                var current = currentStateRequest ?? request;
                current.SetPresence = _requestedPresence;
                try
                {
                    response = await MatrixRetry.ExecuteAsync(HttpClientParameters, "Matrix sync",
                        () => MatrixHelper.GetSyncAsync(HttpClientParameters, current),
                        onFirstTransientFailure: ex => SetOnline(false, ex)).ConfigureAwait(false);
                }
                // A token rejected right after logging in again won't get better with another login.
                catch (MatrixResponseException ex) when (ex.ErrorCode == "M_UNKNOWN_TOKEN" && !loggedInSinceLastSync)
                {
                    // LogoutAsync stops the sync once the server confirmed the logout.
                    if (_logout is { } logout && await logout.Task.ConfigureAwait(false))
                        await Task.Delay(Timeout.Infinite, HttpClientParameters.CancellationToken).ConfigureAwait(false);
                    await LoginAgainAsync(ex, request).ConfigureAwait(false);
                    loggedInSinceLastSync = true;
                    continue;
                }
                // Synapse answers a sync token it can't parse with 400 M_UNKNOWN; the spec defines no specific error.
                catch (MatrixResponseException ex) when (currentStatePosition != null && ex.StatusCode == HttpStatusCode.BadRequest)
                {
                    Logger.LogWarning(ex, "The server rejected the stored sync position. Continuing without the messages sent while offline.");
                    request.Since = currentStatePosition;
                    currentStatePosition = null;
                    continue;
                }
                loggedInSinceLastSync = false;
                if (currentStateRequest != null)
                {
                    // The server keeps events sent to this device until a sync from a later position confirms them,
                    // so the sync from the stored position brings them again. They are handled there, once.
                    response.ToDevice = null;
                    response.DeviceLists = null;
                }
                _reportMessages = current.Since != null;
                await HandleSyncResponseAsync(response).ConfigureAwait(false);
                _reportMessages = true;
                if (currentStateRequest != null)
                {
                    currentStateRequest = null;
                    currentStatePosition = response.NextBatch;
                    continue;
                }
                currentStatePosition = null;
                request.Since = response.NextBatch;
                request.Timeout = 60000;
                SaveSession(request.Since);
                SetOnline(true, null);
                _firstSyncHandled.TrySetResult(null);
            }
        }
        catch (OperationCanceledException) when (HttpClientParameters.CancellationToken.IsCancellationRequested)
        {
            // Normal shutdown, not a failed connection. Keeps a presence set since the last sync.
            SaveSession(request.Since);
        }
        catch (Exception ex)
        {
            failure = ex;
            Logger.LogError(ex, "Matrix sync stopped after a terminal error.");
        }
        finally
        {
            _isOnline = false;
            _sessionStore?.Dispose();
            _firstSyncHandled.TrySetResult(failure ?? new OperationCanceledException(HttpClientParameters.CancellationToken));
            if (!_updates.Writer.TryComplete(failure))
                Logger.LogError("Sync ended, but failed to complete the update channel.");
        }
    }

    private async Task LoginAgainAsync(MatrixResponseException error, SyncParameters request)
    {
        HttpClientParameters.BearerToken = null;
        ThrowIfSessionEnded(error, _sessionStore);
        if (_password == null)
            throw new PasswordRequiredException("The server ended the session, so logging in again needs the password. Resume with the password.", error);
        Logger.LogWarning("The server ended the session but allows logging in again (soft logout). Logging in with the same device.");
        await PasswordLoginAsync(HttpClientParameters, CurrentUser.UserId, _password, _deviceId!, deviceDisplayName: null, retry: true).ConfigureAwait(false);
        SaveSession(request.Since);
    }

    private void SetOnline(bool isOnline, Exception? error)
    {
        if (_isOnline == isOnline)
            return;
        _isOnline = isOnline;
        if (isOnline)
            Logger.LogInformation("Sync works again.");
        _updates.Writer.TryWrite(new ConnectionChanged(isOnline, error));
    }

    private void SaveSession(string? syncToken)
    {
        if (_sessionStore == null)
            return;
        var stored = _sessionStore.Session;
        var presence = _requestedPresence.ToString().ToLowerInvariant();
        if (stored != null && stored.SyncToken == syncToken && stored.AccessToken == HttpClientParameters.BearerToken
            && stored.Presence == presence)
            return;
        _sessionStore.Save(CreateSessionData(HttpClientParameters, CurrentUser.UserId, _deviceId!, syncToken, presence));
    }

    private async Task HandleSyncResponseAsync(SyncResponse response)
    {
        if (response == null)
            return;

        var cancellationToken = HttpClientParameters.CancellationToken;
        cancellationToken.ThrowIfCancellationRequested();

        // Room keys arrive as to-device messages and must be stored before decrypting the timeline.
        if (Encryption != null)
            await Encryption.HandleSyncAsync(response).ConfigureAwait(false);

        List<Update> updates = [];
        HashSet<Room> joinedOrLeft = [];
        if (response.AccountData?.Events is { } accountData)
            HandleAccountDataReceived(null, accountData, updates);
        if (response.Presence?.Events is { } presence)
            HandlePresenceReceived(presence);

        if (response.Rooms?.Joined is { } joined)
        {
            foreach (var pair in joined)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!RoomId.TryParse(pair.Key, out var roomId) || roomId == null || pair.Value == null)
                {
                    Logger.LogWarning("Received invalid joined room entry: {RoomId}", pair.Key);
                    continue;
                }

                var roomEvents = pair.Value;
                var room = GetOrAddRoom(roomId);
                var before = RoomSnapshot.Of(room);
                var membersChanged = false;
                List<Update> messageUpdates = [];
                if (roomEvents.Summary != null)
                    membersChanged |= HandleRoomSummaryReceived(room, roomEvents.Summary);
                if (roomEvents.AccountData?.Events is { } roomAccountData)
                    HandleAccountDataReceived(roomId, roomAccountData, updates);
                if (roomEvents.State?.Events is { } state)
                    membersChanged |= HandleStateReceived(roomId, state, fromTimeline: false);
                if (roomEvents.Timeline != null)
                    membersChanged |= HandleTimelineReceived(roomId, roomEvents.Timeline, messageUpdates);
                // After the timeline, so a receipt finds the event it points at.
                if (roomEvents.Ephemeral?.Events is { } ephemeral)
                    HandleEphemeralReceived(room, ephemeral);
                if (roomEvents.UnreadNotifications is { } unread)
                {
                    lock (room.TimelineLock)
                    {
                        room.ReadState.NotificationCount = unread.NotificationCount ?? 0;
                        room.ReadState.MentionCount = unread.HighlightCount ?? 0;
                    }
                }
                var newlyJoined = !room.IsJoined;
                if (newlyJoined)
                {
                    lock (room)
                    {
                        room.IsJoined = true;
                        room.Removal = null;
                    }
                    joinedOrLeft.Add(room);
                }
                if (room.Space is { } space)
                {
                    // Spaces have no messages to report.
                    AddSpaceChanges(space, before, membersChanged, newlyJoined, updates);
                    continue;
                }
                // The first sync fills in every room, and a room we just joined is new as a whole. Reporting each
                // detail of that as a change would only be noise.
                if (_hasSynced && newlyJoined)
                {
                    updates.Add(new RoomChanged(room, RoomChange.Members));
                    // The server marks the timeline of a room joined later as limited, but nothing was skipped for us.
                    messageUpdates.RemoveAll(u => u.Value is RoomChanged { Change: RoomChange.MessagesSkipped });
                }
                else if (_hasSynced)
                    AddRoomChanges(room, before, membersChanged, updates);
                if (_reportMessages)
                    updates.AddRange(messageUpdates);
            }
        }

        if (response.Rooms?.Leaves is { } leaves)
        {
            foreach (var (roomIdString, leftRoom) in leaves)
            {
                // Leaving also covers invites that were declined or withdrawn. Those rooms were never joined.
                if (!_rooms.TryGetValue(roomIdString, out var room) || !room.IsJoined)
                    continue;
                var removal = ReadRemoval(room, leftRoom);
                lock (room)
                {
                    room.IsJoined = false;
                    room.Removal = removal;
                }
                joinedOrLeft.Add(room);
                if (!_hasSynced)
                    continue;
                if (room.Space is { } space)
                    updates.Add(new SpaceChanged(space, SpaceChange.Members));
                else
                    updates.Add(new RoomChanged(room, RoomChange.Members));
            }
        }

        UpdateReplacedRooms(joinedOrLeft, updates);
        UpdateSpaceLinks(joinedOrLeft, updates);
        UpdateDirectRooms(joinedOrLeft, updates);

        // Stripped invite state can already tell us that a room is encrypted, so a send right after joining stays encrypted.
        if (response.Rooms?.Invites is { } invites)
        {
            foreach (var pair in invites)
            {
                HandleInviteEncryptionState(pair.Key, pair.Value);
                try
                {
                    if (ReadInvite(pair.Key, pair.Value) is { } invite)
                        updates.Add((Request)invite);
                }
                catch (Exception ex) when (IsEventError(ex))
                {
                    Logger.LogWarning(ex, "Could not interpret the invite to room {RoomId}.", pair.Key);
                }
            }
        }

        if (_ownMemberChanged)
        {
            _ownMemberChanged = false;
            await AddOwnProfileChangeAsync(updates).ConfigureAwait(false);
        }

        // Events that can't be read are skipped at their own boundary. Delivery failures must propagate and not advance
        // the sync token.
        foreach (var update in updates)
            await _updates.Writer.WriteAsync(update, cancellationToken).ConfigureAwait(false);
        _hasSynced = true;
        CompleteSyncWaiters();

        if (response.Rooms?.Knocks is { Count: > 0 } knocks)
            Diagnostics.ReportUnhandled(Logger, UnhandledKind.SyncSection, "rooms.knock", knocks.First().Value);
    }

    private async Task AddOwnProfileChangeAsync(List<Update> updates)
    {
        try
        {
            if (await FetchOwnProfileAsync().ConfigureAwait(false))
                updates.Add(new ProfileChanged(CurrentUser));
        }
        catch (Exception ex) when (!HttpClientParameters.CancellationToken.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Couldn't read our own profile after our member event changed.");
        }
    }

    /// <summary>Takes the fields the server sent; it leaves out the ones that didn't change. Returns whether the member counts changed.</summary>
    private static bool HandleRoomSummaryReceived(Room room, RoomSummary summary)
    {
        lock (room)
        {
            var countsChanged = false;
            if (summary.Heroes is { } heroes)
                room.Heroes = [.. heroes.Where(id => UserId.TryParse(id, out _))];
            if (summary.JoinedMemberCount is { } joined && joined != room.JoinedMemberCount)
            {
                room.JoinedMemberCount = joined;
                countsChanged = true;
            }
            if (summary.InvitedMemberCount is { } invited && invited != room.InvitedMemberCount)
            {
                room.InvitedMemberCount = invited;
                countsChanged = true;
            }
            return countsChanged;
        }
    }

    private static void AddRoomChanges(Room room, RoomSnapshot before, bool membersChanged, List<Update> updates)
    {
        var after = RoomSnapshot.Of(room);
        if (after.DisplayName != before.DisplayName)
            updates.Add(new RoomChanged(room, RoomChange.Name));
        if (after.Topic != before.Topic)
            updates.Add(new RoomChanged(room, RoomChange.Topic));
        if (after.AvatarUrl != before.AvatarUrl)
            updates.Add(new RoomChanged(room, RoomChange.Avatar));
        if (membersChanged)
            updates.Add(new RoomChanged(room, RoomChange.Members));
        if (after.IsEncrypted != before.IsEncrypted)
            updates.Add(new RoomChanged(room, RoomChange.Encryption));
        if (after.Unread != before.Unread)
            updates.Add(new RoomChanged(room, RoomChange.Unread));
        if (!after.TypingUsers.SequenceEqual(before.TypingUsers))
            updates.Add(new RoomChanged(room, RoomChange.Typing));
        if (after.ReadReceipts != before.ReadReceipts)
            updates.Add(new RoomChanged(room, RoomChange.Receipts));
        if (after.PowerLevelsEventId != before.PowerLevelsEventId)
            updates.Add(new RoomChanged(room, RoomChange.PowerLevels));
        if (after.Priority != before.Priority)
            updates.Add(new RoomChanged(room, RoomChange.Priority));
    }

    private sealed record RoomSnapshot(string DisplayName, string? Topic, string? AvatarUrl, bool IsEncrypted,
        (int, int, bool) Unread, IReadOnlyList<RoomUser> TypingUsers, IReadOnlyList<ReadReceipt> ReadReceipts, string? SpaceOrder,
        string? PowerLevelsEventId, RoomPriority Priority)
    {
        public static RoomSnapshot Of(Room room) => new(room.DisplayName, room.Topic, room.AvatarUrl, room.IsEncrypted,
            (room.NotificationCount, room.MentionCount, room.HasUnread), room.TypingUsers, room.ReadReceipts, room.SpaceOrder,
            room.StateEvents.GetValueOrDefault(("m.room.power_levels", ""))?.EventId, room.Priority);
    }

    private void AddSpaceChanges(Space space, RoomSnapshot before, bool membersChanged, bool newlyJoined, List<Update> updates)
    {
        if (!_hasSynced)
            return;
        if (newlyJoined)
        {
            updates.Add(new SpaceChanged(space, SpaceChange.Members));
            return;
        }
        var after = RoomSnapshot.Of(space.Room);
        if (after.DisplayName != before.DisplayName)
            updates.Add(new SpaceChanged(space, SpaceChange.Name));
        if (after.Topic != before.Topic)
            updates.Add(new SpaceChanged(space, SpaceChange.Topic));
        if (after.AvatarUrl != before.AvatarUrl)
            updates.Add(new SpaceChanged(space, SpaceChange.Avatar));
        if (membersChanged)
            updates.Add(new SpaceChanged(space, SpaceChange.Members));
        if (after.SpaceOrder != before.SpaceOrder)
            updates.Add(new SpaceChanged(space, SpaceChange.Order));
    }

    /// <summary>
    /// Sets <see cref="Room.ReplacementRoomId"/> from the room's m.room.tombstone, and <see cref="Room.IsReplaced"/> when
    /// that room is joined and its m.room.create names this one as its predecessor. Checking both ends keeps a tombstone
    /// from hiding a room behind an unrelated one. Rooms joined or left in this sync already got their own update.
    /// </summary>
    private void UpdateReplacedRooms(HashSet<Room> joinedOrLeft, List<Update> updates)
    {
        foreach (var room in _rooms.Values)
        {
            var replacementId = room.Space == null ? FindReplacementRoomId(room) : null;
            var isReplaced = replacementId != null && _rooms.TryGetValue(replacementId.Full, out var replacement) &&
                replacement.IsJoined && ReadPredecessorRoomId(replacement) == room.RoomId.Full;
            if (isReplaced == room.IsReplaced && Equals(replacementId, room.ReplacementRoomId))
                continue;
            lock (room)
            {
                room.ReplacementRoomId = replacementId;
                room.IsReplaced = isReplaced;
            }
            if (_hasSynced && room.IsJoined && !joinedOrLeft.Contains(room))
                updates.Add(new RoomChanged(room, RoomChange.Replaced));
        }

        static MatrixId? FindReplacementRoomId(Room room)
            => room.StateEvents.GetValueOrDefault(("m.room.tombstone", "")) is { } tombstone &&
                tombstone.Content.ValueKind == JsonValueKind.Object &&
                tombstone.Content.TryGetProperty("replacement_room", out var id) && id.ValueKind == JsonValueKind.String &&
                RoomId.TryParse(id.GetString(), out var roomId)
                ? roomId
                : null;

        static string? ReadPredecessorRoomId(Room room)
            => room.StateEvents.GetValueOrDefault(("m.room.create", "")) is { } create &&
                create.Content.TryGetProperty("predecessor", out var predecessor) && predecessor.ValueKind == JsonValueKind.Object &&
                predecessor.TryGetProperty("room_id", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;
    }

    /// <summary>
    /// Recomputes <see cref="Space.Rooms"/> and <see cref="Room.Spaces"/> from the m.space.child events of the joined
    /// spaces. Rooms and spaces joined or left in this sync already got their own update.
    /// </summary>
    private void UpdateSpaceLinks(HashSet<Room> joinedOrLeft, List<Update> updates)
    {
        var spaces = Spaces;
        var spacesByRoom = new Dictionary<Room, List<Space>>();
        foreach (var space in spaces)
        {
            var children = ReadSpaceChildren(space.Room);
            foreach (var child in children)
            {
                if (!spacesByRoom.TryGetValue(child, out var parents))
                    spacesByRoom[child] = parents = [];
                parents.Add(space);
            }
            if (children.SequenceEqual(space.Rooms))
                continue;
            lock (space.Room)
                space.Rooms = children;
            if (_hasSynced && !joinedOrLeft.Contains(space.Room))
                updates.Add(new SpaceChanged(space, SpaceChange.Rooms));
        }

        foreach (var room in _rooms.Values)
        {
            if (room.Space is { IsJoined: false, Rooms.Count: > 0 } leftSpace)
            {
                lock (room)
                    leftSpace.Rooms = [];
                continue;
            }
            IReadOnlyList<Space> parents = spacesByRoom.TryGetValue(room, out var found) ? found : [];
            var previous = room.Spaces;
            if (parents.SequenceEqual(previous))
                continue;
            lock (room)
                room.Spaces = parents;
            // A renamed space can reorder the list without changing it.
            if (_hasSynced && IsListed(room) && !joinedOrLeft.Contains(room) && !parents.ToHashSet().SetEquals(previous))
                updates.Add(new RoomChanged(room, RoomChange.Spaces));
        }
    }

    /// <summary>
    /// The joined rooms a space lists, sorted as the spec orders space children: by a valid order string, then by the
    /// time the child was added, then by room ID. Children without servers to join through don't count.
    /// </summary>
    private List<Room> ReadSpaceChildren(Room space)
    {
        var children = new List<(Room Room, string? Order, long Timestamp)>();
        foreach (var ((type, stateKey), childEvent) in space.StateEvents)
        {
            if (type != "m.space.child" || !HasVia(childEvent.Content))
                continue;
            if (!_rooms.TryGetValue(stateKey, out var room) || !IsListed(room))
                continue;
            var order = childEvent.Content.TryGetProperty("order", out var orderValue) ? ReadOrder(orderValue) : null;
            children.Add((room, order, childEvent.OriginServerTs));
        }
        return children
            .OrderBy(child => child.Order == null)
            .ThenBy(child => child.Order, StringComparer.Ordinal)
            .ThenBy(child => child.Timestamp)
            .ThenBy(child => child.Room.RoomId.Full, StringComparer.Ordinal)
            .Select(child => child.Room)
            .ToList();

        static bool HasVia(JsonElement content)
            => content.TryGetProperty("via", out var via) && via.ValueKind == JsonValueKind.Array
                && via.EnumerateArray().Any(server => server.ValueKind == JsonValueKind.String && server.GetString() != "");
    }

    private static List<Space> SortSpaces(IEnumerable<Space> spaces) => spaces
        .OrderBy(space => space.Room.SpaceOrder == null)
        .ThenBy(space => space.Room.SpaceOrder, StringComparer.Ordinal)
        .ThenBy(space => space.DisplayName, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(space => space.RoomId.Full, StringComparer.Ordinal)
        .ToList();

    /// <summary>Returns the order string of a space child or m.space_order, or null if it is invalid: at most 50 printable ASCII characters.</summary>
    private static string? ReadOrder(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: <= 50 } order)
            return null;
        return order.All(c => c is >= '\x20' and <= '\x7E') ? order : null;
    }

    internal void ReportRoomChange(Room room, RoomChange change) => _updates.Writer.TryWrite(new RoomChanged(room, change));

    private void HandlePresenceReceived(List<BasicEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events, nameof(events));
        foreach (var ev in events)
        {
            try
            {
                HandlePresenceEvent(ev);
            }
            catch (Exception ex) when (IsEventError(ex))
            {
                Logger.LogWarning(ex, "Could not interpret presence event from {Sender}.", ev?.Sender);
            }
        }
    }

    /// <summary>About a century. Larger values come from broken or hostile servers and would overflow the date.</summary>
    private const long MaxLastActiveAgoMs = 100L * 365 * 24 * 60 * 60 * 1000;

    private void HandlePresenceEvent(BasicEvent? ev)
    {
        if (ev == null)
        {
            Logger.LogWarning("Received null presence event.");
            return;
        }
        if (ev.Type != "m.presence")
        {
            Diagnostics.ReportUnhandled(Logger, UnhandledKind.PresenceEvent, ev.Type, ev);
            return;
        }

        if (ev.Content is not { ValueKind: JsonValueKind.Object })
        {
            Logger.LogWarning("Received presence event without object content.");
            return;
        }

        var userId = UserId.TryParse(ev.Sender, out MatrixId? id) ? id : null;
        if (userId == null)
        {
            Logger.LogWarning("Received presence event with invalid sender ID: {Sender}", ev.Sender);
            return;
        }
        var user = GetOrAddUser(userId);

        var parsedPresence = ParseContent<PresenceContent>(ev.Content.Value);
        if (parsedPresence == null || !Enum.IsDefined(parsedPresence.Presence))
        {
            Logger.LogWarning("Received presence event with no valid content.");
            return;
        }

        var statusMessage = string.IsNullOrEmpty(parsedPresence.StatusMsg) ? null : parsedPresence.StatusMsg;
        bool changed;
        lock (user)
        {
            changed = user.Presence != parsedPresence.Presence || user.StatusMessage != statusMessage
                || user.CurrentlyActive != parsedPresence.CurrentlyActive;
            user.Presence = parsedPresence.Presence;
            user.StatusMessage = statusMessage;
            user.CurrentlyActive = parsedPresence.CurrentlyActive;
            if (parsedPresence.LastActiveAgo is >= 0 and <= MaxLastActiveAgoMs and var ago)
                user.LastActiveAt = DateTimeOffset.UtcNow.AddMilliseconds(-ago);
            // Our own profile comes from the profile itself, see FetchOwnProfileAsync.
            if (parsedPresence.AvatarUrl != null && user != CurrentUser)
                user.AvatarUrl = parsedPresence.AvatarUrl;
            if (parsedPresence.DisplayName != null && user != CurrentUser)
                user.ProfileName = parsedPresence.DisplayName;
        }

        // Keeps a text set on another device; our next PUT would clear it otherwise.
        if (user == CurrentUser)
            _requestedStatusMessage = statusMessage;
        if (changed && _hasSynced)
            _updates.Writer.TryWrite(new PresenceChanged(user));
    }

    private void HandleEphemeralReceived(Room room, List<BasicEvent> events)
    {
        foreach (var e in events.Where(ev => ev != null))
        {
            try
            {
                if (e.Type == "m.receipt")
                    HandleReceiptsReceived(room, e.Content);
                else if (e.Type == "m.typing")
                    HandleTypingReceived(room, e.Content);
                else
                    Diagnostics.ReportUnhandled(Logger, UnhandledKind.EphemeralEvent, e.Type, e);
            }
            catch (Exception ex) when (IsEventError(ex))
            {
                Logger.LogWarning(ex, "Could not interpret {Type} in room {RoomId}.", e.Type, room.RoomId.Full);
            }
        }
    }

    /// <summary>Each typing event replaces the whole list of users who are typing.</summary>
    private void HandleTypingReceived(Room room, JsonElement? content)
    {
        if (content is not { ValueKind: JsonValueKind.Object } typing
            || !typing.TryGetProperty("user_ids", out var userIds) || userIds.ValueKind != JsonValueKind.Array)
            return;
        List<RoomUser> users = [];
        foreach (var id in userIds.EnumerateArray())
        {
            if (id.ValueKind == JsonValueKind.String && UserId.TryParse(id.GetString(), out var userId) && userId != null
                && !userId.Equals(CurrentUser.UserId) && !IsIgnored(userId))
                users.Add(GetOrAddUser(GetOrAddUser(userId), room));
        }
        room.TypingUsers = users;
    }

    /// <summary>
    /// Takes the receipts that cover the main timeline: the current user's for <see cref="Room.HasUnread"/>, other users'
    /// public ones for <see cref="Room.ReadReceipts"/>.
    /// </summary>
    /// <summary>The largest time <see cref="DateTimeOffset.FromUnixTimeMilliseconds"/> takes, the end of the year 9999.</summary>
    private const long MaxUnixTimeMs = 253_402_300_799_999;

    private void HandleReceiptsReceived(Room room, JsonElement? content)
    {
        if (content is not { ValueKind: JsonValueKind.Object } receipts)
            return;
        Dictionary<string, ReadReceipt>? othersByUserId = null;
        var othersChanged = false;
        foreach (var target in receipts.EnumerateObject())
        {
            if (target.Value.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var type in target.Value.EnumerateObject())
            {
                if (type.Name is not ("m.read" or "m.read.private") || type.Value.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var user in type.Value.EnumerateObject())
                {
                    var (userIdText, receipt) = (user.Name, user.Value);
                    // Receipts for a single thread don't cover the main timeline.
                    if (receipt.ValueKind == JsonValueKind.Object && receipt.TryGetProperty("thread_id", out var thread)
                        && thread.ValueKind == JsonValueKind.String && thread.GetString() != "main")
                        continue;
                    if (userIdText == CurrentUser.UserId.Full)
                    {
                        lock (room.TimelineLock)
                            room.ReadState.SetReceipt(target.Name);
                        continue;
                    }
                    if (type.Name != "m.read" || !UserId.TryParse(userIdText, out var userId) || userId == null)
                        continue;
                    var timestamp = receipt.ValueKind == JsonValueKind.Object && receipt.TryGetProperty("ts", out var ts)
                        && ts.ValueKind == JsonValueKind.Number && ts.TryGetInt64(out var milliseconds)
                        && milliseconds is >= 0 and <= MaxUnixTimeMs ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : default;
                    othersByUserId ??= room.ReadReceipts.ToDictionary(r => r.User.User.UserId.Full, StringComparer.Ordinal);
                    // A user can have an unthreaded and a main timeline receipt; the newer one counts.
                    if (othersByUserId.TryGetValue(userIdText, out var existing) && existing.Timestamp > timestamp)
                        continue;
                    string messageId;
                    lock (room.TimelineLock)
                        messageId = room.ReadState.MessageAtOrBefore(target.Name) ?? target.Name;
                    if (existing?.MessageId == messageId)
                        continue;
                    othersByUserId[userIdText] = new ReadReceipt(GetOrAddUser(GetOrAddUser(userId), room), messageId, timestamp);
                    othersChanged = true;
                }
            }
        }
        if (othersChanged)
            room.ReadReceipts = othersByUserId!.Values.ToList();
    }

    /// <summary>Returns whether the room's members changed.</summary>
    /// <param name="fromTimeline">
    /// Whether the events come from the timeline, where each one is a change. The state section also brings members
    /// the client just didn't know yet.
    /// </param>
    private bool HandleStateReceived(MatrixId roomId, List<RoomEvent> events, bool fromTimeline)
    {
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        ArgumentNullException.ThrowIfNull(events, nameof(events));
        var room = GetOrAddRoom(roomId);
        var membersChanged = false;

        foreach (var e in events)
        {
            // Encryption cannot be disabled by clearing/redacting its content or
            // by advertising an algorithm this text-only client cannot interpret.
            if (e?.Type == "m.room.encryption" && e.StateKey == "")
            {
                lock (room)
                    room.HasEncryptionState = true;
            }
            if (e == null || e.StateKey == null || string.IsNullOrEmpty(e.Type) ||
                e.Content is not { ValueKind: JsonValueKind.Object })
            {
                Logger.LogWarning("Received malformed state event in room {RoomId}. Type {Type}", roomId.Full, e?.Type);
                continue;
            }

            var stateEvent = new RoomStateEvent(e);
            lock (room)
            {
                room.StateEvents = room.StateEvents.SetItem((e.Type, e.StateKey), stateEvent);
            }

            try
            {
                membersChanged |= ApplyStateEvent(room, e, fromTimeline);
            }
            catch (Exception ex) when (IsEventError(ex))
            {
                // One malformed/redacted event must not discard the rest of the sync.
                Logger.LogWarning(ex, "Could not interpret state event {Type} in room {RoomId}.", e.Type, roomId.Full);
            }
        }
        return membersChanged;
    }

    /// <summary>Returns whether the room's members changed.</summary>
    private bool ApplyStateEvent(Room room, RoomEvent e, bool fromTimeline)
    {
        switch (e.Type)
        {
            case "m.room.member":
                return HandleRoomMemberEvent(room, e, fromTimeline);
            case "m.room.name" when e.StateKey == "":
                var name = ParseContent<RoomNameContent>(e.Content!.Value)?.Name;
                lock (room)
                    room.Name = string.IsNullOrWhiteSpace(name) ? null : name;
                break;
            case "m.room.topic" when e.StateKey == "":
                var topic = ParseContent<RoomTopicContent>(e.Content!.Value)?.Topic;
                lock (room)
                    room.Topic = string.IsNullOrWhiteSpace(topic) ? null : topic;
                break;
            case "m.room.avatar" when e.StateKey == "":
                var url = ParseContent<RoomAvatarContent>(e.Content!.Value)?.Url;
                lock (room)
                    room.AvatarUrl = string.IsNullOrWhiteSpace(url) ? null : url;
                break;
            case "m.room.canonical_alias" when e.StateKey == "":
                var parsed = ParseContent<CanonicalAliasContent>(e.Content!.Value);
                RoomAlias.TryParse(parsed?.Alias, out MatrixId? alias);
                var altAliases = parsed?.AltAliases?.Select(a => RoomAlias.TryParse(a, out MatrixId? id) ? id : null).Where(id => id != null).Select(id => id!).ToList();
                lock (room)
                {
                    room.CanonicalAlias = alias;
                    if (altAliases != null)
                        room.AltAliases = room.AltAliases?.Union(altAliases).ToList() ?? altAliases;
                }
                break;
            case "m.room.encryption":
                if (e.StateKey == "")
                    HandleRoomEncryptionEvent(room, e.Content);
                break;
            case "m.room.create" when e.StateKey == "":
                // The room type is set at creation and never changes.
                if (IsSpaceType(e.Content!.Value) && room.Space == null)
                {
                    lock (room)
                        room.Space = new Space(room);
                }
                break;
            case "m.space.child":
                // Read from Room.StateEvents after the sync, see UpdateSpaceLinks.
                break;
            case "m.room.power_levels":
                // Room.PowerLevels reads it from Room.StateEvents.
                break;
            case "m.room.tombstone":
                // Read from Room.StateEvents after the sync, see UpdateReplacedRooms.
                break;
            default:
                // Room.StateEvents keeps the raw content of every state event.
                Diagnostics.ReportUnhandled(Logger, UnhandledKind.StateEvent, e.Type, e);
                break;
        }
        return false;
    }

    /// <summary>Who removed the current user from a room they left, from their member event in the leave section. Null if they left by themselves.</summary>
    private RoomRemoval? ReadRemoval(Room room, JsonElement leftRoom)
    {
        var ownId = CurrentUser.UserId.Full;
        RoomEvent? memberEvent = null;
        // The timeline holds the newest events; the state section the state before them.
        foreach (var section in (string[])["state", "timeline"])
        {
            if (leftRoom.ValueKind != JsonValueKind.Object || !leftRoom.TryGetProperty(section, out var part)
                || part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var e in events.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    && type.GetString() == "m.room.member" && e.TryGetProperty("state_key", out var stateKey)
                    && stateKey.ValueKind == JsonValueKind.String && stateKey.GetString() == ownId)
                {
                    try
                    {
                        memberEvent = e.Deserialize<RoomEvent>();
                    }
                    catch (JsonException ex)
                    {
                        Logger.LogWarning(ex, "Could not read the own member event when leaving room {RoomId}.", room.RoomId.Full);
                    }
                }
            }
        }
        if (memberEvent?.Content is not { ValueKind: JsonValueKind.Object } content || memberEvent.Sender == ownId
            || !UserId.TryParse(memberEvent.Sender, out var senderId) || senderId == null)
            return null;
        var isBanned = content.TryGetProperty("membership", out var membership) && membership.ValueKind == JsonValueKind.String
            && membership.GetString() == "ban";
        return new RoomRemoval(GetOrAddUser(GetOrAddUser(senderId), room), Room.ReadReason(content), isBanned);
    }

    /// <summary>Returns whether this changed the room's members, see <see cref="HandleStateReceived"/>.</summary>
    private bool HandleRoomMemberEvent(Room room, RoomEvent e, bool fromTimeline)
    {
        var roomMember = ParseContent<RoomMemberContent>((JsonElement)e.Content!);
        if (roomMember == null || !Enum.IsDefined(roomMember.Membership))
        {
            Logger.LogWarning("Received invalid m.room.member content in room {RoomId}.", room.RoomId.Full);
            return false;
        }
        var userIdStr = e.StateKey ?? e.Sender;
        if (!UserId.TryParse(userIdStr, out MatrixId? userId) || userId == null)
        {
            Logger.LogWarning("Received m.room.member event with invalid user ID: {UserId} in room {RoomId}.", userIdStr, room.RoomId.Full);
            return false;
        }
        var wasKnown = room.Users.TryGetValue(userId.Full, out var known) && known.Membership != null;
        var user = GetOrAddUser(userId);
        RoomUser? roomUser = GetOrAddUser(user, room);
        Encryption?.OnMembershipChanged(room.RoomId.Full, roomMember.Membership);

        var changed = roomUser.RoomName != roomMember.DisplayName || roomUser.AvatarUrl != roomMember.AvatarUrl ||
            roomUser.Membership != roomMember.Membership;
        // A profile change reaches us as new member events in every room. A name for one room looks the same.
        if (wasKnown && user == CurrentUser && (roomUser.RoomName != roomMember.DisplayName || roomUser.AvatarUrl != roomMember.AvatarUrl))
            _ownMemberChanged = true;
        if (changed)
        {
            lock (roomUser)
            {
                roomUser.RoomName = roomMember.DisplayName;
                roomUser.AvatarUrl = roomMember.AvatarUrl;
                roomUser.Membership = roomMember.Membership;
            }
        }

        return fromTimeline || (wasKnown && changed);
    }

    /// <summary>
    /// Adds members loaded with <see cref="Room.GetMembersAsync"/> or with a history page. Members the client already
    /// knows stay as they are: the sync keeps them current, and the loaded list may be older. A history page shows the
    /// members as they were back then, so it only fills in names and pictures; their membership stays unknown until the
    /// sync or the full member list brings it.
    /// </summary>
    internal void AddLoadedMembers(Room room, List<RoomEvent> events, bool isCurrentState = true)
    {
        foreach (var e in events)
        {
            if (e?.Type != "m.room.member" || e.StateKey == null || e.Content is not { ValueKind: JsonValueKind.Object } content ||
                !UserId.TryParse(e.StateKey, out MatrixId? userId) || userId == null)
                continue;
            if (room.Users.TryGetValue(userId.Full, out var known) && known.Membership != null)
                continue;
            RoomMemberContent? member;
            try
            {
                member = ParseContent<RoomMemberContent>(content);
            }
            catch (JsonException ex)
            {
                Logger.LogWarning(ex, "Could not interpret loaded member {UserId} in room {RoomId}.", userId.Full, room.RoomId.Full);
                continue;
            }
            if (member == null || !Enum.IsDefined(member.Membership))
                continue;
            var roomUser = GetOrAddUser(GetOrAddUser(userId), room);
            lock (roomUser)
            {
                roomUser.RoomName = member.DisplayName;
                roomUser.AvatarUrl = member.AvatarUrl;
                if (isCurrentState)
                    roomUser.Membership = member.Membership;
            }
            if (isCurrentState)
            {
                // Keeps who changed the membership and why, for the list of banned users.
                lock (room)
                {
                    if (!room.StateEvents.ContainsKey((e.Type, e.StateKey)))
                        room.StateEvents = room.StateEvents.SetItem((e.Type, e.StateKey), new RoomStateEvent(e));
                }
            }
        }
    }

    private void HandleInviteEncryptionState(string roomIdString, SyncInvitedRoom? invitedRoom)
    {
        if (invitedRoom?.InviteState?.Events is not { } events ||
            !RoomId.TryParse(roomIdString, out var roomId) || roomId == null)
            return;

        foreach (var ev in events)
        {
            if (ev?.Type != "m.room.encryption" || ev.StateKey != "")
                continue;

            var room = GetOrAddRoom(roomId);
            lock (room)
                room.HasEncryptionState = true;
            try
            {
                HandleRoomEncryptionEvent(room, ev.Content);
            }
            catch (Exception ex) when (IsEventError(ex))
            {
                Logger.LogWarning(ex, "Could not interpret encryption invite state in room {RoomId}.", roomId.Full);
            }
        }
    }

    /// <summary>Reads the invite preview. Returns null when it doesn't hold the invite itself, so nobody can be named as inviter.</summary>
    private RoomInvite? ReadInvite(string roomIdString, SyncInvitedRoom? invitedRoom)
    {
        if (!RoomId.TryParse(roomIdString, out var roomId) || roomId == null)
        {
            Logger.LogWarning("Received invite for room with invalid ID: {RoomId}", roomIdString);
            return null;
        }

        var events = invitedRoom?.InviteState?.Events?.Where(e => e != null).ToList() ?? [];
        T? Parse<T>(StrippedStateEvent e) where T : class
        {
            try
            {
                return ParseContent<T>(e.Content);
            }
            catch (Exception ex) when (IsEventError(ex))
            {
                Logger.LogWarning(ex, "Could not interpret {Type} in the invite to room {RoomId}.", e.Type, roomId.Full);
                return null;
            }
        }
        StrippedStateEvent? RoomState(string type) => events.FirstOrDefault(e => e.Type == type && e.StateKey == "");

        var ownMember = events.FirstOrDefault(e => e.Type == "m.room.member" && e.StateKey == CurrentUser.UserId.Full);
        if (ownMember == null || !UserId.TryParse(ownMember.Sender, out var inviterId) || inviterId == null)
        {
            Logger.LogWarning("The invite to room {RoomId} doesn't say who sent it. Ignoring it.", roomId.Full);
            return null;
        }
        var inviter = new RoomUser(GetOrAddUser(inviterId));
        if (events.FirstOrDefault(e => e.Type == "m.room.member" && e.StateKey == inviterId.Full) is { } inviterMember &&
            Parse<RoomMemberContent>(inviterMember) is { } inviterContent)
        {
            inviter.RoomName = string.IsNullOrWhiteSpace(inviterContent.DisplayName) ? null : inviterContent.DisplayName;
            inviter.AvatarUrl = inviterContent.AvatarUrl;
        }

        foreach (var e in events)
        {
            if (e.Type is not ("m.room.member" or "m.room.encryption" or "m.room.name" or "m.room.topic" or "m.room.avatar" or "m.room.canonical_alias" or "m.room.create"))
                Diagnostics.ReportUnhandled(Logger, UnhandledKind.InviteStateEvent, e.Type, e);
        }

        var name = RoomState("m.room.name") is { } nameEvent ? Parse<RoomNameContent>(nameEvent)?.Name : null;
        var topic = RoomState("m.room.topic") is { } topicEvent ? Parse<RoomTopicContent>(topicEvent)?.Topic : null;
        var avatarUrl = RoomState("m.room.avatar") is { } avatarEvent ? Parse<RoomAvatarContent>(avatarEvent)?.Url : null;
        MatrixId? alias = null;
        if (RoomState("m.room.canonical_alias") is { } aliasEvent)
            RoomAlias.TryParse(Parse<CanonicalAliasContent>(aliasEvent)?.Alias, out alias);

        var invite = new RoomInvite(this, roomId, inviter,
            roomName: string.IsNullOrWhiteSpace(name) ? null : name,
            topic: string.IsNullOrWhiteSpace(topic) ? null : topic,
            avatarUrl: string.IsNullOrWhiteSpace(avatarUrl) ? null : avatarUrl,
            canonicalAlias: alias,
            isDirect: Parse<RoomMemberContent>(ownMember)?.IsDirect == true,
            isEncrypted: RoomState("m.room.encryption") != null,
            isSpace: RoomState("m.room.create") is { } createEvent && IsSpaceType(createEvent.Content));
        Logger.LogInformation("Received {Invite}", invite);
        return invite;
    }

    /// <summary>Returns whether the room's members changed.</summary>
    private bool HandleTimelineReceived(MatrixId roomId, SyncTimeline timeline, List<Update> updates)
    {
        ArgumentNullException.ThrowIfNull(roomId, nameof(roomId));
        var room = GetOrAddRoom(roomId);
        var membersChanged = false;

        lock (room.TimelineLock)
        {
            var cache = room.Cache;
            // A limited timeline skipped events since the previous sync. The cache holds no gaps, so it starts over,
            // and a history walk crosses the gap.
            if (timeline.Limited == true)
            {
                cache.Clear();
                room.ReadState.Clear();
                updates.Add(new RoomChanged(room, RoomChange.MessagesSkipped));
            }
            var wasEmpty = cache.IsEmpty;
            foreach (var e in timeline.Events ?? [])
            {
                if (e == null)
                {
                    Logger.LogWarning("Received null timeline event in room {RoomId}.", roomId.Full);
                    continue;
                }
                var isOwn = e.Sender == CurrentUser.UserId.Full;
                var isMessage = false;
                var isThreadReply = false;
                try
                {
                    // The presence of state_key (including "") identifies state, not
                    // a hardcoded list of event types. State precedes message dispatch.
                    if (e.StateKey != null)
                        membersChanged |= HandleStateReceived(roomId, [e], fromTimeline: true);
                    else if (!cache.Contains(e.EventId) && ReadEntry(room, e, live: true) is { } entry)
                    {
                        AddLiveEntry(room, entry, updates);
                        isMessage = entry is MessageEntry { IsDeleted: false };
                        isThreadReply = entry is MessageEntry { ThreadRootId: not null };
                    }
                }
                catch (Exception ex) when (IsEventError(ex))
                {
                    Logger.LogWarning(ex, "Could not interpret timeline event {Type} in room {RoomId}.", e.Type, roomId.Full);
                }
                room.ReadState.Add(e.EventId, isOwn, isMessage, isThreadReply);
            }
            // History walks continue from the first events the sync delivers for a room.
            if (wasEmpty)
                cache.OlderToken = timeline.PrevBatch;
            cache.Trim();
        }
        return membersChanged;
    }

    /// <summary>Adds an event from the sync to the room's cache and reports what it changed.</summary>
    private void AddLiveEntry(Room room, TimelineEntry entry, List<Update> updates)
    {
        var cache = room.Cache;
        var redacted = entry is RedactionEntry redaction ? cache.Find(redaction.TargetId) : null;
        var targetId = entry switch
        {
            EditEntry edit => edit.TargetId,
            ReactionEntry reaction => reaction.TargetId,
            RedactionEntry => redacted switch
            {
                MessageEntry message => message.EventId,
                EditEntry edit => edit.TargetId,
                ReactionEntry reaction => reaction.TargetId,
                _ => null,
            },
            _ => null,
        };
        var target = targetId == null ? null : cache.FindMessage(targetId);
        var before = target == null ? null : cache.Build(target);
        cache.Append(entry);

        if (entry is MessageEntry newMessage)
        {
            // A message deleted before we saw it never comes out as new. History shows where it was.
            if (newMessage.IsDeleted)
                return;
            updates.Add(new NewMessage(cache.Build(newMessage)));
            AddThreadChange(room, newMessage, updates);
            return;
        }
        if (targetId == null)
        {
            Logger.LogDebug("Event {EventId} in room {RoomId} deletes an event the client never saw.", entry.EventId, room.RoomId.Full);
            return;
        }
        if (target == null || before == null)
        {
            // Edits and reactions of edits or reactions aren't changes to a message.
            if (cache.Find(targetId) != null)
                return;
            // Without the message, the client can't tell whether the change took effect. It reports it anyway.
            MessageChange? unknownChange = entry switch
            {
                EditEntry => MessageChange.Edited,
                ReactionEntry => MessageChange.Reactions,
                RedactionEntry when redacted is EditEntry => MessageChange.Edited,
                RedactionEntry when redacted is ReactionEntry => MessageChange.Reactions,
                _ => null,
            };
            if (unknownChange != null)
                updates.Add(new MessageChanged(new MessageReference(room, targetId), null, unknownChange.Value));
            return;
        }

        if (entry is EditEntry editEntry && !TimelineCache.IsValidEdit(target, editEntry))
        {
            Logger.LogDebug("Ignoring invalid edit {EventId} of message {TargetId} in room {RoomId}.", editEntry.EventId, target.EventId, room.RoomId.Full);
            return;
        }
        var after = cache.Build(target);
        MessageChange? change = entry switch
        {
            EditEntry or RedactionEntry when redacted is not MessageEntry && after.CurrentEditId != before.CurrentEditId => MessageChange.Edited,
            ReactionEntry reaction when !before.HasReaction(reaction.Key, reaction.User) && after.HasReaction(reaction.Key, reaction.User) => MessageChange.Reactions,
            RedactionEntry when redacted is MessageEntry && !before.IsDeleted => MessageChange.Deleted,
            RedactionEntry when redacted is ReactionEntry reaction && before.HasReaction(reaction.Key, reaction.User) && !after.HasReaction(reaction.Key, reaction.User) => MessageChange.Reactions,
            _ => null,
        };
        if (change == null)
            return;
        updates.Add(new MessageChanged(new MessageReference(room, target.EventId), after, change.Value));
        if (change != MessageChange.Reactions)
            AddThreadChange(room, target, updates);
    }

    /// <summary>Reports the thread root as changed when one of its replies was added, edited or deleted.</summary>
    private static void AddThreadChange(Room room, MessageEntry reply, List<Update> updates)
    {
        if (reply.ThreadRootId is not { } rootId)
            return;
        var root = room.Cache.FindMessage(rootId);
        updates.Add(new MessageChanged(new MessageReference(room, rootId), root == null ? null : room.Cache.Build(root), MessageChange.Thread));
    }

    /// <summary>Reads a page of history, newest event first, and returns the entries for a cache in the same order.</summary>
    internal List<TimelineEntry> ReadHistoryEntries(Room room, List<RoomEvent> events)
    {
        List<TimelineEntry> entries = [];
        foreach (var e in events)
        {
            try
            {
                if (e.StateKey == null && ReadEntry(room, e, live: false) is { } entry)
                    entries.Add(entry);
            }
            catch (Exception ex) when (IsEventError(ex))
            {
                Logger.LogWarning(ex, "Could not interpret event {Type} in the history of room {RoomId}.", e.Type, room.RoomId.Full);
            }
        }
        return entries;
    }

    /// <summary>
    /// Reads a room event that isn't state, decrypting it if needed. Returns null for events the cache doesn't keep.
    /// <paramref name="live"/> is true for events from the sync and false for history.
    /// </summary>
    private TimelineEntry? ReadEntry(Room room, RoomEvent e, bool live)
    {
        // The server stops sending events of ignored users, but a sync or page may have started before.
        if (IsIgnored(e.Sender))
            return null;
        var isEncrypted = e.Type == "m.room.encrypted";
        if (e.Unsigned?.RedactedBecause != null)
        {
            if (isEncrypted || e.Type == "m.room.message")
                return CreateTombstone(room, e, isEncrypted);
            Logger.LogDebug("Skipping event {EventId} in room {RoomId}: it was deleted.", e.EventId, room.RoomId.Full);
            return null;
        }

        if (isEncrypted)
        {
            if (DecryptRoomEvent(room, e) is not { } decrypted)
                return null;
            e = decrypted;
        }

        if (e.Content is not { ValueKind: JsonValueKind.Object } content)
        {
            Logger.LogWarning("Received event {Type} without object content in room {RoomId}.", e.Type, room.RoomId.Full);
            return null;
        }

        switch (e.Type)
        {
            case "m.room.message":
                // Decrypted content stays out of the logs.
                var messageContent = ParseContent<RoomMessageContent>(content, withExamples: !isEncrypted);
                if (messageContent == null)
                    return null;
                return messageContent.RelatesTo?.RelType == "m.replace"
                    ? ReadEdit(room, e, messageContent, isEncrypted)
                    : ReadMessage(room, e, messageContent, isEncrypted);
            case "m.reaction":
                return ReadReaction(room, e, ParseContent<ReactionContent>(content, withExamples: !isEncrypted));
            case "m.room.redaction" when !isEncrypted:
                return ReadRedaction(room, e, ParseContent<RedactionContent>(content));
            default:
                if (live)
                    Diagnostics.ReportUnhandled(Logger, UnhandledKind.TimelineEvent, e.Type, isEncrypted ? null : e);
                return null;
        }
    }

    private MessageEntry? ReadMessage(Room room, RoomEvent e, RoomMessageContent content, bool isEncrypted)
    {
        if (content.MsgType == "m.server_notice" && !room.IsServerNoticeRoom)
        {
            Logger.LogDebug("Ignoring server notice {EventId} outside the server notices room {RoomId}.", e.EventId, room.RoomId.Full);
            return null;
        }
        if (GetRoomUser(room, e.Sender) is not { } sender)
            return null;
        var kind = ToMessageKind(content.MsgType);
        if (kind == MessageKind.Unknown)
            Diagnostics.ReportUnhandled(Logger, UnhandledKind.MsgType, content.MsgType, isEncrypted ? null : e);
        ReportUnhandledRelation(content.RelatesTo, isEncrypted ? null : e);

        var relatesTo = content.RelatesTo;
        var threadRootId = relatesTo?.RelType == "m.thread" ? relatesTo.EventId : null;
        // A thread message carries a reply to the previous thread message as a fallback for clients without threads.
        var replyToId = threadRootId != null && relatesTo!.IsFallingBack == true ? null : relatesTo?.InReplyTo?.EventId;

        var message = new MessageEntry(e.EventId, sender, DateTimeOffset.FromUnixTimeMilliseconds(e.OriginServerTs),
            sender.User.UserId.Equals(CurrentUser.UserId), isEncrypted, replyToId, threadRootId,
            ToMessageContent(room, e, content),
            IsDeleted: false, BundledEdit: null, BundledThread: null, TransactionId: e.Unsigned?.TransactionId);

        if (e.Unsigned?.Relations?.Replace is { } bundledEdit && ReadBundledEdit(room, bundledEdit) is { } edit && edit.TargetId == message.EventId
            && TimelineCache.IsValidEdit(message, edit))
        {
            message = message with { BundledEdit = edit.Edit };
        }
        if (e.Unsigned?.Relations?.Thread is { } thread)
        {
            var latestReply = thread.LatestEvent is { } latest ? ReadEntry(room, latest, live: false) as MessageEntry : null;
            message = message with { BundledThread = new BundledThreadSummary(thread.Count, latestReply, thread.CurrentUserParticipated) };
        }
        return message;
    }

    /// <summary>A deleted message in history. Its content and relations are gone.</summary>
    private MessageEntry? CreateTombstone(Room room, RoomEvent e, bool isEncrypted)
    {
        if (GetRoomUser(room, e.Sender) is not { } sender)
            return null;
        return new MessageEntry(e.EventId, sender, DateTimeOffset.FromUnixTimeMilliseconds(e.OriginServerTs),
            sender.User.UserId.Equals(CurrentUser.UserId), isEncrypted, null, null, MessageContent.Deleted,
            IsDeleted: true, BundledEdit: null, BundledThread: null);
    }

    private EditEntry? ReadBundledEdit(Room room, RoomEvent edit)
    {
        var isEncrypted = edit.Type == "m.room.encrypted";
        if (isEncrypted)
        {
            if (DecryptRoomEvent(room, edit) is not { } decrypted)
                return null;
            edit = decrypted;
        }
        if (edit.Type != "m.room.message" || edit.Content is not { ValueKind: JsonValueKind.Object } content ||
            ParseContent<RoomMessageContent>(content, withExamples: !isEncrypted) is not { RelatesTo.RelType: "m.replace" } editContent)
        {
            return null;
        }
        return ReadEdit(room, edit, editContent, isEncrypted);
    }

    private EditEntry? ReadEdit(Room room, RoomEvent e, RoomMessageContent content, bool isEncrypted)
    {
        if (content.RelatesTo?.EventId is not { } targetId || content.NewContent is not { } newContent)
        {
            Logger.LogDebug("Ignoring edit {EventId} in room {RoomId}: it has no target or no new content.", e.EventId, room.RoomId.Full);
            return null;
        }
        return new EditEntry(e.EventId, targetId, e.Sender, isEncrypted, new MessageEdit(e.EventId, DateTimeOffset.FromUnixTimeMilliseconds(e.OriginServerTs),
            ToMessageContent(room, e, newContent)));
    }

    private ReactionEntry? ReadReaction(Room room, RoomEvent e, ReactionContent? content)
    {
        if (content?.RelatesTo is not { RelType: "m.annotation" } relation)
        {
            Diagnostics.ReportUnhandled(Logger, UnhandledKind.Relation, content?.RelatesTo.RelType ?? "m.reaction without relation", e);
            return null;
        }
        return GetRoomUser(room, e.Sender) is { } user ? new ReactionEntry(e.EventId, relation.EventId, relation.Key, user) : null;
    }

    private RedactionEntry? ReadRedaction(Room room, RoomEvent e, RedactionContent? content)
    {
        if ((content?.Redacts ?? e.Redacts) is not { } redactedId)
        {
            Logger.LogWarning("Received redaction {EventId} without a target in room {RoomId}.", e.EventId, room.RoomId.Full);
            return null;
        }
        return GetRoomUser(room, e.Sender) is { } redactedBy ? new RedactionEntry(e.EventId, redactedId, redactedBy) : null;
    }

    /// <param name="e">The message or edit event the content belongs to, for logging.</param>
    private MessageContent ToMessageContent(Room room, RoomEvent e, MessageBodyContent content)
    {
        var kind = ToMessageKind(content.MsgType);
        // Required by the spec, but an explicit null passes deserialization.
        var body = content.Body ?? "";
        var html = content.Format == "org.matrix.custom.html" ? content.FormattedBody : null;
        if (content is RoomMessageContent { RelatesTo.InReplyTo: not null })
        {
            body = ReplyFallback.StripFromBody(body);
            html = html == null ? null : ReplyFallback.StripFromHtml(html);
        }
        Attachment? attachment = null;
        if (kind is MessageKind.Image or MessageKind.File or MessageKind.Audio or MessageKind.Video)
        {
            attachment = Attachment.FromContent(this, kind, content);
            if (attachment == null)
            {
                Logger.LogWarning("Message {EventId} in room {RoomId} is a {MsgType} without a usable file.", e.EventId, room.RoomId.Full, content.MsgType);
            }
            else if (string.IsNullOrEmpty(content.FileName) || content.FileName == body)
            {
                // Without a separate file name, the body holds the file name and there is no caption.
                body = "";
                html = null;
            }
        }
        var mentionedUsers = content.Mentions?.UserIds?
            .Select(id => GetRoomUser(room, id))
            .OfType<RoomUser>()
            .ToList() ?? [];
        return new MessageContent(kind, body, html, mentionedUsers, attachment);
    }

    private static MessageKind ToMessageKind(string msgType) => msgType switch
    {
        "m.text" => MessageKind.Text,
        "m.notice" or "m.server_notice" => MessageKind.Notice,
        "m.emote" => MessageKind.Emote,
        "m.image" => MessageKind.Image,
        "m.file" => MessageKind.File,
        "m.audio" => MessageKind.Audio,
        "m.video" => MessageKind.Video,
        _ => MessageKind.Unknown,
    };

    private RoomUser? GetRoomUser(Room room, string? userId)
    {
        if (!UserId.TryParse(userId, out var parsed) || parsed == null)
        {
            Logger.LogWarning("Received an event with invalid user ID {UserId} in room {RoomId}.", userId, room.RoomId.Full);
            return null;
        }
        return GetOrAddUser(GetOrAddUser(parsed), room);
    }

    /// <summary>Decrypts an m.room.encrypted event, or reports why it can't and returns null.</summary>
    internal RoomEvent? DecryptRoomEvent(Room room, RoomEvent e)
    {
        string failure;
        if (Encryption == null)
        {
            Logger.LogDebug("Ignoring encrypted event {EventId} in room {RoomId}: encryption is not enabled.", e.EventId, room.RoomId.Full);
            failure = "encryption is not enabled for this client";
        }
        else if (Encryption.DecryptRoomEvent(room.RoomId.Full, e, out var engineFailure) is { } decrypted)
        {
            return decrypted;
        }
        else
        {
            failure = engineFailure ?? "unknown error";
        }

        // A reaction we can't decrypt isn't worth an issue.
        if (_reportMessages && !IsAnnotation(e))
        {
            ReportIssue(ClientIssueKind.DecryptionFailed,
                $"Could not decrypt event {e.EventId} from {e.Sender} in room {room.RoomId.Full}: {failure}.",
                room, e.Sender, e.EventId);
        }
        return null;
    }

    private static bool IsAnnotation(RoomEvent e)
        => e.Content is { ValueKind: JsonValueKind.Object } content &&
           content.TryGetProperty("m.relates_to", out var relatesTo) && relatesTo.ValueKind == JsonValueKind.Object &&
           relatesTo.TryGetProperty("rel_type", out var relType) && relType.ValueKind == JsonValueKind.String &&
           relType.GetString() == "m.annotation";

    internal void ReportIssue(ClientIssueKind kind, string message, Room? room = null, string? userId = null,
        string? eventId = null, Exception? exception = null)
    {
        RoomUser? user = null;
        if (room != null && userId != null && UserId.TryParse(userId, out var parsedUserId) && parsedUserId != null)
            user = GetOrAddUser(GetOrAddUser(parsedUserId), room);
        _updates.Writer.TryWrite(new ClientIssue(kind, message, room, user, eventId, exception));
    }

    private void HandleRoomEncryptionEvent(Room room, JsonElement? content)
    {
        if (content is not { ValueKind: JsonValueKind.Object })
        {
            Logger.LogWarning("Received encryption state without object content in room {RoomId}.", room.RoomId.Full);
            return;
        }

        var encryptionEvent = ParseContent<RoomEncryptionContent>(content.Value);
        if(encryptionEvent == null)
        {
            Logger.LogWarning("Received m.room.encryption event deserialize returned null in room {RoomId}.", room.RoomId.Full);
            return;
        }

        if (string.IsNullOrWhiteSpace(encryptionEvent.Algorithm))
        {
            Logger.LogWarning("Received encryption state without an algorithm in room {RoomId}.", room.RoomId.Full);
            return;
        }

        lock (room)
        {
            room.Encryption = new RoomEncryption(encryptionEvent.Algorithm);
        }
        if (encryptionEvent.Algorithm != "m.megolm.v1.aes-sha2")
            Logger.LogWarning("Received unknown encryption algorithm {Algorithm} in room {RoomId}.", encryptionEvent.Algorithm, room.RoomId.Full);
    }

    internal User GetOrAddUser(MatrixId id)
    {
        return _users.GetOrAdd(id.Full, (_) => new User(id));
    }

    internal Room GetOrAddRoom(MatrixId id)
    {
        return _rooms.GetOrAdd(id.Full, (_) => new Room(id, this));
    }

    internal bool IsRoomEncrypted(MatrixId id)
        => _rooms.TryGetValue(id.Full, out var room) && room.IsEncrypted;

    internal RoomUser GetOrAddUser(User user, Room room)
    {
        if(room.Users.TryGetValue(user.UserId.Full, out var roomUser) && roomUser != null)
            {
                return roomUser;
            }

        lock(room)
        {
            if(room.Users.TryGetValue(user.UserId.Full, out roomUser) && roomUser != null)
            {
                return roomUser;
            }
            roomUser = new RoomUser(user, room);
            room.Users = room.Users.Add(user.UserId.Full, roomUser);
            return roomUser;
        }
    }

    private void HandleAccountDataReceived(MatrixId? roomId, List<BasicEvent> accountData, List<Update> updates)
    {
        var kind = roomId == null ? UnhandledKind.AccountData : UnhandledKind.RoomAccountData;
        foreach (var ev in accountData)
        {
            if (ev == null)
                continue;
            try
            {
                // Element writes the unstable name of MSC3230.
                if (roomId != null && ev.Type is "m.space_order" or "org.matrix.msc3230.space_order")
                {
                    var room = GetOrAddRoom(roomId);
                    var order = ev.Content is { ValueKind: JsonValueKind.Object } content && content.TryGetProperty("order", out var value)
                        ? ReadOrder(value) : null;
                    lock (room)
                        room.SpaceOrder = order;
                    continue;
                }
                if (roomId != null && ev.Type == "m.tag")
                {
                    var room = GetOrAddRoom(roomId);
                    JsonElement? tags = ev.Content is { ValueKind: JsonValueKind.Object } content && content.TryGetProperty("tags", out var value) &&
                        value.ValueKind == JsonValueKind.Object ? value : null;
                    lock (room)
                    {
                        room.HasFavouriteTag = tags?.TryGetProperty("m.favourite", out _) == true;
                        room.HasLowPriorityTag = tags?.TryGetProperty("m.lowpriority", out _) == true;
                        room.IsServerNoticeRoom = tags?.TryGetProperty("m.server_notice", out _) == true;
                    }
                    continue;
                }
                if (roomId == null && ev.Type == "m.direct")
                {
                    _directRooms = ReadDirectRooms(ev.Content);
                    continue;
                }
                if (roomId == null && ev.Type == "m.ignored_user_list")
                {
                    // Our own changes are applied already, so only those from other apps differ.
                    var ignored = ReadIgnoredUsers(ev.Content);
                    if (!ignored.SetEquals(_ignoredUsers))
                    {
                        _ignoredUsers = ignored;
                        if (_hasSynced)
                            updates.Add(new IgnoredUsersChanged());
                    }
                    continue;
                }
                Diagnostics.ReportUnhandled(Logger, kind, ev.Type, ev);
            }
            catch (Exception ex) when (IsEventError(ex))
            {
                Logger.LogWarning(ex, "Could not interpret account data {Type}.", ev.Type);
            }
        }
    }

    /// <summary>Room IDs by user ID. Entries that aren't lists of strings are skipped.</summary>
    private static ImmutableDictionary<string, ImmutableList<string>> ReadDirectRooms(JsonElement? content)
    {
        var directRooms = ImmutableDictionary.CreateBuilder<string, ImmutableList<string>>(StringComparer.Ordinal);
        if (content is not { ValueKind: JsonValueKind.Object } users)
            return directRooms.ToImmutable();
        foreach (var user in users.EnumerateObject())
        {
            if (user.Value.ValueKind != JsonValueKind.Array)
                continue;
            directRooms[user.Name] = [.. user.Value.EnumerateArray()
                .Where(roomId => roomId.ValueKind == JsonValueKind.String).Select(roomId => roomId.GetString()!)];
        }
        return directRooms.ToImmutable();
    }

    /// <summary>
    /// Sets <see cref="Room.IsDirect"/> from m.direct. Rooms joined or left in this sync already got their own update.
    /// </summary>
    private void UpdateDirectRooms(HashSet<Room> joinedOrLeft, List<Update> updates)
    {
        var directRoomIds = _directRooms.Values.SelectMany(roomIds => roomIds).ToHashSet(StringComparer.Ordinal);
        foreach (var room in _rooms.Values)
        {
            var isDirect = room.Space == null && directRoomIds.Contains(room.RoomId.Full);
            if (isDirect == room.IsDirect)
                continue;
            lock (room)
                room.IsDirect = isDirect;
            if (_hasSynced && room.IsJoined && !joinedOrLeft.Contains(room))
                updates.Add(new RoomChanged(room, RoomChange.Direct));
        }
    }

    /// <summary>
    /// Returns the direct chat with the user, or creates one and invites them. An existing chat is one m.direct lists for
    /// the user, that the current user is in and the other user didn't leave; with several, the one with the newest message.
    /// A new chat is unencrypted, recorded in m.direct, and returned once the sync joined it and marked it as direct, so it
    /// is in <see cref="Rooms"/> by then.
    /// </summary>
    public async Task<Room> GetOrCreateDirectRoomAsync(MatrixId userId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userId);
        if (FindDirectRoom(userId) is { } existing)
            return existing;

        var content = new JsonObject
        {
            ["preset"] = "trusted_private_chat",
            ["is_direct"] = true,
            ["invite"] = new JsonArray(userId.Full),
        };
        var roomId = await PostCreateRoomAsync(content, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Created direct chat {RoomId} with {UserId}.", roomId.Full, userId.Full);
        var isRecorded = await AddDirectRoomAsync(userId, roomId, cancellationToken).ConfigureAwait(false);
        await WaitForSyncAsync(() => _rooms.TryGetValue(roomId.Full, out var room) && room.IsJoined && (room.IsDirect || !isRecorded),
            cancellationToken).ConfigureAwait(false);
        return _rooms[roomId.Full];
    }

    /// <summary>
    /// Creates a room and returns it once the sync has delivered it, so it is in <see cref="Rooms"/> by then. A private
    /// room is invite only; anyone can join a public one through its address. Public rooms aren't listed in the server's
    /// room directory.
    /// </summary>
    /// <param name="alias">
    /// The address without # and server, like "rsmatrix" for #rsmatrix:example.org. A taken address throws
    /// <see cref="MatrixResponseException"/> with M_ROOM_IN_USE, and no room is created.
    /// </param>
    /// <param name="encrypted">Encrypts the room from the start. Encryption can't be turned off later.</param>
    /// <exception cref="NotSupportedException"><paramref name="encrypted"/> is set and this client has encryption off.</exception>
    public async Task<Room> CreateRoomAsync(string name, string? topic = null, IReadOnlyList<MatrixId>? invite = null,
        string? alias = null, bool isPublic = false, bool encrypted = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (alias != null && (alias.Length == 0 || alias.IndexOfAny(['#', ':']) >= 0))
            throw new ArgumentException("Pass the address without # and server, like \"rsmatrix\".", nameof(alias));
        if (encrypted && Encryption == null)
            throw new NotSupportedException("This client has encryption off, so it can't create encrypted rooms.");

        var content = new JsonObject
        {
            ["preset"] = isPublic ? "public_chat" : "private_chat",
            ["visibility"] = "private",
            ["name"] = name,
        };
        if (!string.IsNullOrWhiteSpace(topic))
            content["topic"] = topic;
        if (alias != null)
            content["room_alias_name"] = alias;
        if (invite is { Count: > 0 })
            content["invite"] = new JsonArray([.. invite.Select(userId => (JsonNode)userId.Full)]);
        if (encrypted)
        {
            content["initial_state"] = new JsonArray(new JsonObject
            {
                ["type"] = "m.room.encryption",
                ["state_key"] = "",
                ["content"] = new JsonObject { ["algorithm"] = EncryptionEngine.MegolmAlgorithm },
            });
        }
        var roomId = await PostCreateRoomAsync(content, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Created room {RoomId}.", roomId.Full);
        await WaitForSyncAsync(() => _rooms.TryGetValue(roomId.Full, out var room) && room.IsJoined, cancellationToken).ConfigureAwait(false);
        return _rooms[roomId.Full];
    }

    private async Task<MatrixId> PostCreateRoomAsync(JsonObject content, CancellationToken cancellationToken)
    {
        var created = await MatrixHelper.PostCreateRoomAsync(HttpClientParameters, content, cancellationToken).ConfigureAwait(false);
        if (!RoomId.TryParse(created.RoomId, out var roomId) || roomId == null)
            throw new InvalidOperationException($"The server created a room with an invalid ID: {created.RoomId}");
        return roomId;
    }

    /// <summary>
    /// Joins a room or space and returns it once the sync has delivered it, so it is in <see cref="Rooms"/> by then.
    /// Takes a room ID, an alias, a matrix.to link or a matrix: URI. The servers a link lists help the user's server
    /// find a room it isn't in yet.
    /// </summary>
    /// <exception cref="ArgumentException">The text is neither a room ID, an alias nor a link to a room.</exception>
    public async Task<Room> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken = default)
    {
        if (!RoomLink.TryParse(roomIdAliasOrLink, out var link))
            throw new ArgumentException($"\"{roomIdAliasOrLink}\" is neither a room ID, an alias nor a link to a room.", nameof(roomIdAliasOrLink));
        return await JoinAndWaitAsync(link!.RoomIdOrAlias, link.Via, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<Room> JoinAndWaitAsync(MatrixId roomIdOrAlias, IReadOnlyList<string> via, CancellationToken cancellationToken)
    {
        var joined = await MatrixHelper.PostJoinRoomAsync(HttpClientParameters, roomIdOrAlias, via,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!RoomId.TryParse(joined.RoomId, out var roomId) || roomId == null)
            throw new InvalidOperationException($"The server joined a room with an invalid ID: {joined.RoomId}");
        Logger.LogInformation("Joined room {RoomId}.", roomId.Full);
        await WaitForSyncAsync(() => _rooms.TryGetValue(roomId.Full, out var room) && room.IsJoined, cancellationToken).ConfigureAwait(false);
        return _rooms[roomId.Full];
    }

    private Room? FindDirectRoom(MatrixId userId)
    {
        if (!_directRooms.TryGetValue(userId.Full, out var roomIds))
            return null;
        return roomIds
            .Select(roomId => _rooms.GetValueOrDefault(roomId))
            .OfType<Room>()
            .Where(room => IsListed(room) && !HasLeft(room, userId))
            .OrderByDescending(room => room.LatestMessage?.Timestamp)
            .FirstOrDefault();

        static bool HasLeft(Room room, MatrixId userId)
            => room.Users.TryGetValue(userId.Full, out var member) && member.Membership is Membership.Leave or Membership.Ban;
    }

    /// <summary>Returns once a sync has been handled after which the condition holds, or right away if it holds now.</summary>
    internal async Task WaitForSyncAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _syncWaiters[waiter] = condition;
        try
        {
            // Checked after adding the waiter, so a sync in between isn't missed.
            if (condition())
                return;
            using var linked = HttpClientHelper.Link(HttpClientParameters, cancellationToken);
            await waiter.Task.WaitAsync(linked?.Token ?? HttpClientParameters.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncWaiters.TryRemove(waiter, out _);
        }
    }

    private void CompleteSyncWaiters()
    {
        foreach (var (waiter, condition) in _syncWaiters)
        {
            if (condition())
                waiter.TrySetResult();
        }
    }

    /// <summary>
    /// Adds a room to m.direct as a direct chat with the user, keeping the other entries. The room exists already,
    /// so a failure is only logged. Returns whether it worked.
    /// </summary>
    internal async Task<bool> AddDirectRoomAsync(MatrixId userId, MatrixId roomId, CancellationToken cancellationToken)
    {
        try
        {
            var current = await MatrixHelper.GetAccountDataAsync(HttpClientParameters, CurrentUser.UserId, "m.direct", cancellationToken)
                .ConfigureAwait(false);
            var content = current is { ValueKind: JsonValueKind.Object } existing ? JsonObject.Create(existing)! : new JsonObject();
            if (content[userId.Full] is not JsonArray rooms)
                content[userId.Full] = rooms = [];
            if (!rooms.Any(room => room is JsonValue value && value.TryGetValue<string>(out var id) && id == roomId.Full))
                rooms.Add(roomId.Full);
            await MatrixHelper.PutAccountDataAsync(HttpClientParameters, CurrentUser.UserId, "m.direct", content, cancellationToken)
                .ConfigureAwait(false);
            ImmutableInterlocked.Update(ref _directRooms, directRooms => directRooms.SetItem(userId.Full,
                directRooms.GetValueOrDefault(userId.Full, []).Remove(roomId.Full).Add(roomId.Full)));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Couldn't record {RoomId} as a direct chat in m.direct.", roomId.Full);
            return false;
        }
    }

    private static bool IsSpaceType(JsonElement createContent)
        => createContent.ValueKind == JsonValueKind.Object && createContent.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String && type.GetString() == "m.space";

    // Edits, reactions, threads and replies are handled; other relation types of messages are not.
    private void ReportUnhandledRelation(RelatesTo? relatesTo, RoomEvent? example)
    {
        if (relatesTo?.RelType is { } relType && relType != "m.thread")
            Diagnostics.ReportUnhandled(Logger, UnhandledKind.Relation, relType, example);
    }

    private MatrixDiagnostics Diagnostics => HttpClientParameters.Diagnostics;

    /// <summary>
    /// Whether an exception from reading one event means skipping that event. Everything except cancellation does, so one
    /// bad event from another user or server can't stop the sync.
    /// </summary>
    internal static bool IsEventError(Exception ex) => ex is not OperationCanceledException;

    private T? ParseContent<T>(JsonElement content, bool withExamples = true)
    {
        var parsed = JsonSerializer.Deserialize<T>(content);
        Diagnostics.ReportUnknownFields<T>(Logger, content, withExamples);
        return parsed;
    }
}

