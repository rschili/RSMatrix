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
    /// The logged-in user. The account's last reported presence can differ from what this device requested with
    /// <see cref="SetPresenceAsync"/>, for example while another device is online.
    /// </summary>
    public User CurrentUser { get; }

    /// <summary>True if the server refused to return our own presence at startup and sync hasn't supplied it since.</summary>
    public bool IsOwnPresenceUnavailable => _ownPresenceForbidden && CurrentUser.Presence == null;

    /// <summary>
    /// The user if this client has seen them, otherwise null. Doesn't contact the server. For the name and avatar
    /// in a particular room, use <see cref="Room.Users"/>.
    /// </summary>
    public User? GetKnownUser(MatrixId userId)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        return _users.GetValueOrDefault(userId.Full);
    }

    /// <summary>
    /// Fetches the user's global profile and updates the same user returned by <see cref="GetKnownUser"/>.
    /// Returns null if the server reports no profile. A profile may have no name or picture.
    /// </summary>
    public async Task<User?> GetUserAsync(MatrixId userId, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        ProfileResponse profile;
        try
        {
            profile = await MatrixHelper.GetProfileAsync(HttpClientParameters, userId, cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        var user = GetOrAddUser(userId);
        ApplyProfile(user, profile);
        return user;
    }

    internal IList<SpecVersion> SupportedSpecVersions { get; }
    internal static SpecVersion CurrentSpecVersion { get; } = new(1, 20, null, null);
    private static readonly SpecVersion MinimumServerVersion = new(1, 12, null, null);

    /// <summary>The latest Matrix specification reviewed for RSMatrix. See the feature list for implemented functionality.</summary>
    public static string TargetSpecVersion => CurrentSpecVersion.VersionString;

    /// <summary>The oldest Matrix specification RSMatrix expects from a homeserver. Older servers may still work.</summary>
    public static string MinimumSpecVersion => MinimumServerVersion.VersionString;

    /// <summary>
    /// Whether the server advertises a version at least as new as <see cref="MinimumSpecVersion"/>.
    /// Null if RSMatrix could not recognize any advertised version.
    /// </summary>
    public bool? MeetsMinimumSpecVersion => SupportedSpecVersions.Count == 0
        ? null : SupportedSpecVersions[^1].CompareTo(MinimumServerVersion) >= 0;

    /// <summary>
    /// The Matrix spec versions the server supports, oldest first, like "r0.6.1", "v1.1" … "v1.12". Read once at login and
    /// resume. Entries in a format RSMatrix doesn't know are left out.
    /// </summary>
    public IReadOnlyList<string> ServerSpecVersions => SupportedSpecVersions.Select(v => v.VersionString).ToList();

    /// <summary>The homeserver's address, like https://matrix.example.org.</summary>
    public Uri Homeserver => new(HttpClientParameters.BaseUri);

    /// <summary>
    /// True when the server manages accounts on its own web pages (servers with OAuth 2.0), however this device signed in.
    /// Changing the password or email addresses, deleting other devices and deactivating the account then happen on the
    /// page from <see cref="GetAccountManagementUrl"/>, and <see cref="StartEncryptionResetAsync"/> replaces the
    /// encryption keys.
    /// </summary>
    public bool ManagesAccountInBrowser => _authMetadata != null;

    /// <summary>
    /// The server's account page, opened at <paramref name="action"/> when the server offers it. Null when the server has
    /// no account page.
    /// </summary>
    /// <param name="deviceId">The device, for <see cref="AccountManagementAction.DeviceView"/> and <see cref="AccountManagementAction.DeviceDelete"/>.</param>
    /// <exception cref="ArgumentException">The action is about a device and <paramref name="deviceId"/> is missing.</exception>
    public Uri? GetAccountManagementUrl(AccountManagementAction? action = null, string? deviceId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return OAuthHelper.BuildAccountManagementUrl(_authMetadata, action, deviceId);
    }

    /// <summary>Whether this device signed in through OAuth 2.0, which refreshes and revokes its tokens there.</summary>
    internal bool UsesOAuth => HttpClientParameters.TokenRefresher != null;

    private void ThrowIfManagedInBrowser(string what, string pageHint)
    {
        if (ManagesAccountInBrowser)
            throw new InvalidOperationException($"This server manages accounts on its own web pages, so {what} happens there. {pageHint}");
    }

    internal HttpClientParameters HttpClientParameters { get; private set; }
    internal Capabilities ServerCapabilities { get; private set; }

    /// <summary>What the homeserver lets the current user do, read once at login and resume.</summary>
    public ServerCapabilities Capabilities { get; }

    /// <summary>The ID of our sync filter on the server, set during initialization.</summary>
    internal string? FilterId { get; private set; }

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
    /// in doesn't. Once <see cref="EncryptionState.Operational"/>, this device shares room keys with cross-signed devices.
    /// See <see cref="Message.EncryptionSource"/> for messages decrypted with a key from backup.
    /// When another client sets up or resets the account's encryption, <see cref="Updates"/> reports <see cref="EncryptionChanged"/>.
    /// </summary>
    public EncryptionState EncryptionState => Encryption?.State ?? EncryptionState.NoStore;

    /// <summary>
    /// Health of the account's server-side room key backup. Changes come as <see cref="EncryptionChanged"/>.
    /// </summary>
    public KeyBackupState KeyBackupState => Encryption?.KeyBackupState ?? KeyBackupState.None;

    /// <summary>
    /// Whether the account has a recovery key stored on the server (secret storage default key). False when encryption
    /// has no store, is not set up, or another client created encryption keys without a recovery key.
    /// </summary>
    public bool HasRecoveryKey => Encryption?.HasRecoveryKey ?? false;

    /// <summary>
    /// Creates a new recovery key and stores the account's encryption keys and server key backup key under it, without
    /// replacing the cross-signing identity or losing message history. Works only on an
    /// <see cref="EncryptionState.Operational"/> device that holds the account's signing keys.
    /// </summary>
    /// <remarks>
    /// Use this to finish an account created by another client without a recovery key, or to replace an existing
    /// recovery key without resetting encryption. If the account has no server key backup yet, one is created.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The client has no store directory, this device isn't verified, or it doesn't hold the account's signing keys.
    /// </exception>
    public Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return RequireEncryption().CreateRecoveryKeyAsync(cancellationToken);
    }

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
    public Task<string> SetUpEncryptionAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return RequireEncryption().SetUpEncryptionAsync(cancellationToken);
    }

    /// <summary>
    /// Replaces the account's encryption keys and recovery key with new ones, and verifies this device. For when the
    /// recovery key is lost and no verified device is left. Returns the new recovery key.
    /// </summary>
    /// <remarks>
    /// This device can't read older encrypted messages it doesn't hold the keys for. Other devices of the account are no
    /// longer verified and get <see cref="EncryptionChanged"/>. Other users' clients see that the account's keys changed.
    /// When <see cref="ManagesAccountInBrowser"/> is true, use <see cref="StartEncryptionResetAsync"/> instead.
    /// </remarks>
    /// <exception cref="ArgumentException">The server refused the password.</exception>
    /// <exception cref="InvalidOperationException">The client has no store directory, or the server refused the new keys.</exception>
    public Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (ManagesAccountInBrowser)
            throw new InvalidOperationException("This server confirms new encryption keys in the browser. Use StartEncryptionResetAsync instead.");
        return RequireEncryption().ResetEncryptionAsync(password, cancellationToken);
    }

    /// <summary>
    /// Starts replacing the account's encryption keys and recovery key on a server that confirms this in the browser
    /// (<see cref="ManagesAccountInBrowser"/>). Open <see cref="EncryptionReset.ApprovalUrl"/> in the browser if it is
    /// set, then <see cref="EncryptionReset.CompleteAsync"/> waits for the user's confirmation and returns the new
    /// recovery key. See <see cref="ResetEncryptionAsync"/> for what a reset changes.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The client has no store directory, or the server asks for the password; use <see cref="ResetEncryptionAsync"/> then.
    /// </exception>
    public Task<EncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return RequireEncryption().StartEncryptionResetAsync(cancellationToken);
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
    public Task VerifyWithRecoveryKeyAsync(string recoveryKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recoveryKey);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return RequireEncryption().VerifyWithRecoveryKeyAsync(recoveryKey, cancellationToken);
    }

    /// <summary>
    /// Asks the account's other verified devices to verify this one by comparing emojis, for a device in
    /// <see cref="EncryptionState.DeviceNotVerified"/>. The first device to accept takes part. Returns once the request is
    /// sent; <see cref="EmojiVerification.GetEmojisAsync"/> waits for the other device.
    /// </summary>
    /// <remarks>Only one verification runs at a time. Dispose the returned verification to cancel it.</remarks>
    /// <exception cref="InvalidOperationException">
    /// The client has no store directory, the device is verified already, the account has no keys, another verification
    /// is running, or the account has no other verified device.
    /// </exception>
    public Task<EmojiVerification> RequestDeviceVerificationAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return RequireEncryption().RequestOwnDeviceVerificationAsync(cancellationToken);
    }

    /// <summary>
    /// Requests emoji verification with another user in a direct chat (reusing an active direct chat or creating one
    /// and inviting them). Once both sides confirm that the emojis match, this device signs the other user's master
    /// key with the account's user-signing key and <see cref="User.IsVerified"/> becomes true.
    /// </summary>
    /// <remarks>Only one verification runs at a time. Dispose the returned verification to cancel it.</remarks>
    /// <exception cref="InvalidOperationException">
    /// This device isn't verified or doesn't hold the account's user-signing key, <paramref name="userId"/> is the
    /// current user, the other user hasn't set up encryption, a previously verified identity change still needs
    /// <see cref="User.AcceptEncryptionChangeAsync"/>, or another verification is already running.
    /// </exception>
    public Task<EmojiVerification> VerifyUserAsync(MatrixId userId, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (userId.Equals(CurrentUser.UserId))
            throw new InvalidOperationException("Cannot verify yourself as another user. Use RequestDeviceVerificationAsync for own devices.");
        return RequireEncryption().RequestUserVerificationAsync(userId, cancellationToken);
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
            ? await Encryption.GetVerifiedOwnDeviceIdsAsync(cancellationToken).ConfigureAwait(false)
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
        ThrowIfManagedInBrowser("deleting devices", "Open GetAccountManagementUrl(AccountManagementAction.DeviceDelete, deviceId).");
        if (deviceId == _deviceId)
            throw new InvalidOperationException("This is the client's own device. LogoutAsync signs it out.");
        try
        {
            await UserInteractiveAuth.SendWithPasswordAsync(
                auth => MatrixHelper.DeleteDeviceAsync(HttpClientParameters, deviceId, auth, cancellationToken),
                CurrentUser.UserId.Full, password, "delete a device").ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.IsNotFound)
        {
            Logger.LogInformation("Device {DeviceId} was deleted already.", deviceId);
            return;
        }
        Logger.LogInformation("Deleted device {DeviceId}.", deviceId);
    }

    /// <summary>
    /// Changes the account's password. Servers ask for the current password; servers that want a confirmation in the
    /// browser instead are not supported. See <see cref="Capabilities"/> (<see cref="ServerCapabilities.ChangePassword"/>).
    /// </summary>
    /// <param name="signOutOtherDevices">Signs out all other devices of the account when true. This device stays signed in.</param>
    /// <exception cref="ArgumentException">The server refused the current password.</exception>
    /// <exception cref="InvalidOperationException">The server wants a confirmation other than the password.</exception>
    public async Task ChangePasswordAsync(string currentPassword, string newPassword, bool signOutOtherDevices = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(currentPassword);
        ArgumentException.ThrowIfNullOrEmpty(newPassword);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ThrowIfManagedInBrowser("changing the password", "Open GetAccountManagementUrl(AccountManagementAction.Profile).");
        await UserInteractiveAuth.SendWithPasswordAsync(
            auth => MatrixHelper.ChangePasswordAsync(HttpClientParameters, newPassword, signOutOtherDevices, auth, cancellationToken),
            CurrentUser.UserId.Full, currentPassword, "change the password").ConfigureAwait(false);
        if (_password != null)
            _password = newPassword;
        Logger.LogInformation("Changed the account password (sign out other devices: {SignOutOtherDevices}).", signOutOtherDevices);
    }

    /// <summary>
    /// Lists the contact addresses (email addresses and phone numbers) attached to the current user's account on the homeserver.
    /// </summary>
    public async Task<IReadOnlyList<ContactAddress>> GetContactAddressesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var response = await MatrixHelper.GetThreePidsAsync(HttpClientParameters, cancellationToken).ConfigureAwait(false);
        return response.ThreePids?.Select(ContactAddress.FromResponse).ToList() ?? [];
    }

    /// <summary>
    /// Begins adding an email address to the current user's account on the homeserver by asking the server to send a
    /// verification email. Call <see cref="EmailVerification.CompleteAsync"/> on the returned handle once the user has
    /// confirmed ownership. See <see cref="Capabilities"/> (<see cref="ServerCapabilities.ChangeContactAddresses"/>).
    /// </summary>
    public async Task<EmailVerification> StartAddEmailAsync(string email, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ThrowIfManagedInBrowser("changing email addresses", "Open GetAccountManagementUrl(AccountManagementAction.Profile).");
        var trimmed = email.Trim();
        var clientSecret = EmailVerificationHelper.GenerateClientSecret();
        var response = await MatrixHelper.RequestAddEmailTokenAsync(HttpClientParameters, trimmed, clientSecret, sendAttempt: 1, cancellationToken)
            .ConfigureAwait(false);
        return new EmailVerification(HttpClientParameters, CurrentUser.UserId.Full, trimmed, clientSecret, response.Sid,
            EmailVerificationHelper.ParseSubmitUrl(response.SubmitUrl), sendAttempt: 1);
    }

    /// <summary>
    /// Removes a contact address from the current user's account on the homeserver.
    /// See <see cref="Capabilities"/> (<see cref="ServerCapabilities.ChangeContactAddresses"/>).
    /// </summary>
    public Task RemoveContactAddressAsync(ContactAddress contact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentException.ThrowIfNullOrWhiteSpace(contact.Address);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ThrowIfManagedInBrowser("changing email addresses", "Open GetAccountManagementUrl(AccountManagementAction.Profile).");
        return MatrixHelper.DeleteThreePidAsync(HttpClientParameters, contact.Medium, contact.Address, cancellationToken);
    }

    /// <summary>
    /// Permanently deactivates the current user's account on the homeserver, deletes the stored session and encryption
    /// keys, and disposes the client. <see cref="Updates"/> completes without an error. Servers ask for the current
    /// password; servers that want a confirmation in the browser instead are not supported.
    /// </summary>
    /// <param name="currentPassword">The current account password.</param>
    /// <param name="erase">
    /// Asks the server to erase non-event account data and serve redacted copies of this user's messages to future joiners.
    /// </param>
    /// <exception cref="ArgumentException">The server refused the current password.</exception>
    /// <exception cref="InvalidOperationException">The server wants a confirmation other than the password.</exception>
    public async Task DeactivateAccountAsync(string currentPassword, bool erase = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(currentPassword);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ThrowIfManagedInBrowser("deactivating the account", "Open GetAccountManagementUrl(AccountManagementAction.AccountDeactivate).");
        var logout = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _logout = logout;
        try
        {
            await UserInteractiveAuth.SendWithPasswordAsync(
                auth => MatrixHelper.DeactivateAccountAsync(HttpClientParameters, erase, auth, cancellationToken),
                CurrentUser.UserId.Full, currentPassword, "deactivate the account").ConfigureAwait(false);
        }
        catch
        {
            _logout = null;
            logout.SetResult(false);
            throw;
        }
        logout.SetResult(true);
        Logger.LogInformation("Deactivated account {UserId} (erase: {Erase}).", CurrentUser.UserId.Full, erase);
        await DisposeAsync().ConfigureAwait(false);
        _sessionStore?.Delete();
    }

    /// <summary>
    /// Fetches server administrator contacts and support page from <c>/.well-known/matrix/support</c> on this account's
    /// server domain. Returns null when the domain publishes no support information (404 or empty).
    /// </summary>
    public async Task<ServerSupport?> GetServerSupportAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var hostUri = SessionLogin.TryGetWellKnownHostUri(CurrentUser.UserId.Domain.ToString());
        if (hostUri == null)
            return null;
        var parameters = HttpClientParameters with { BaseUri = hostUri, BearerToken = null };
        WellKnownSupportResponse response;
        try
        {
            response = await MatrixHelper.FetchWellKnownSupportAsync(parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        Uri? supportPage = Uri.TryCreate(response.SupportPage?.Trim(), UriKind.Absolute, out var page) && page.Scheme is "http" or "https"
            ? page
            : null;
        var contacts = new List<ServerContact>();
        if (response.Contacts != null)
        {
            foreach (var item in response.Contacts)
            {
                if (string.IsNullOrWhiteSpace(item.Role))
                    continue;
                MatrixId? matrixId = !string.IsNullOrWhiteSpace(item.MatrixId) && UserId.TryParse(item.MatrixId.Trim(), out var parsed)
                    ? parsed
                    : null;
                var email = string.IsNullOrWhiteSpace(item.EmailAddress) ? null : item.EmailAddress.Trim();
                if (matrixId == null && email == null)
                    continue;
                contacts.Add(new ServerContact(item.Role.Trim(), matrixId, email));
            }
        }
        return supportPage == null && contacts.Count == 0 ? null : new ServerSupport(supportPage, contacts);
    }

    /// <summary>
    /// Finds the homeserver for <paramref name="server"/> (a server name like <c>"matrix.org"</c> or an http(s) URL) and
    /// tells which ways of signing in and creating an account it offers.
    /// </summary>
    public static Task<ServerAuthOptions> GetAuthOptionsAsync(string server, ILogger? logger = null,
        CancellationToken cancellationToken = default)
        => GetAuthOptionsWithHttpClientAsync(server, logger, CreateHttpClient(), cancellationToken);

    /// <summary>Takes ownership of <paramref name="httpClient"/>.</summary>
    internal static async Task<ServerAuthOptions> GetAuthOptionsWithHttpClientAsync(string server, ILogger? logger,
        HttpClient httpClient, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        using (httpClient)
        {
            var http = new HttpClientParameters(httpClient, "", null, logger ?? NullLogger<MatrixClient>.Instance, cancellationToken)
            {
                Diagnostics = MatrixDiagnostics.FromEnvironment,
            };
            return await OAuthHelper.GetAuthOptionsAsync(http, server, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts signing in, or creating an account, in the browser on a server with OAuth 2.0. Open
    /// <see cref="BrowserLogin.Url"/> in the browser and pass the address the browser is sent back to to
    /// <see cref="BrowserLogin.CompleteAsync"/>.
    /// </summary>
    /// <param name="server">A server domain like <c>"matrix.org"</c> or an explicit <c>http(s)://</c> homeserver URL.</param>
    /// <param name="redirectUri">
    /// The URI the authorization server redirects back to after sign-in, such as <c>http://127.0.0.1:54321/callback</c>
    /// for a desktop loopback listener or <c>https://app.example.org/callback</c> for a web client.
    /// </param>
    /// <param name="clientInfo">Client metadata registered dynamically with the authorization server.</param>
    /// <param name="createAccount">Opens the server's page for creating an account instead of signing in.</param>
    /// <param name="loginHint">Optional hint such as <c>"@user:example.org"</c> or <c>"mxid:@user:example.org"</c> to pre-fill the account on the server.</param>
    public static Task<BrowserLogin> StartBrowserLoginAsync(string server, Uri redirectUri, OAuthClientInfo clientInfo,
        bool createAccount = false, string? loginHint = null, ILogger? logger = null, CancellationToken cancellationToken = default)
        => StartBrowserLoginWithHttpClientAsync(server, redirectUri, clientInfo, createAccount, loginHint, logger,
            CreateHttpClient(), (delay, token) => Task.Delay(delay, token), cancellationToken);

    /// <summary>Takes ownership of <paramref name="httpClient"/>.</summary>
    internal static async Task<BrowserLogin> StartBrowserLoginWithHttpClientAsync(string server, Uri redirectUri,
        OAuthClientInfo clientInfo, bool createAccount, string? loginHint, ILogger? logger, HttpClient httpClient,
        Func<TimeSpan, CancellationToken, Task> retryDelayAsync, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        logger ??= NullLogger<MatrixClient>.Instance;
        var lifetime = new CancellationTokenSource();
        try
        {
            var http = new HttpClientParameters(httpClient, "", null, logger, lifetime.Token)
            {
                RetryDelayAsync = retryDelayAsync,
                Diagnostics = MatrixDiagnostics.FromEnvironment,
            };
            using (cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), lifetime))
            {
                return await SessionLogin.StartBrowserLoginAsync(http, lifetime, server, redirectUri, clientInfo,
                    createAccount, loginHint, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException and not ArgumentException)
                logger.LogError(ex, "Starting OAuth browser login failed.");
            httpClient.Dispose();
            lifetime.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Starts an OAuth 2.0 Device Authorization Grant (RFC 8628) for headless clients and bots. Show
    /// <see cref="DeviceLogin.VerificationUri"/> and <see cref="DeviceLogin.UserCode"/> to the user, then await
    /// <see cref="DeviceLogin.CompleteAsync"/> while the SDK polls for approval.
    /// </summary>
    public static Task<DeviceLogin> StartDeviceLoginAsync(string server, OAuthClientInfo clientInfo, ILogger? logger = null,
        CancellationToken cancellationToken = default)
        => StartDeviceLoginWithHttpClientAsync(server, clientInfo, logger, CreateHttpClient(),
            (delay, token) => Task.Delay(delay, token), cancellationToken);

    /// <summary>Takes ownership of <paramref name="httpClient"/>.</summary>
    internal static async Task<DeviceLogin> StartDeviceLoginWithHttpClientAsync(string server, OAuthClientInfo clientInfo,
        ILogger? logger, HttpClient httpClient, Func<TimeSpan, CancellationToken, Task> retryDelayAsync,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        logger ??= NullLogger<MatrixClient>.Instance;
        var lifetime = new CancellationTokenSource();
        try
        {
            var http = new HttpClientParameters(httpClient, "", null, logger, lifetime.Token)
            {
                RetryDelayAsync = retryDelayAsync,
                Diagnostics = MatrixDiagnostics.FromEnvironment,
            };
            using (cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), lifetime))
            {
                return await SessionLogin.StartDeviceLoginAsync(http, lifetime, server, clientInfo, lifetime.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException and not ArgumentException)
                logger.LogError(ex, "Starting OAuth device login failed.");
            httpClient.Dispose();
            lifetime.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Begins an unauthenticated password reset by email on a password-based homeserver. Call
    /// <see cref="PasswordReset.CompleteAsync"/> on the returned handle once the user has confirmed the email, and
    /// dispose the handle when done.
    /// </summary>
    /// <param name="server">
    /// Either a server domain (like "example.org", resolved through <c>/.well-known/matrix/client</c>) or an explicit
    /// http/https homeserver URL (like "https://matrix.example.org").
    /// </param>
    /// <param name="email">The email address attached to the account on that homeserver.</param>
    public static Task<PasswordReset> StartPasswordResetAsync(string server, string email, ILogger? logger = null,
        CancellationToken cancellationToken = default)
        => StartPasswordResetWithHttpClientAsync(server, email, CreateHttpClient(), logger, cancellationToken);

    /// <summary>Takes ownership of <paramref name="httpClient"/>, disposing it on failure or when the returned handle is disposed.</summary>
    internal static async Task<PasswordReset> StartPasswordResetWithHttpClientAsync(string server, string email,
        HttpClient httpClient, ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(server);
            ArgumentException.ThrowIfNullOrWhiteSpace(email);
            var trimmedEmail = email.Trim();
            var parameters = new HttpClientParameters(httpClient, "", null, logger ?? NullLogger<MatrixClient>.Instance, CancellationToken.None)
            {
                Diagnostics = MatrixDiagnostics.FromEnvironment,
            };
            parameters.BaseUri = await SessionLogin.ResolveHomeserverAsync(parameters, server, cancellationToken).ConfigureAwait(false);
            var clientSecret = EmailVerificationHelper.GenerateClientSecret();
            var response = await MatrixHelper.RequestPasswordResetEmailTokenAsync(parameters, trimmedEmail, clientSecret, sendAttempt: 1, cancellationToken)
                .ConfigureAwait(false);
            return new PasswordReset(parameters, trimmedEmail, clientSecret, response.Sid,
                EmailVerificationHelper.ParseSubmitUrl(response.SubmitUrl), sendAttempt: 1);
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }

    private EncryptionEngine RequireEncryption()
        => Encryption ?? throw new InvalidOperationException("Encryption needs a store directory; log in with one.");

    internal void ReportEncryptionChanged(EncryptionState state) => _updates.Writer.TryWrite(new EncryptionChanged(state));

    internal void ReportUserEncryptionChanged(User user) => _updates.Writer.TryWrite(new UserEncryptionChanged(user));

    internal Task AcceptUserEncryptionChangeAsync(User user, CancellationToken cancellationToken)
        => Encryption?.AcceptUserEncryptionChangeAsync(user, cancellationToken) ?? Task.CompletedTask;

    internal void ReportRequest(Request request) => _updates.Writer.TryWrite(request);

    /// <summary>Every room the client has seen, joined or not, spaces included, by room ID.</summary>
    internal ConcurrentDictionary<string, Room> KnownRooms { get; } = new(StringComparer.Ordinal);
    /// <summary>The direct chats m.direct lists, room IDs by the user ID of the other person. See <see cref="Room.IsDirect"/>.</summary>
    private ImmutableDictionary<MatrixId, ImmutableList<string>> _directRooms = ImmutableDictionary<MatrixId, ImmutableList<string>>.Empty;
    internal ImmutableDictionary<MatrixId, ImmutableList<string>> DirectRooms { get => _directRooms; set => _directRooms = value; }
    /// <summary>Completed by the first sync after which their condition holds, see <see cref="WaitForSyncAsync"/>.</summary>
    private readonly ConcurrentDictionary<TaskCompletionSource, Func<bool>> _syncWaiters = new();
    /// <summary>The error that ended the sync, which also ends every wait for a sync.</summary>
    private volatile Exception? _syncFailure;

    private ConcurrentDictionary<string, User> _users = new(StringComparer.Ordinal);

    /// <summary>
    /// The rooms the current user is in, without spaces and without upgraded rooms whose new room the user joined (see
    /// <see cref="Room.IsReplaced"/>). Filled by the first sync before <see cref="LoginAsync"/> and
    /// <see cref="ResumeAsync"/> return; it loads no further data per room. Changes come as <see cref="RoomChanged"/>.
    /// </summary>
    public IReadOnlyList<Room> Rooms => KnownRooms.Values.Where(IsListed).ToList();

    internal static bool IsListed(Room room) => room.IsJoined && !room.IsSpace && !room.IsReplaced;

    /// <summary>
    /// The spaces the current user is in (<see cref="Room.IsSpace"/> is true), in the order the user set in another client,
    /// then by name. Subspaces are listed alongside root spaces; root spaces have an empty <see cref="Room.Spaces"/>.
    /// Filled by the first sync like <see cref="Rooms"/>. Changes come as <see cref="RoomChanged"/>.
    /// </summary>
    public IReadOnlyList<Room> Spaces => SortSpaces(KnownRooms.Values.Where(room => room.IsJoined && room.IsSpace && !room.IsReplaced));

    internal ImmutableDictionary<string, KnockedRoom> KnockedRoomsById { get; set; }
        = ImmutableDictionary<string, KnockedRoom>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>
    /// Rooms the current user knocked on and is waiting to be invited to. Filled by the first sync; changes come as
    /// <see cref="KnockedRoomsChanged"/>.
    /// </summary>
    public IReadOnlyList<KnockedRoom> KnockedRooms => KnockedRoomsById.Values.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// False while handling a sync without a sync position. It fills the rooms' message cache, but its messages and
    /// their decryption failures happened before the login and aren't reported.
    /// </summary>
    internal bool ReportsMessages { get; private set; } = true;
    /// <summary>Completes with null once the first sync was handled, or with the error that ended the sync before.</summary>
    private readonly TaskCompletionSource<Exception?> _firstSyncHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<Update> _updates = Channel.CreateUnbounded<Update>();
    internal ChannelWriter<Update> UpdateWriter => _updates.Writer;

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
    /// stays until changed; with a store, a resumed session starts with it too. Setting the presence the client already
    /// asks for sends no request. The server may still show something else, see <see cref="CurrentUser"/>. Servers don't
    /// mark a syncing client as away on their own; apps that want that call this after some idle time.
    /// </summary>
    public Task SetPresenceAsync(Presence presence, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(presence))
            throw new ArgumentOutOfRangeException(nameof(presence));
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        // Servers allow few presence changes per user, and the sync carries an unchanged presence anyway.
        if (presence == _requestedPresence)
            return Task.CompletedTask;
        _requestedPresence = presence;
        return PutPresenceAsync(cancellationToken);
    }

    /// <summary>Reads the account's presence from the homeserver without changing this device's preference or the sync snapshot.</summary>
    public async Task<Presence> GetOwnPresenceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var response = await MatrixHelper.GetPresenceAsync(HttpClientParameters, CurrentUser.UserId, cancellationToken).ConfigureAwait(false);
        return response.Presence;
    }

    /// <summary>Sets a text others see with the current user's presence, like "lunch". Null clears it.</summary>
    public Task SetStatusMessageAsync(string? statusMessage, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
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
    private static readonly SpecVersion InviteBlockingVersion = new(1, 18, null, null);

    private volatile bool _invitesBlocked;

    /// <summary>
    /// Whether room invites are blocked for the account, from <c>m.invite_permission_config</c>. Changes from other apps
    /// come as <see cref="InvitesBlockedChanged"/>.
    /// </summary>
    public bool InvitesBlocked
    {
        get => _invitesBlocked;
        internal set => _invitesBlocked = value;
    }

    /// <summary>
    /// Blocks or allows room invites for the account, through <c>m.invite_permission_config</c>. When blocked, the server
    /// rejects invites to this user with <c>M_INVITE_BLOCKED</c>. See <see cref="Capabilities"/>
    /// (<see cref="ServerCapabilities.BlockInvites"/>).
    /// </summary>
    public async Task SetInvitesBlockedAsync(bool blocked, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        // Starts from the server's copy, so fields other apps added stay.
        var current = await MatrixHelper.GetAccountDataAsync(HttpClientParameters, CurrentUser.UserId, "m.invite_permission_config", cancellationToken)
            .ConfigureAwait(false);
        var content = current is { ValueKind: JsonValueKind.Object } existing ? JsonObject.Create(existing)! : new JsonObject();
        if (blocked)
            content["default_action"] = "block";
        else
            content.Remove("default_action");
        await MatrixHelper.PutAccountDataAsync(HttpClientParameters, CurrentUser.UserId, "m.invite_permission_config", content, cancellationToken)
            .ConfigureAwait(false);
        _invitesBlocked = blocked;
    }

    /// <summary>From m.push_rules. Replaced as a whole by the sync.</summary>
    internal volatile PushRules PushRules = PushRules.Empty;

    /// <summary>The notification settings for the whole account. Each room has its own in <see cref="Room.NotificationMode"/>.</summary>
    public NotificationSettings NotificationSettings => _notificationSettings ??= new NotificationSettings(this);
    private NotificationSettings? _notificationSettings;

    internal ImmutableHashSet<MatrixId> IgnoredUserIds { get; set; } = [];

    /// <summary>
    /// The users the current user ignores, from m.ignored_user_list. The server sends no more events from them except
    /// room state, and drops their invites; the client hides their messages and reactions it already holds. Changes
    /// from other apps come as <see cref="IgnoredUsersChanged"/>.
    /// </summary>
    public IReadOnlySet<MatrixId> IgnoredUsers => IgnoredUserIds;

    internal bool IsIgnored(MatrixId userId) => IgnoredUserIds.Count > 0 && IgnoredUserIds.Contains(userId);

    internal bool IsIgnored(string userId)
        => IgnoredUserIds.Count > 0 && UserId.TryParse(userId, out var id) && id != null && IgnoredUserIds.Contains(id);

    /// <summary>
    /// Ignores a user in every room. Their messages and reactions disappear from what the client returns right away;
    /// apps load their timelines again to drop what they show.
    /// </summary>
    public Task IgnoreUserAsync(MatrixId userId, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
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
        MatrixId.RequireKind(userId, IdKind.User);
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
        IgnoredUserIds = ToUserIds(users.Select(user => user.Key));
    }

    /// <summary>The user IDs in m.ignored_user_list.</summary>
    /// <summary>Invalid user IDs are skipped.</summary>
    internal static ImmutableHashSet<MatrixId> ToUserIds(IEnumerable<string> userIds)
        => [.. userIds.Select(id => UserId.TryParse(id, out var userId) ? userId : null).OfType<MatrixId>()];

    /// <summary>Reads the current user's name and picture from their profile. Returns whether they changed.</summary>
    internal async Task<bool> FetchOwnProfileAsync()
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
        return ApplyProfile(CurrentUser, response);
    }

    private static bool ApplyProfile(User user, ProfileResponse response)
    {
        var name = string.IsNullOrWhiteSpace(response.DisplayName) ? null : response.DisplayName;
        var avatarUrl = string.IsNullOrWhiteSpace(response.AvatarUrl) ? null : response.AvatarUrl;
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
    private OAuthServerMetadata? _authMetadata;
    internal OptionalUpdates RequestedUpdates { get; private init; } = OptionalUpdates.All;
    // What we ask the server to show for us. The presence goes with every sync, since each sync sets it again; both go
    // with each PUT, since the server drops a status text the PUT leaves out.
    private volatile Presence _requestedPresence = Presence.Online;
    private bool _ownPresenceForbidden;
    private volatile string? _requestedStatusMessage;
    internal string? RequestedStatusMessage { get => _requestedStatusMessage; set => _requestedStatusMessage = value; }
    private readonly SemaphoreSlim _presenceRequests = new(1, 1);
    // Null for clients created for tests, which don't own their lifetime.
    private CancellationTokenSource? _lifetime;
    private Task? _syncTask;
    private int _disposed;
    private string? _deviceId;
    private SessionStore? _sessionStore;
    private string? _resumeSyncToken;
    // The first sync on resume rebuilds room state before we fetch missed messages.
    private string? _currentStateFilter;

    private MatrixClient(HttpClientParameters parameters,
        MatrixId userId,
        IList<SpecVersion> supportedSpecVersions,
        Capabilities capabilities,
        IReadOnlyDictionary<string, bool>? unstableFeatures = null)
    {
        HttpClientParameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        ArgumentNullException.ThrowIfNull(userId);
        if (userId.Kind != IdKind.User)
            throw new ArgumentException("User ID must be of type 'User'.", nameof(userId));
        CurrentUser = GetOrAddUser(userId);
        SupportedSpecVersions = supportedSpecVersions ?? throw new ArgumentNullException(nameof(supportedSpecVersions));
        ServerCapabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        var blockInvites = SupportedSpecVersions.Any(v => v.CompareTo(InviteBlockingVersion) >= 0)
            || (unstableFeatures?.TryGetValue("org.matrix.msc4380.stable", out var supported) == true && supported);
        Capabilities = new ServerCapabilities
        {
            ChangePassword = ServerCapabilities.ChangePassword?.Enabled ?? true,
            SetDisplayName = ServerCapabilities.SetDisplayName?.Enabled ?? true,
            BlockInvites = blockInvites,
            DefaultRoomVersion = ServerCapabilities.RoomVersions?.Default,
            ChangeContactAddresses = ServerCapabilities.ThreePidChanges?.Enabled ?? true,
        };
        parameters.ResponseJson = new JsonSerializerOptions
        {
            Converters =
            {
                new EventListConverter<RoomEvent>(this),
                new EventListConverter<BasicEvent>(this),
                new EventListConverter<StrippedStateEvent>(this),
                new EventListConverter<StrippedChildStateEvent>(this),
                new EventListConverter<SearchResultItem>(this)
            }
        };
        EventReader = new TimelineEventReader(this);
        SyncHandler = new SyncResponseHandler(this);
    }

    internal TimelineEventReader EventReader { get; }
    internal SyncResponseHandler SyncHandler { get; }

    /// <summary>
    /// Creates a MatrixClient for testing purposes without connecting to a server.
    /// </summary>
    internal static MatrixClient CreateForTesting(HttpClientParameters parameters, MatrixId userId, string? deviceId = null,
        Capabilities? capabilities = null, OAuthServerMetadata? authMetadata = null)
    {
        var versions = new List<SpecVersion> { CurrentSpecVersion };
        return new MatrixClient(parameters, userId, versions, capabilities ?? new Capabilities())
        {
            _deviceId = deviceId,
            _authMetadata = authMetadata,
        };
    }

    /// <summary>
    /// Exposes HandleSyncResponseAsync for testing.
    /// </summary>
    internal Task HandleSyncResponseForTestingAsync(SyncResponse response)
        => SyncHandler.HandleAsync(response);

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
        if (session == null)
            return null;
        if (!UserId.TryParse(session.UserId, out var parsedUserId) || parsedUserId == null)
            throw new InvalidDataException($"The stored session contains an invalid user ID: {session.UserId}");
        return new StoredSession(parsedUserId, session.DeviceId, new Uri(session.Homeserver), storeDirectory);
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
    public static Task<MatrixClient> LoginAsync(string userId, string password,
        string? deviceId = null, string? deviceDisplayName = null, string? storeDirectory = null, Uri? homeserver = null,
        ILogger? logger = null, string? recoveryKey = null, OptionalUpdates optionalUpdates = OptionalUpdates.All,
        CancellationToken cancellationToken = default)
        => LoginWithHttpClientAsync(userId, password, cancellationToken, deviceId, deviceDisplayName, storeDirectory, homeserver, logger,
            recoveryKey, CreateHttpClient(), (delay, token) => Task.Delay(delay, token), optionalUpdates);

    /// <summary>Takes ownership of <paramref name="httpClient"/>, also when logging in fails.</summary>
    internal static Task<MatrixClient> LoginWithHttpClientAsync(string userId, string password, CancellationToken cancellationToken,
        string? deviceId, string? deviceDisplayName, string? storeDirectory, Uri? homeserver, ILogger? logger,
        string? recoveryKey, HttpClient httpClient, Func<TimeSpan, CancellationToken, Task> retryDelayAsync,
        OptionalUpdates optionalUpdates = OptionalUpdates.All)
        => StartAsync(httpClient, retryDelayAsync, logger, cancellationToken, (http, lifetime) => SessionLogin.LoginAsync(http, lifetime,
            userId, password, deviceId, deviceDisplayName, storeDirectory, homeserver, recoveryKey, optionalUpdates));

    /// <summary>
    /// Creates an account with a password and starts syncing, like <see cref="LoginAsync"/>.
    /// <see cref="ServerAuthOptions.PasswordAccountCreation"/> from <see cref="GetAuthOptionsAsync"/> tells whether the
    /// server allows this and what it asks for. Servers with OAuth 2.0 create accounts in the browser instead:
    /// <see cref="StartBrowserLoginAsync"/> with <c>createAccount: true</c>.
    /// </summary>
    /// <param name="server">A server domain like <c>"example.org"</c> or an explicit <c>http(s)://</c> homeserver URL.</param>
    /// <param name="username">The desired localpart (without <c>@</c> or server domain), like <c>"alice"</c>.</param>
    /// <param name="password">The password for the new account.</param>
    /// <param name="registrationToken">The token from the server's administrator, when <see cref="PasswordAccountCreationOptions.RequiresToken"/> is true.</param>
    /// <param name="acceptTerms">True once the user accepted the <see cref="PasswordAccountCreationOptions.Policies"/>.</param>
    /// <param name="deviceId">Optional device ID; omit to let the server generate one.</param>
    /// <param name="deviceDisplayName">The name other clients show for this device. Defaults to "RSMatrix".</param>
    /// <param name="storeDirectory">Optional store directory to persist the session and encryption keys.</param>
    /// <exception cref="ArgumentException">The username, password, or registration token is invalid or rejected by the server.</exception>
    /// <exception cref="InvalidOperationException">The server doesn't allow creating accounts, asks for steps RSMatrix doesn't support, or the policies were not accepted.</exception>
    public static Task<MatrixClient> CreateAccountAsync(string server, string username, string password,
        string? registrationToken = null, bool acceptTerms = false,
        string? deviceId = null, string? deviceDisplayName = null, string? storeDirectory = null,
        ILogger? logger = null, OptionalUpdates optionalUpdates = OptionalUpdates.All,
        CancellationToken cancellationToken = default)
        => CreateAccountWithHttpClientAsync(server, username, password, registrationToken, acceptTerms, deviceId, deviceDisplayName,
            storeDirectory, logger, CreateHttpClient(), (delay, token) => Task.Delay(delay, token), optionalUpdates, cancellationToken);

    /// <summary>Takes ownership of <paramref name="httpClient"/>, also when creating the account fails.</summary>
    internal static Task<MatrixClient> CreateAccountWithHttpClientAsync(string server, string username, string password,
        string? registrationToken, bool acceptTerms, string? deviceId, string? deviceDisplayName, string? storeDirectory,
        ILogger? logger, HttpClient httpClient, Func<TimeSpan, CancellationToken, Task> retryDelayAsync,
        OptionalUpdates optionalUpdates = OptionalUpdates.All, CancellationToken cancellationToken = default)
        => StartAsync(httpClient, retryDelayAsync, logger, cancellationToken, (http, lifetime) => SessionLogin.CreateAccountAsync(http, lifetime,
            server, username, password, registrationToken, acceptTerms, deviceId, deviceDisplayName, storeDirectory, optionalUpdates));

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
    public static Task<MatrixClient> ResumeAsync(StoredSession session,
        string? password = null, ILogger? logger = null, string? recoveryKey = null, OptionalUpdates optionalUpdates = OptionalUpdates.All,
        CancellationToken cancellationToken = default)
        => ResumeWithHttpClientAsync(session, cancellationToken, password, logger, recoveryKey, CreateHttpClient(),
            (delay, token) => Task.Delay(delay, token), optionalUpdates);

    /// <summary>Takes ownership of <paramref name="httpClient"/>, also when resuming fails.</summary>
    internal static Task<MatrixClient> ResumeWithHttpClientAsync(StoredSession session, CancellationToken cancellationToken,
        string? password, ILogger? logger, string? recoveryKey, HttpClient httpClient,
        Func<TimeSpan, CancellationToken, Task> retryDelayAsync, OptionalUpdates optionalUpdates = OptionalUpdates.All)
        => StartAsync(httpClient, retryDelayAsync, logger, cancellationToken, (http, lifetime) => SessionLogin.ResumeAsync(http, lifetime,
            session, password, recoveryKey, optionalUpdates));

    private static HttpClient CreateHttpClient()
        => new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            // HttpClientHelper applies HttpClientParameters.RequestTimeout.
            Timeout = Timeout.InfiniteTimeSpan
        };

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

    internal static async Task<MatrixClient> CreateClientAsync(HttpClientParameters http, CancellationTokenSource lifetime,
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

        var serverCapabilities = await MatrixRetry.ExecuteAsync(http, "Fetching capabilities",
            () => MatrixHelper.FetchCapabilitiesAsync(http)).ConfigureAwait(false);
        var maxUploadSize = await FetchMaxUploadSizeAsync(http).ConfigureAwait(false);
        var authMetadata = await FetchAuthMetadataAsync(http).ConfigureAwait(false);
        var client = new MatrixClient(http, userId, parsedVersions, serverCapabilities.Capabilities, versions.UnstableFeatures)
        {
            MaxUploadSize = maxUploadSize,
            _password = password,
            _authMetadata = authMetadata,
            _deviceId = deviceId,
            _sessionStore = sessionStore,
            _resumeSyncToken = syncToken,
            _requestedPresence = ParsePresence(sessionStore?.Session?.Presence),
            _lifetime = lifetime,
            RequestedUpdates = optionalUpdates,
        };
        if (client.MeetsMinimumSpecVersion == false)
            logger.LogWarning("The server advertises Matrix up to {ServerVersion}. RSMatrix expects {MinimumVersion} or later. Some features may not work.",
                parsedVersions[^1].VersionString, MinimumSpecVersion);

        if (encryptionStore != null)
            client.Encryption = await EncryptionEngine.StartAsync(encryptionStore, client, recoveryKey, syncToken).ConfigureAwait(false);
        await MatrixRetry.ExecuteAsync(http, "Initializing Matrix", client.InitAsync).ConfigureAwait(false);
        client._syncTask = client.SyncAsync();
        if (await client._firstSyncHandled.Task.ConfigureAwait(false) is { } failure)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            ExceptionDispatchInfo.Throw(failure);
        }
        return client;
    }

    /// <summary>The server's OAuth 2.0 metadata, or null when the server has no OAuth 2.0.</summary>
    private static async Task<OAuthServerMetadata?> FetchAuthMetadataAsync(HttpClientParameters http)
    {
        try
        {
            return await MatrixRetry.ExecuteAsync(http, "Fetching OAuth server metadata",
                () => OAuthHelper.FetchServerMetadataAsync(http, http.CancellationToken)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or MatrixResponseException or HttpRequestException or System.Text.Json.JsonException)
        {
            http.Logger.LogWarning(ex, "Couldn't read the server's OAuth metadata, so account management stays in the app.");
            return null;
        }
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
        _lifetime?.Dispose();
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
            if (HttpClientParameters.TokenRefresher?.Session is { } oauth)
            {
                if (!await OAuthHelper.RevokeSessionAsync(HttpClientParameters, oauth, HttpClientParameters.BearerToken, cancellationToken)
                    .ConfigureAwait(false))
                    Logger.LogWarning("The server offers no way to revoke the session, so device {DeviceId} stays on the account.", _deviceId);
            }
            else
            {
                await MatrixHelper.LogoutAsync(HttpClientParameters, cancellationToken).ConfigureAwait(false);
            }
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
        catch (MatrixResponseException ex) when (ex.IsNotFound)
        {
            return null;
        }
    }

    // Anything we don't know, like a value from a newer version, counts as online.
    private static Presence ParsePresence(string? presence)
        => Enum.TryParse<Presence>(presence, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : Presence.Online;

    private async Task<string> UploadFilterAsync(Filter filter)
    {
        var response = await MatrixHelper.PostFilterAsync(HttpClientParameters, CurrentUser.UserId, filter).ConfigureAwait(false);
        if (string.IsNullOrEmpty(response.FilterId))
            throw new InvalidOperationException("The server answered the filter upload without a filter ID.");
        return response.FilterId;
    }

    // Fills in our own presence before the first sync, which may not include it on a resumed session.
    internal async Task FetchOwnPresenceAsync()
    {
        if (!RequestedUpdates.HasFlag(OptionalUpdates.Presence))
            return;
        PresenceResponse response;
        try
        {
            response = await MatrixHelper.GetPresenceAsync(HttpClientParameters, CurrentUser.UserId).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            _ownPresenceForbidden = true;
            return;
        }
        catch (MatrixResponseException ex)
        {
            Logger.LogWarning(ex, "Could not fetch our own presence.");
            return;
        }
        if (!Enum.IsDefined(response.Presence))
            return;
        var statusMessage = string.IsNullOrEmpty(response.StatusMessage) ? null : response.StatusMessage;
        CurrentUser.UpdatePresence(response.Presence, statusMessage, response.CurrentlyActive, response.LastActiveAgo);
        _requestedStatusMessage = statusMessage;
    }

    private async Task InitAsync()
    {
        await FetchOwnProfileAsync().ConfigureAwait(false);
        await FetchOwnPresenceAsync().ConfigureAwait(false);
        List<string> ephemeralNotTypes = [];
        if (!RequestedUpdates.HasFlag(OptionalUpdates.Receipts))
            ephemeralNotTypes.Add("m.receipt");
        if (!RequestedUpdates.HasFlag(OptionalUpdates.Typing))
            ephemeralNotTypes.Add("m.typing");
        // Leaves out what the client doesn't use, and the optional updates the app turned off.
        Filter filter = new()
        {
            Presence = RequestedUpdates.HasFlag(OptionalUpdates.Presence) ? null : new() { NotTypes = ["*"] },
            Room = new()
            {
                Ephemeral = ephemeralNotTypes.Count == 0 ? null : new() { NotTypes = ephemeralNotTypes },
                Timeline = new() { UnreadThreadNotifications = true },
                State = new()
                {
                    NotTypes = new() { "m.room.guest_access", "im.vector.modular.widgets" },
                    LazyLoadMembers = true
                },
                AccountData = new()
                {
                    NotTypes = new() { "m.fully_read" }
                }
            }
        };

        var currentStateFilter = JsonSerializer.SerializeToNode(filter, HttpClientHelper.IgnoreNullsJsonOptions)!;
        // Continuwuity omits room state when the timeline limit is zero.
        currentStateFilter["room"]!["timeline"] = new JsonObject { ["limit"] = 1, ["unread_thread_notifications"] = true };
        _currentStateFilter = currentStateFilter.ToJsonString();

        FilterId = await UploadFilterAsync(filter).ConfigureAwait(false);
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
    /// rooms without names, no receipts from before. So a resumed session first syncs without a position to load
    /// the current state of every room. The second sync continues from the stored position and brings the missed
    /// messages, the events sent to this device and the changes in between, which end at the same current state.
    /// </para>
    /// </remarks>
    internal async Task SyncAsync()
    {
        // No timeout at first: with nothing new since the stored position, the server would wait for news before
        // answering, and the client wouldn't be ready until then.
        var request = new SyncParameters
        {
            Since = _resumeSyncToken,
            Filter = FilterId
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
                    response = await MatrixHelper.GetSyncAsync(HttpClientParameters, current,
                        onFirstTransientFailure: ex => SetOnline(false, ex),
                        onMalformedResponse: (ex, excerpt) => ReportIssue(ClientIssueKind.MalformedResponse,
                            "Could not read the sync response.", exception: ex, details: excerpt)).ConfigureAwait(false);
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
                ReportsMessages = current.Since != null;
                await SyncHandler.HandleAsync(response, restoringState: currentStateRequest != null).ConfigureAwait(false);
                ReportsMessages = true;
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
            if (failure != null)
            {
                _syncFailure = failure;
                foreach (var waiter in _syncWaiters.Keys)
                    waiter.TrySetException(failure);
            }
            _firstSyncHandled.TrySetResult(failure ?? new OperationCanceledException(HttpClientParameters.CancellationToken));
            if (!_updates.Writer.TryComplete(failure))
                Logger.LogError("Sync ended, but failed to complete the update channel.");
        }
    }

    private async Task LoginAgainAsync(MatrixResponseException error, SyncParameters request)
    {
        HttpClientParameters.BearerToken = null;
        SessionLogin.ThrowIfSessionEnded(error, _sessionStore);
        if (UsesOAuth)
        {
            _sessionStore?.Delete();
            throw new SessionEndedException("The server ended this OAuth session. Sign in again to create a new device.", error);
        }
        if (_password == null)
            throw new PasswordRequiredException("The server ended the session, so logging in again needs the password. Resume with the password.", error);
        Logger.LogWarning("The server ended the session but allows logging in again (soft logout). Logging in with the same device.");
        await SessionLogin.PasswordLoginAsync(HttpClientParameters, CurrentUser.UserId, _password, _deviceId!, deviceDisplayName: null, retry: true).ConfigureAwait(false);
        _sessionStore?.Save(SessionLogin.CreateSessionData(HttpClientParameters, CurrentUser.UserId, _deviceId!, request.Since,
            _requestedPresence.ToString().ToLowerInvariant()));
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
        var presence = _requestedPresence.ToString().ToLowerInvariant();
        var stored = _sessionStore.Session;
        if (stored != null && stored.SyncToken == syncToken && stored.Presence == presence)
            return;
        // Only these two, so a token the refresher just saved stays.
        _sessionStore.Update(stored => stored with { SyncToken = syncToken, Presence = presence });
    }

    private static List<Room> SortSpaces(IEnumerable<Room> spaces) => spaces
        .OrderBy(space => space.SpaceOrder == null)
        .ThenBy(space => space.SpaceOrder, StringComparer.Ordinal)
        .ThenBy(space => space.DisplayName, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(space => space.RoomId.Full, StringComparer.Ordinal)
        .ToList();

    internal void ReportRoomChange(Room room, RoomChange change) => _updates.Writer.TryWrite(new RoomChanged(room, change));

    /// <summary>About a century. Larger values come from broken or hostile servers and would overflow the date.</summary>
    internal const long MaxLastActiveAgoMs = 100L * 365 * 24 * 60 * 60 * 1000;

    internal void ReportMalformedEvent(string message, string? details, Room? room = null, string? eventId = null, Exception? exception = null)
    {
        Logger.LogWarning("Skipped a malformed Matrix event. {Reason}", message);
        ReportIssue(ClientIssueKind.MalformedEvent, message, room, eventId: eventId, exception: exception, details: details);
    }

    internal void ReportIssue(ClientIssueKind kind, string message, Room? room = null, string? userId = null,
        string? eventId = null, Exception? exception = null, string? details = null)
    {
        MatrixId? parsedUserId = null;
        RoomUser? user = null;
        if (userId != null && UserId.TryParse(userId, out var id) && id != null)
        {
            parsedUserId = id;
            if (room != null)
                user = GetOrAddUser(GetOrAddUser(id), room);
        }
        _updates.Writer.TryWrite(new ClientIssue(kind, message, room, user, parsedUserId, eventId, exception, details));
    }

    internal User GetOrAddUser(MatrixId id)
    {
        return _users.GetOrAdd(id.Full, (_) => new User(id, this));
    }

    internal Room GetOrAddRoom(MatrixId id)
    {
        return KnownRooms.GetOrAdd(id.Full, (_) => new Room(id, this) { HasEncryptionState = Encryption?.WasEncrypted(id) == true });
    }

    internal bool IsRoomEncrypted(MatrixId id)
        => KnownRooms.TryGetValue(id.Full, out var room) && room.IsEncrypted;

    internal RoomUser GetOrAddUser(User user, Room room)
    {
        if (room.UsersMap.TryGetValue(user.UserId, out var roomUser) && roomUser != null)
        {
            return roomUser;
        }

        lock (room)
        {
            if (room.UsersMap.TryGetValue(user.UserId, out roomUser) && roomUser != null)
            {
                return roomUser;
            }
            roomUser = new RoomUser(user, room);
            room.UsersMap = room.UsersMap.Add(user.UserId, roomUser);
            return roomUser;
        }
    }

    /// <summary>
    /// Returns the direct chat with the user, or creates one and invites them. An existing chat is one m.direct lists for
    /// the user, that the current user is in and the other user didn't leave; with several, the one with the newest message.
    /// A new chat is unencrypted, recorded in m.direct, and returned once the sync joined it and marked it as direct, so it
    /// is in <see cref="Rooms"/> by then. Its history is <see cref="HistoryVisibility.Invited"/>.
    /// </summary>
    public async Task<Room> GetOrCreateDirectRoomAsync(MatrixId userId, CancellationToken cancellationToken = default)
    {
        MatrixId.RequireKind(userId, IdKind.User);
        if (FindDirectRoom(userId) is { } existing)
            return existing;
        return await CreateDirectRoomAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Searches messages on the server, in all rooms the user is in or only in <paramref name="rooms"/>. The server can't
    /// search encrypted rooms and returns nothing from them. Some servers are slow at this, so search when the user asks,
    /// not on every keystroke.
    /// </summary>
    /// <param name="searchTerm">Words to look for. How a word matches, as a whole or by its start, is up to the server.</param>
    /// <param name="limit">How many results a page holds at most. Servers may return fewer.</param>
    public Task<MessageSearchPage> SearchMessagesAsync(string searchTerm, IEnumerable<Room>? rooms = null, SearchOrder order = SearchOrder.Newest,
        int limit = 20, CancellationToken cancellationToken = default)
        => MessageSearchPage.SearchAsync(this, searchTerm, rooms, order, limit, cancellationToken);

    /// <summary>
    /// Creates a room and returns it once the sync has delivered it, so it is in <see cref="Rooms"/> by then. Private
    /// rooms start invite-only with history visibility set to <see cref="HistoryVisibility.Invited"/>; public rooms let
    /// anyone join through their address and read all messages. Pass <paramref name="listInDirectory"/> to also publish
    /// the room in the server's public directory.
    /// </summary>
    /// <param name="alias">
    /// The address without # and server, like "rsmatrix" for #rsmatrix:example.org. A taken address throws
    /// <see cref="MatrixResponseException"/> with M_ROOM_IN_USE, and no room is created.
    /// </param>
    /// <param name="joinRule">Who can join the room. Defaults to <see cref="JoinRule.Invite"/>.</param>
    /// <param name="encrypted">Encrypts the room from the start. Encryption can't be turned off later.</param>
    /// <param name="listInDirectory">Whether to publish the room in the server's public room directory.</param>
    /// <param name="allowedRoomIds">
    /// Rooms or spaces whose members may join directly for <see cref="JoinRule.Restricted"/> and
    /// <see cref="JoinRule.KnockRestricted"/>.
    /// </param>
    /// <exception cref="NotSupportedException"><paramref name="encrypted"/> is set and this client has encryption off.</exception>
    public async Task<Room> CreateRoomAsync(string name, string? topic = null, IReadOnlyList<MatrixId>? invite = null,
        string? alias = null, JoinRule joinRule = JoinRule.Invite, bool encrypted = false, bool listInDirectory = false,
        IReadOnlyList<MatrixId>? allowedRoomIds = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        MatrixId.RequireKind(invite, IdKind.User);
        if (alias != null && (alias.Length == 0 || alias.IndexOfAny(['#', ':']) >= 0))
            throw new ArgumentException("Pass the address without # and server, like \"rsmatrix\".", nameof(alias));
        if (encrypted && Encryption == null)
            throw new NotSupportedException("This client has encryption off, so it can't create encrypted rooms.");
        if (encrypted && EncryptionState != EncryptionState.Operational)
            throw new InvalidOperationException("This device isn't verified yet, so it can't create encrypted rooms.");

        var allowed = Room.ValidateJoinRule(joinRule, allowedRoomIds);
        var publicPreset = joinRule == JoinRule.Public;

        var content = new JsonObject
        {
            ["preset"] = publicPreset ? "public_chat" : "private_chat",
            ["visibility"] = listInDirectory ? "public" : "private",
            ["name"] = name,
        };
        if (!string.IsNullOrWhiteSpace(topic))
            content["topic"] = topic;
        if (alias != null)
            content["room_alias_name"] = alias;
        if (invite is { Count: > 0 })
            content["invite"] = new JsonArray([.. invite.Select(userId => (JsonNode)userId.Full)]);
        var initialState = new JsonArray();
        if (!publicPreset)
            initialState.Add(InvitedHistoryState());
        if (joinRule is not (JoinRule.Invite or JoinRule.Public))
        {
            initialState.Add(new JsonObject
            {
                ["type"] = "m.room.join_rules",
                ["state_key"] = "",
                ["content"] = Room.BuildJoinRuleContent(joinRule, allowed),
            });
        }
        if (encrypted)
        {
            initialState.Add(new JsonObject
            {
                ["type"] = "m.room.encryption",
                ["state_key"] = "",
                ["content"] = new JsonObject { ["algorithm"] = EncryptionEngine.MegolmAlgorithm },
            });
        }
        if (initialState.Count > 0)
            content["initial_state"] = initialState;
        var roomId = await PostCreateRoomAsync(content, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Created room {RoomId}.", roomId.Full);
        // The server writes the room's first events one after another, and the sync may come in between. The name
        // follows the initial state.
        await WaitForSyncAsync(() => KnownRooms.TryGetValue(roomId.Full, out var room) && room.IsJoined && room.Name == name,
            cancellationToken).ConfigureAwait(false);
        return KnownRooms[roomId.Full];
    }

    /// <summary>
    /// Creates a new space (<c>m.space</c>) and returns it once the sync has delivered it into <see cref="Spaces"/>.
    /// To make it a subspace, add it to its parent space with <see cref="Room.AddChildAsync"/>.
    /// </summary>
    public async Task<Room> CreateSpaceAsync(string name, string? topic = null, IReadOnlyList<MatrixId>? invite = null,
        string? alias = null, JoinRule joinRule = JoinRule.Invite, bool listInDirectory = false,
        IReadOnlyList<MatrixId>? allowedRoomIds = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        MatrixId.RequireKind(invite, IdKind.User);
        if (alias != null && (alias.Length == 0 || alias.IndexOfAny(['#', ':']) >= 0))
            throw new ArgumentException("Pass the address without # and server, like \"rsmatrix\".", nameof(alias));

        var allowed = Room.ValidateJoinRule(joinRule, allowedRoomIds);
        var publicPreset = joinRule == JoinRule.Public;

        var content = new JsonObject
        {
            ["preset"] = publicPreset ? "public_chat" : "private_chat",
            ["visibility"] = listInDirectory ? "public" : "private",
            ["name"] = name,
            ["creation_content"] = new JsonObject { ["type"] = "m.space" },
            ["power_level_content_override"] = new JsonObject { ["events_default"] = 100 },
        };
        if (!string.IsNullOrWhiteSpace(topic))
            content["topic"] = topic;
        if (alias != null)
            content["room_alias_name"] = alias;
        if (invite is { Count: > 0 })
            content["invite"] = new JsonArray([.. invite.Select(userId => (JsonNode)userId.Full)]);
        if (joinRule is not (JoinRule.Invite or JoinRule.Public))
        {
            content["initial_state"] = new JsonArray(new JsonObject
            {
                ["type"] = "m.room.join_rules",
                ["state_key"] = "",
                ["content"] = Room.BuildJoinRuleContent(joinRule, allowed),
            });
        }
        var roomId = await PostCreateRoomAsync(content, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Created space {RoomId}.", roomId.Full);
        await WaitForSyncAsync(() => KnownRooms.TryGetValue(roomId.Full, out var room) && room.IsJoined && room.IsSpace && room.Name == name,
            cancellationToken).ConfigureAwait(false);
        return KnownRooms[roomId.Full];
    }

    // Element X creates private rooms and direct chats this way too.
    private static JsonObject InvitedHistoryState() => new()
    {
        ["type"] = "m.room.history_visibility",
        ["state_key"] = "",
        ["content"] = new JsonObject { ["history_visibility"] = "invited" },
    };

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

    /// <summary>
    /// Loads a room's preview (name, topic, avatar, member count, join rule, encryption) before joining it. Takes a
    /// room ID, an alias, a matrix.to link or a matrix: URI.
    /// </summary>
    /// <exception cref="ArgumentException">The text is neither a room ID, an alias nor a link to a room.</exception>
    public async Task<RoomPreview> GetRoomPreviewAsync(string roomIdAliasOrLink, CancellationToken cancellationToken = default)
    {
        if (!RoomLink.TryParse(roomIdAliasOrLink, out var link))
            throw new ArgumentException($"\"{roomIdAliasOrLink}\" is neither a room ID, an alias nor a link to a room.", nameof(roomIdAliasOrLink));
        var target = link!.RoomIdOrAlias;
        // Some homeservers resolve the alias but need an explicit route to fetch a remote summary.
        var via = link.Via.Count == 0 && target.Kind == IdKind.RoomAlias ? [target.Domain.ToString()] : link.Via;
        var summary = await MatrixHelper.GetRoomSummaryAsync(HttpClientParameters, target, via, cancellationToken)
            .ConfigureAwait(false);
        return RoomPreview.FromSummary(summary)
            ?? throw new InvalidOperationException($"The server returned a room summary with an invalid room ID: {summary.RoomId}");
    }

    /// <summary>
    /// Knocks on a room to ask for permission to join, and returns once the sync lists it in <see cref="KnockedRooms"/>.
    /// Takes a room ID, an alias, a matrix.to link or a matrix: URI.
    /// </summary>
    /// <exception cref="ArgumentException">The text is neither a room ID, an alias nor a link to a room.</exception>
    public async Task<KnockedRoom> KnockAsync(string roomIdAliasOrLink, string? reason = null, CancellationToken cancellationToken = default)
    {
        if (!RoomLink.TryParse(roomIdAliasOrLink, out var link))
            throw new ArgumentException($"\"{roomIdAliasOrLink}\" is neither a room ID, an alias nor a link to a room.", nameof(roomIdAliasOrLink));
        var knocked = await MatrixHelper.PostKnockRoomAsync(HttpClientParameters, link!.RoomIdOrAlias, link.Via, reason, cancellationToken)
            .ConfigureAwait(false);
        if (!RoomId.TryParse(knocked.RoomId, out var roomId) || roomId == null)
            throw new InvalidOperationException($"The server knocked on a room with an invalid ID: {knocked.RoomId}");
        Logger.LogInformation("Knocked on room {RoomId}.", roomId.Full);
        await WaitForSyncAsync(() => KnockedRoomsById.ContainsKey(roomId.Full) || (KnownRooms.TryGetValue(roomId.Full, out var room) && room.IsJoined),
            cancellationToken).ConfigureAwait(false);
        return KnockedRoomsById.TryGetValue(roomId.Full, out var entry)
            ? entry
            : new KnockedRoom(this, roomId, name: null, topic: null, avatarUrl: null, canonicalAlias: null, isEncrypted: false, isSpace: false);
    }

    /// <summary>
    /// Searches or browses the room directory of this server or <paramref name="server"/>, page by page, to discover
    /// rooms and spaces the user can join. Use <see cref="Rooms"/> and <see cref="Spaces"/> for ones already joined.
    /// </summary>
    /// <param name="searchTerm">Optional text to match against room names, topics and aliases.</param>
    /// <param name="server">Server name whose directory to list, or null for the user's own homeserver.</param>
    public Task<RoomDirectoryPage> BrowseRoomDirectoryAsync(string? searchTerm = null, string? server = null,
        RoomDirectoryKind kind = RoomDirectoryKind.All, int limit = 20, CancellationToken cancellationToken = default)
        => RoomDirectoryPage.LoadAsync(this, searchTerm, server, kind, limit, since: null, cancellationToken);

    /// <summary>
    /// Queries the server for rooms and subspaces listed in a space, including ones the user hasn't joined yet. Works
    /// both for joined spaces and public spaces before joining. For rooms already joined in a space without a server
    /// call, use <see cref="Room.ChildRooms"/> and <see cref="Room.Subspaces"/>.
    /// </summary>
    public Task<SpaceDirectoryPage> BrowseSpaceAsync(MatrixId spaceId, int? maxDepth = null, bool suggestedOnly = false,
        int limit = 20, CancellationToken cancellationToken = default)
        => SpaceDirectoryPage.LoadAsync(this, spaceId, maxDepth, suggestedOnly, limit, cancellationToken);

    internal async Task<Room> JoinAndWaitAsync(MatrixId roomIdOrAlias, IReadOnlyList<string> via, CancellationToken cancellationToken)
    {
        var joined = await MatrixHelper.PostJoinRoomAsync(HttpClientParameters, roomIdOrAlias, via,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!RoomId.TryParse(joined.RoomId, out var roomId) || roomId == null)
            throw new InvalidOperationException($"The server joined a room with an invalid ID: {joined.RoomId}");
        Logger.LogInformation("Joined room {RoomId}.", roomId.Full);
        await WaitForSyncAsync(() => KnownRooms.TryGetValue(roomId.Full, out var room) && room.IsJoined, cancellationToken).ConfigureAwait(false);
        return KnownRooms[roomId.Full];
    }

    internal async Task<Room> GetOrCreateDirectRoomForVerificationAsync(MatrixId userId, CancellationToken cancellationToken)
    {
        if (_directRooms.TryGetValue(userId, out var roomIds))
        {
            var candidates = roomIds
                .Select(roomId => KnownRooms.GetValueOrDefault(roomId))
                .OfType<Room>()
                .Where(room => IsListed(room) && !HasLeft(room, userId))
                .OrderByDescending(room => room.LatestMessage?.Timestamp)
                .ToList();
            foreach (var room in candidates)
            {
                var members = await room.GetMembersAsync(cancellationToken).ConfigureAwait(false);
                if (members.Any(m => m.User.UserId.Equals(userId) && m.Membership is Membership.Join or Membership.Invite))
                    return room;
            }
        }
        return await CreateDirectRoomAsync(userId, cancellationToken).ConfigureAwait(false);

        static bool HasLeft(Room room, MatrixId userId)
            => room.Users.TryGetValue(userId, out var member) && member.Membership is Membership.Leave or Membership.Ban;
    }

    private async Task<Room> CreateDirectRoomAsync(MatrixId userId, CancellationToken cancellationToken)
    {
        var content = new JsonObject
        {
            ["preset"] = "trusted_private_chat",
            ["is_direct"] = true,
            ["invite"] = new JsonArray(userId.Full),
            ["initial_state"] = new JsonArray(InvitedHistoryState()),
        };
        var roomId = await PostCreateRoomAsync(content, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Created direct chat {RoomId} with {UserId}.", roomId.Full, userId.Full);
        var isRecorded = await AddDirectRoomAsync(userId, roomId, cancellationToken).ConfigureAwait(false);
        await WaitForSyncAsync(() => KnownRooms.TryGetValue(roomId.Full, out var room) && room.IsJoined && (room.IsDirect || !isRecorded),
            cancellationToken).ConfigureAwait(false);
        return KnownRooms[roomId.Full];
    }

    private Room? FindDirectRoom(MatrixId userId)
    {
        if (!_directRooms.TryGetValue(userId, out var roomIds))
            return null;
        return roomIds
            .Select(roomId => KnownRooms.GetValueOrDefault(roomId))
            .OfType<Room>()
            .Where(room => IsListed(room) && !HasLeft(room, userId))
            .OrderByDescending(room => room.LatestMessage?.Timestamp)
            .FirstOrDefault();

        static bool HasLeft(Room room, MatrixId userId)
            => room.Users.TryGetValue(userId, out var member) && member.Membership is Membership.Leave or Membership.Ban;
    }

    /// <summary>
    /// Returns once a sync has been handled after which the condition holds, or right away if it holds now. Throws the
    /// error that ended the sync.
    /// </summary>
    internal async Task WaitForSyncAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _syncWaiters[waiter] = condition;
        try
        {
            // Checked after adding the waiter, so a sync or the end of the sync in between isn't missed.
            if (condition())
                return;
            if (_syncFailure is { } failure)
                ExceptionDispatchInfo.Throw(failure);
            using var linked = HttpClientHelper.Link(HttpClientParameters, cancellationToken);
            await waiter.Task.WaitAsync(linked?.Token ?? HttpClientParameters.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncWaiters.TryRemove(waiter, out _);
        }
    }

    internal void CompleteSyncWaiters()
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
            ImmutableInterlocked.Update(ref _directRooms, directRooms => directRooms.SetItem(userId,
                directRooms.GetValueOrDefault(userId, []).Remove(roomId.Full).Add(roomId.Full)));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Couldn't record {RoomId} as a direct chat in m.direct.", roomId.Full);
            return false;
        }
    }

    private MatrixDiagnostics Diagnostics => HttpClientParameters.Diagnostics;

    /// <summary>
    /// Whether an exception from reading one event means skipping that event. Everything except cancellation does, so one
    /// bad event from another user or server can't stop the sync.
    /// </summary>
    internal static bool IsEventError(Exception ex) => ex is not OperationCanceledException;

    internal T? ParseContent<T>(JsonElement content, bool withExamples = true)
    {
        var parsed = JsonSerializer.Deserialize<T>(content);
        Diagnostics.ReportUnknownFields<T>(Logger, content, withExamples);
        return parsed;
    }
}

