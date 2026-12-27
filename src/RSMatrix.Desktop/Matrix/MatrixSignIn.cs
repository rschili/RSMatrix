using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Storage;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Matrix;

/// <param name="Password">Needed to log in. Resuming a stored session only needs it after the server ended the session.</param>
/// <param name="Homeserver">Only used to log in; a stored session knows its homeserver.</param>
/// <param name="RecoveryKeyFile">
/// For development: the recovery key is read from this file when signing in, and written to it after setting up or
/// resetting encryption, so fresh test runs don't ask for it.
/// </param>
/// <param name="DeviceName">The name other apps show for a new device. Without it, <see cref="DefaultDeviceName"/> is used.</param>
public sealed record MatrixLogin(string UserId, string? Password, Uri? Homeserver, string? RecoveryKeyFile = null,
    string? DeviceName = null);

/// <summary>Inputs for creating a new account on a legacy password homeserver.</summary>
public sealed record MatrixRegistration(string Server, string Username, string Password, string? RegistrationToken,
    bool AcceptTerms, string? DeviceName = null);

internal static class MatrixSignIn
{
    private static readonly OAuthClientInfo DesktopOAuthClient =
        new("RSMatrix", new Uri("https://github.com/rschili/RSMatrix"));

    /// <summary>Signs in or creates an account through the OAuth 2.0 browser flow using a local loopback callback.</summary>
    public static async Task<MatrixClient> ConnectOAuthAsync(string server, bool createAccount, string? loginHint,
        string? deviceName, string? recoveryKeyFile, Action<Uri> openBrowser, LocalData localData,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var recoveryKey = recoveryKeyFile is { } path && File.Exists(path)
            ? (await File.ReadAllTextAsync(path, cancellationToken)).Trim()
            : null;
        var logger = loggerFactory.CreateLogger<MatrixClient>();
        using var callback = new LoopbackCallback(isAccountCreation: createAccount);
        // Keep the caller's synchronization context through openBrowser so UI updates and Launcher run on the UI thread.
        using var login = await MatrixClient.StartBrowserLoginAsync(
            server, callback.RedirectUri, DesktopOAuthClient, createAccount: createAccount, loginHint: loginHint,
            logger: logger, cancellationToken: cancellationToken);
        openBrowser(login.Url);
        var callbackUri = await callback.WaitForCallbackAsync(cancellationToken).ConfigureAwait(false);
        return await login.CompleteAsync(
            callbackUri, storeDirectory: localData.StoreDirectory,
            deviceDisplayName: deviceName ?? DefaultDeviceName.Get(),
            recoveryKey: recoveryKey, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a new account on a legacy password homeserver and opens its session.</summary>
    public static Task<MatrixClient> RegisterAsync(MatrixRegistration registration, LocalData localData,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger<MatrixClient>();
        return MatrixClient.CreateAccountAsync(
            registration.Server,
            registration.Username,
            registration.Password,
            registrationToken: registration.RegistrationToken,
            acceptTerms: registration.AcceptTerms,
            deviceDisplayName: registration.DeviceName ?? DefaultDeviceName.Get(),
            storeDirectory: localData.StoreDirectory,
            logger: logger,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Resumes the account's stored session, or logs in with the password if there is none or the server deleted
    /// the device.
    /// </summary>
    public static async Task<MatrixClient> ConnectAsync(MatrixLogin login, LocalData localData,
        ILoggerFactory loggerFactory, bool loadRoomPreviews, CancellationToken cancellationToken)
    {
        var recoveryKey = login.RecoveryKeyFile is { } recoveryKeyFile && File.Exists(recoveryKeyFile)
            ? (await File.ReadAllTextAsync(recoveryKeyFile, cancellationToken).ConfigureAwait(false)).Trim()
            : null;
        var logger = loggerFactory.CreateLogger<MatrixClient>();
        MatrixClient? client = null;
        if (MatrixClient.GetStoredSession(localData.StoreDirectory, login.UserId) is { } stored)
        {
            try
            {
                client = await MatrixClient.ResumeAsync(stored, loadRoomPreviews, login.Password, logger, recoveryKey,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (SessionEndedException) when (login.Password != null)
            {
                // Logging in below creates a new device.
            }
        }
        client ??= await MatrixClient.LoginAsync(login.UserId,
            login.Password ?? throw new InvalidOperationException("Enter the password to sign in."),
            deviceDisplayName: login.DeviceName ?? DefaultDeviceName.Get(), storeDirectory: localData.StoreDirectory,
            homeserver: login.Homeserver, logger: logger,
            recoveryKey: recoveryKey, cancellationToken: cancellationToken).ConfigureAwait(false);
        return client;
    }
}
