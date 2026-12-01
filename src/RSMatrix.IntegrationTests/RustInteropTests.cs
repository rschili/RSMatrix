using System.Diagnostics;
using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

/// <summary>
/// Talks to an independent implementation: a matrix-rust-sdk client (the SDK behind Element X).
/// The peer only trusts cross-signed devices, so this also checks that our device is cross-signed.
/// Opt-in: set RSMATRIX_RUST_PEER to the built rust-peer binary.
/// </summary>
public class RustInteropTests
{
    [Test]
    [Arguments("bob-first")]
    [Arguments("rust-first")]
    public async Task EncryptedConversation_WithMatrixRustSdk(string mode)
    {
        var peer = Environment.GetEnvironmentVariable("RSMATRIX_RUST_PEER");
        TUnit.Core.Skip.When(string.IsNullOrEmpty(peer), "Set RSMATRIX_RUST_PEER to run the matrix-rust-sdk interop test.");

        await using var server = new LocalHomeserver();
        // New users: the peer creates its own cross-signing identity, which only works for a user without one.
        var bobUser = await server.RegisterUserAsync("bob");
        var peerUser = await server.RegisterUserAsync("rust");
        var storeRoot = Path.Combine(Path.GetTempPath(), $"rsmatrix-interop-{Guid.NewGuid():N}");
        try
        {
            var alice = await server.LoginAsync("alice");
            var bob = await server.LoginClientAsync(bobUser, Path.Combine(storeRoot, "bob"));

            var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post, new
            {
                preset = "private_chat",
                invite = new[] { $"@{bobUser}:localhost", $"@{peerUser}:localhost" },
                initial_state = new[]
                {
                    new { type = "m.room.encryption", state_key = "", content = new { algorithm = "m.megolm.v1.aes-sha2" } }
                }
            });
            var roomId = created.GetProperty("room_id").GetString()!;
            var roomPath = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId)}";
            await AcceptInviteAsync(bob, roomId, server.CancellationToken);

            var marker = Guid.NewGuid().ToString("N");
            bool fromPeer(Message m) => m.Room.RoomId.Full == roomId && m.Sender.User.UserId.Full == $"@{peerUser}:localhost";
            using var process = Process.Start(new ProcessStartInfo(peer!,
                [server.BaseUri.AbsoluteUri.TrimEnd('/'), peerUser, LocalHomeserver.Password, roomId, marker, mode])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                await WaitForJoinedMembersAsync(alice, roomPath, 3, server.CancellationToken);

                if (mode == "bob-first")
                {
                    // A plaintext ping hands bob the Room with its synced encryption state.
                    var ping = await LocalHomeserver.RequestAsync(alice, $"{roomPath}/send/m.room.message/{Guid.NewGuid():N}",
                        HttpMethod.Put, new { msgtype = "m.text", body = "ping" });
                    var room = (await ReceiveAsync(bob, m => m.Id == ping.GetProperty("event_id").GetString(), server.CancellationToken)).Room;
                    await room.SendMessageAsync($"bob says {marker}");
                    var echo = await ReceiveAsync(bob, fromPeer, server.CancellationToken);
                    await Assert.That(echo.Body).IsEqualTo($"rust echo: bob says {marker}");
                    await echo.ReplyAsync($"bob ack {marker}", quote: false);
                }
                else
                {
                    var hello = await ReceiveAsync(bob, fromPeer, server.CancellationToken);
                    await Assert.That(hello.Body).IsEqualTo($"rust says {marker}");
                    await hello.ReplyAsync($"bob ack {marker}", quote: false);
                }

                using var exitTimeout = CancellationTokenSource.CreateLinkedTokenSource(server.CancellationToken);
                exitTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                await process.WaitForExitAsync(exitTimeout.Token);
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
                Console.WriteLine(await output);
                Console.Error.WriteLine(await errors);
            }
            await Assert.That(process.ExitCode).IsEqualTo(0);
        }
        finally
        {
            if (Directory.Exists(storeRoot))
                Directory.Delete(storeRoot, true);
        }
    }

    /// <summary>
    /// The peer plays the verified device, the way Element X answers a new login: it accepts, starts the emoji
    /// verification itself, confirms, and hands over the account's private keys.
    /// </summary>
    [Test]
    public async Task DeviceVerification_WithMatrixRustSdk()
    {
        var peerPath = Environment.GetEnvironmentVariable("RSMATRIX_RUST_PEER");
        TUnit.Core.Skip.When(string.IsNullOrEmpty(peerPath), "Set RSMATRIX_RUST_PEER to run the matrix-rust-sdk interop test.");

        await using var server = new LocalHomeserver();
        // A new user: the peer creates the account's identity and holds its private keys.
        var user = await server.RegisterUserAsync("verify");
        var storeRoot = Path.Combine(Path.GetTempPath(), $"rsmatrix-interop-{Guid.NewGuid():N}");
        await using var peer = new PeerProcess(peerPath!, ["verify", server.BaseUri.AbsoluteUri.TrimEnd('/'), user, LocalHomeserver.Password]);
        try
        {
            await peer.WaitForLineAsync("cross-signed device", server.CancellationToken);
            var client = await server.LoginClientAsync(user, Path.Combine(storeRoot, "rsmatrix"), crossSign: false);
            await Assert.That(client.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
            // matrix-rust-sdk ignores requests from devices it hasn't queried yet. A person takes a few seconds
            // before asking; give the peer that time to see our new device.
            await Task.Delay(TimeSpan.FromSeconds(3), server.CancellationToken);

            await using var verification = await client.RequestDeviceVerificationAsync(server.CancellationToken);
            var emojis = await verification.GetEmojisAsync(server.CancellationToken);
            var peerEmojis = await peer.WaitForLineAsync("emojis: ", server.CancellationToken);
            await Assert.That(peerEmojis).IsEqualTo("emojis: " + string.Join(", ", emojis.Select(e => e.Name)));

            await verification.ConfirmAsync(server.CancellationToken);
            await Assert.That(client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        }
        finally
        {
            if (Directory.Exists(storeRoot))
                Directory.Delete(storeRoot, true);
        }
    }

    /// <summary>
    /// The other direction: the peer is a new login asking our verified device, as Element X does after signing in. We
    /// accept, compare emojis, sign the new login and hand over the account's private keys.
    /// </summary>
    [Test]
    public async Task ApprovingANewLogin_WithMatrixRustSdk()
    {
        var peerPath = Environment.GetEnvironmentVariable("RSMATRIX_RUST_PEER");
        TUnit.Core.Skip.When(string.IsNullOrEmpty(peerPath), "Set RSMATRIX_RUST_PEER to run the matrix-rust-sdk interop test.");

        await using var server = new LocalHomeserver();
        var user = await server.RegisterUserAsync("approve");
        var storeRoot = Path.Combine(Path.GetTempPath(), $"rsmatrix-interop-{Guid.NewGuid():N}");
        try
        {
            // Sets up the account's keys and keeps them.
            var client = await server.LoginClientAsync(user, Path.Combine(storeRoot, "rsmatrix"));
            await Assert.That(client.EncryptionState).IsEqualTo(EncryptionState.Operational);
            await using var peer = new PeerProcess(peerPath!, ["request", server.BaseUri.AbsoluteUri.TrimEnd('/'), user, LocalHomeserver.Password]);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(server.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var request = (DeviceVerificationRequest)(await ReceiveUpdateAsync<Request>(client,
                r => r.Value is DeviceVerificationRequest, timeout.Token)).Value!;
            var peerDevice = (await peer.WaitForLineAsync("requested verification for device ", server.CancellationToken))
                ["requested verification for device ".Length..];
            await Assert.That(request.DeviceId).IsEqualTo(peerDevice);
            await Assert.That(request.DeviceName).IsEqualTo("rust interop peer");

            await using var verification = await request.AcceptAsync(server.CancellationToken);
            var emojis = await verification.GetEmojisAsync(server.CancellationToken);
            var peerEmojis = await peer.WaitForLineAsync("emojis: ", server.CancellationToken);
            await Assert.That(peerEmojis).IsEqualTo("emojis: " + string.Join(", ", emojis.Select(e => e.Name)));

            await verification.ConfirmAsync(server.CancellationToken);
            await peer.WaitForLineAsync("VERIFIED", server.CancellationToken);
            await peer.WaitForLineAsync("KEYS RECEIVED", server.CancellationToken);
            var observer = await server.LoginAsync(await server.RegisterUserAsync("observer"));
            await Assert.That(await CrossSigningTests.IsCrossSignedAsync(observer, $"@{user}:localhost", peerDevice)).IsTrue();
        }
        finally
        {
            if (Directory.Exists(storeRoot))
                Directory.Delete(storeRoot, true);
        }
    }

    /// <summary>The rust peer as a child process whose output lines the test waits for. Disposing kills it.</summary>
    private sealed class PeerProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly System.Collections.Concurrent.BlockingCollection<string> _output = new();
        private readonly Task<string> _errors;
        private readonly Task _reader;

        public PeerProcess(string path, string[] arguments)
        {
            _process = Process.Start(new ProcessStartInfo(path, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            _errors = _process.StandardError.ReadToEndAsync();
            _reader = Task.Run(async () =>
            {
                while (await _process.StandardOutput.ReadLineAsync() is { } line)
                {
                    Console.WriteLine($"peer: {line}");
                    _output.Add(line);
                }
                _output.CompleteAdding();
            });
        }

        public Task<string> WaitForLineAsync(string prefix, CancellationToken cancellationToken) => Task.Run(() =>
        {
            foreach (var line in _output.GetConsumingEnumerable(cancellationToken))
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                    return line;
            throw new InvalidOperationException($"The peer ended without printing \"{prefix}\".");
        }, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
                _process.Kill();
            await _reader;
            Console.Error.WriteLine(await _errors);
            _process.Dispose();
        }
    }

    private static async Task WaitForJoinedMembersAsync(RSMatrix.Http.HttpClientParameters user, string roomPath, int count,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var members = await LocalHomeserver.RequestAsync(user, $"{roomPath}/joined_members", HttpMethod.Get);
            if (members.GetProperty("joined").EnumerateObject().Count() >= count)
                return;
            await Task.Delay(200, cancellationToken);
        }
    }

}
