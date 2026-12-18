using RSMatrix;
using Microsoft.Extensions.Logging;
using RSMatrix.Models;

// load environment variables or a .env file
DotNetEnv.Env.TraversePath().Load();
var userid = Environment.GetEnvironmentVariable("MATRIX_USER_ID");
// Optional with a store, where the server creates the device ID and the store keeps it.
var device = Environment.GetEnvironmentVariable("MATRIX_DEVICE_ID");
// Needed for legacy password login; omit to use OAuth 2.0 device login on OAuth servers.
// With a store, later runs resume the session without logging in again.
var password = Environment.GetEnvironmentVariable("MATRIX_PASSWORD");
// Optional. Keeps the session and the encryption keys between runs and enables end-to-end encryption.
var store = Environment.GetEnvironmentVariable("MATRIX_STORE");
// Optional. Skips the homeserver lookup through the user ID's domain (or specifies the server for OAuth device login).
var homeserver = Environment.GetEnvironmentVariable("MATRIX_HOMESERVER");
// Needed once per new device if the account already has cross-signing keys.
var recoveryKey = Environment.GetEnvironmentVariable("MATRIX_RECOVERY_KEY");
if (string.IsNullOrWhiteSpace(userid) && string.IsNullOrWhiteSpace(homeserver))
    throw new ArgumentException("Please provide MATRIX_USER_ID (or MATRIX_HOMESERVER for OAuth device login).");

using var loggerFactory = LoggerFactory.Create(logging =>
{
    logging.AddSimpleConsole(options =>
    {
        options.IncludeScopes = true;
        options.SingleLine = true;
        options.TimestampFormat = "hh:mm:ss ";
    });
    logging.SetMinimumLevel(LogLevel.Information);
});

// Using CancellationToken as a shutdown mechanism
var cancellationTokenSource = new CancellationTokenSource();
Console.CancelKeyPress += (sender, e) =>
{ // allows shutting down the app using Ctrl+C
    e.Cancel = true;
    cancellationTokenSource.Cancel();
};

try
{
    var logger = loggerFactory.CreateLogger<MatrixClient>();
    var ct = cancellationTokenSource.Token;
    var storeDir = string.IsNullOrWhiteSpace(store) ? null : store;
    var key = string.IsNullOrWhiteSpace(recoveryKey) ? null : recoveryKey;
    var session = storeDir != null && !string.IsNullOrWhiteSpace(userid)
        ? MatrixClient.GetStoredSession(storeDir, userid)
        : null;

    await using var client = session != null
        ? await MatrixClient.ResumeAsync(session,
            password: string.IsNullOrWhiteSpace(password) ? null : password,
            logger: logger,
            recoveryKey: key,
            cancellationToken: ct)
        : await LoginAsync(logger, storeDir, key, ct);

    await foreach (var update in client.Updates.ReadAllAsync(ct))
    {
        switch (update.Value)
        {
            case NewMessage { Message: var message } when !message.IsOwn:
                await MessageReceivedAsync(message);
                break;
            case ClientIssue issue:
                Console.WriteLine($"{issue.Kind}: {issue.Message}");
                break;
        }
    }
    Console.WriteLine("Sync has ended.");
}
catch (OperationCanceledException)
{
    Console.WriteLine("Shutdown requested...");
}
catch (Exception ex)
{
    Console.WriteLine(ex.Message);
}
Console.WriteLine("Goodbye!");


async Task<MatrixClient> LoginAsync(ILogger<MatrixClient> logger, string? storeDir, string? key, CancellationToken ct)
{
    if (!string.IsNullOrWhiteSpace(password))
    {
        if (string.IsNullOrWhiteSpace(userid))
            throw new ArgumentException("Please provide MATRIX_USER_ID for password login.");
        if (storeDir == null && string.IsNullOrWhiteSpace(device))
            throw new ArgumentException("Please provide MATRIX_DEVICE_ID, or MATRIX_STORE to keep the session between runs.");
        return await MatrixClient.LoginAsync(userid, password,
            deviceId: string.IsNullOrWhiteSpace(device) ? null : device,
            storeDirectory: storeDir,
            homeserver: string.IsNullOrWhiteSpace(homeserver) ? null : new Uri(homeserver),
            logger: logger,
            recoveryKey: key,
            cancellationToken: ct);
    }

    // No password given: use OAuth 2.0 Device Authorization Grant (RFC 8628) when the server supports it.
    var server = !string.IsNullOrWhiteSpace(homeserver)
        ? homeserver
        : userid!.Split(':', 2)[1];
    var auth = await MatrixClient.GetAuthOptionsAsync(server, logger, ct);
    if (!auth.SupportsDeviceLogin)
        throw new InvalidOperationException("This server doesn't support OAuth device login. Provide MATRIX_PASSWORD to log in.");

    var clientInfo = new OAuthClientInfo("RSMatrix Console Bot", new Uri("https://github.com/rschili/RSMatrix"));
    using var deviceLogin = await MatrixClient.StartDeviceLoginAsync(server, clientInfo, logger, ct);
    Console.WriteLine($"Open {deviceLogin.VerificationUri} and enter code: {deviceLogin.UserCode}");
    var client = await deviceLogin.CompleteAsync(storeDirectory: storeDir, deviceDisplayName: "RSMatrix Console Bot",
        recoveryKey: key, cancellationToken: ct);
    if (storeDir != null && string.IsNullOrWhiteSpace(userid))
        Console.WriteLine($"Signed in as {client.CurrentUser.UserId}. Set MATRIX_USER_ID={client.CurrentUser.UserId} to resume this session next time.");
    return client;
}

async Task MessageReceivedAsync(Message message)
{
    Console.WriteLine(message);
    var age = DateTimeOffset.Now - message.Timestamp;
    if (message.Body.Contains("ping") && age.TotalSeconds < 10)
    {
        await message.Room.SetTypingAsync(true);
        await Task.Delay(2000);
        await message.ReplyAsync("pong!");
        await message.Room.SetTypingAsync(false);
    }
}
