using System.Collections.Concurrent;
using RSMatrix.Models;

namespace RSMatrix.IntegrationTests;

/// <summary>
/// Counts the requests of logging in and resuming, so a change that makes starting heavier shows up. When a change
/// adds or removes a request on purpose, update the expected list.
/// </summary>
public class RequestCountTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LoginAndResume_SendTheExpectedRequests(bool loadRoomPreviews)
    {
        await using var server = new LocalHomeserver();
        var user = await server.RegisterUserAsync("requests");
        var userId = $"@{user}:localhost";
        var store = server.StoreRoot;
        // A room with a message and an encrypted room, so requests made per room would show.
        var setup = await server.LoginAsync(user);
        var room = await LocalHomeserver.RequestAsync(setup, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", name = "Plain" });
        await LocalHomeserver.RequestAsync(setup,
            $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(room.GetProperty("room_id").GetString()!)}/send/m.room.message/{Guid.NewGuid():N}",
            HttpMethod.Put, new { msgtype = "m.text", body = "hello" });
        await LocalHomeserver.RequestAsync(setup, "/_matrix/client/v3/createRoom", HttpMethod.Post, new
        {
            preset = "private_chat",
            name = "Encrypted",
            initial_state = new[] { new { type = "m.room.encryption", state_key = "", content = new { algorithm = "m.megolm.v1.aes-sha2" } } },
        });

        var loginRequests = new RequestLog(userId);
        await using (var client = await MatrixClient.LoginWithHttpClientAsync(userId, LocalHomeserver.Password, server.CancellationToken,
            null, null, store, server.BaseUri, null, null, loginRequests.CreateHttpClient(), (delay, token) => Task.Delay(delay, token)))
        {
            loginRequests.Stop();
        }
        await Assert.That(loginRequests.Summary).IsEqualTo("""
            GET /_matrix/client/v1/auth_metadata
            GET /_matrix/client/v1/media/config
            GET /_matrix/client/v3/capabilities
            GET /_matrix/client/v3/login
            GET /_matrix/client/v3/presence/{user}/status
            GET /_matrix/client/v3/profile/{user}
            GET /_matrix/client/v3/sync
            GET /_matrix/client/versions
            POST /_matrix/client/v3/keys/query
            POST /_matrix/client/v3/login
            POST /_matrix/client/v3/user/{user}/filter
            """);

        var resumeRequests = new RequestLog(userId);
        var session = MatrixClient.GetStoredSession(store, userId)!;
        await using (var client = await MatrixClient.ResumeWithHttpClientAsync(session, server.CancellationToken, null, null, null,
            resumeRequests.CreateHttpClient(), (delay, token) => Task.Delay(delay, token), loadRoomPreviews: loadRoomPreviews))
        {
            resumeRequests.Stop();
            var plain = client.Rooms.Single(r => r.DisplayName == "Plain");
            await Assert.That(plain.LatestMessage?.Body).IsEqualTo(loadRoomPreviews ? "hello" : null);
        }
        await Assert.That(resumeRequests.Summary).IsEqualTo("""
            GET /_matrix/client/v1/auth_metadata
            GET /_matrix/client/v1/media/config
            GET /_matrix/client/v3/account/whoami
            GET /_matrix/client/v3/capabilities
            GET /_matrix/client/v3/presence/{user}/status
            GET /_matrix/client/v3/profile/{user}
            GET /_matrix/client/v3/sync × 2
            GET /_matrix/client/versions
            POST /_matrix/client/v3/keys/query
            POST /_matrix/client/v3/user/{user}/filter
            """);
    }

    /// <summary>Records each request's method and path, with the user ID replaced by {user}, until <see cref="Stop"/>.</summary>
    private sealed class RequestLog(string userId) : DelegatingHandler(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        private readonly ConcurrentQueue<string> _requests = new();
        private volatile bool _isStopped;

        public HttpClient CreateHttpClient() => new(this) { Timeout = TimeSpan.FromSeconds(75) };

        public void Stop() => _isStopped = true;

        /// <summary>One line per method and path, sorted, with the count when it's more than one.</summary>
        public string Summary => string.Join("\n", _requests
            .GroupBy(request => request, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Count() == 1 ? group.Key : $"{group.Key} × {group.Count()}"));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // The client keeps syncing once it's ready. Those syncs wait on the server and carry a timeout; the ones
            // that make the client ready don't.
            var isRunningSync = request.RequestUri!.AbsolutePath == "/_matrix/client/v3/sync" && request.RequestUri.Query.Contains("timeout=");
            if (!_isStopped && !isRunningSync)
                _requests.Enqueue($"{request.Method} {request.RequestUri.AbsolutePath.Replace(Uri.EscapeDataString(userId), "{user}")}");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
