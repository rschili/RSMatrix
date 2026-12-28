using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class HttpRetryTests
{
    [Test]
    [Arguments("120", 30_000, 120)]
    [Arguments(null, 90_000, 90)]
    [Arguments("invalid", 90_000, 90)]
    public async Task RateLimit_WaitsAndReplaysTheSameRequest(string? header, long retryAfterMs, int expectedSeconds)
    {
        var requests = new List<(string Url, string Body, string? Token)>();
        var delays = new List<TimeSpan>();
        using var handler = new Handler(async (request, token) =>
        {
            requests.Add((request.RequestUri!.AbsoluteUri,
                await request.Content!.ReadAsStringAsync(token), request.Headers.Authorization?.Parameter));
            if (requests.Count != 1)
                return Json(HttpStatusCode.OK, "{}");
            var limited = Json(HttpStatusCode.TooManyRequests,
                $$"""{"errcode":"M_LIMIT_EXCEEDED","retry_after_ms":{{retryAfterMs}}}""");
            if (header != null)
                limited.Headers.TryAddWithoutValidation("Retry-After", header);
            return limited;
        });
        var parameters = Parameters(handler) with
        {
            RetryDelayAsync = (delay, _) => { delays.Add(delay); return Task.CompletedTask; }
        };

        await HttpClientHelper.SendAsync(parameters, "/_matrix/client/v3/rooms/room/send/m.room.message/txn-123",
            HttpMethod.Put, new StringContent("{\"body\":\"hello\"}", Encoding.UTF8, "application/json"));

        await Assert.That(requests.Count).IsEqualTo(2);
        await Assert.That(requests[0]).IsEqualTo(requests[1]);
        await Assert.That(requests[0].Token).IsEqualTo("test-token");
        await Assert.That(delays.Count).IsEqualTo(1);
        await Assert.That(delays[0]).IsEqualTo(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Test]
    public async Task NonJsonError_PreservesStatusAndHttpDateRetryAfter()
    {
        var date = DateTimeOffset.UtcNow.AddMinutes(2);
        using var handler = new Handler((_, _) =>
        {
            var response = Json(HttpStatusCode.ServiceUnavailable, "<html>Unavailable</html>");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(date);
            return Task.FromResult(response);
        });
        var before = DateTimeOffset.UtcNow;
        var error = await Assert.ThrowsAsync<MatrixResponseException>(() =>
            HttpClientHelper.SendAsync(Parameters(handler), "/test"));
        var after = DateTimeOffset.UtcNow;

        await Assert.That(error!.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(error.IsTransient).IsTrue();
        // HTTP-date precision is one second.
        await Assert.That(error.RetryAfter >= date - after - TimeSpan.FromSeconds(1)
            && error.RetryAfter <= date - before + TimeSpan.FromSeconds(1)).IsTrue();
    }

    [Test]
    public async Task CancellationDuringRateLimitWait_PreventsAnotherRequest()
    {
        using var lifetime = new CancellationTokenSource();
        var requests = 0;
        using var handler = new Handler((_, _) =>
        {
            requests++;
            // A proxy's non-JSON 429 must still be recognized as rate limiting.
            return Task.FromResult(Json(HttpStatusCode.TooManyRequests, "Too many requests"));
        });
        var parameters = Parameters(handler) with
        {
            CancellationToken = lifetime.Token,
            RetryDelayAsync = (_, _) => { lifetime.Cancel(); return Task.CompletedTask; }
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            HttpClientHelper.SendAsync(parameters, "/test"));
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    public async Task CallersCancellation_EndsTheRateLimitWait()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Json(HttpStatusCode.TooManyRequests,
            """{"errcode":"M_LIMIT_EXCEEDED","retry_after_ms":600000}""")));
        using var caller = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parameters = Parameters(handler) with
        {
            RetryDelayAsync = (delay, token) => { waiting.TrySetResult(); return Task.Delay(delay, token); }
        };

        var sending = HttpClientHelper.SendAsync(parameters, "/test", cancellationToken: caller.Token);
        await waiting.Task;
        caller.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public async Task AuthErrorWithoutOptionalMessage_IsTerminal()
    {
        var requests = 0;
        using var handler = new Handler((_, _) =>
        {
            requests++;
            return Task.FromResult(Json(HttpStatusCode.Unauthorized,
                """{"errcode":"M_UNKNOWN_TOKEN","soft_logout":true}"""));
        });
        var error = await Assert.ThrowsAsync<MatrixResponseException>(() =>
            HttpClientHelper.SendAsync(Parameters(handler), "/test"));

        await Assert.That(error!.ErrorCode).IsEqualTo("M_UNKNOWN_TOKEN");
        await Assert.That(error.SoftLogout).IsTrue();
        await Assert.That(error.IsTransient).IsFalse();
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    public async Task CancellationDuringMalformedSyncBackoff_PreventsAnotherRequest()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("null"));
        var parameters = context.Client.HttpClientParameters with
        {
            RetryDelayAsync = (_, _) => { context.Lifetime.Cancel(); return Task.CompletedTask; }
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() => MatrixHelper.GetSyncAsync(parameters, new SyncParameters(),
            _ => { }, (_, _) => { }));
        await Assert.That(context.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task MalformedJsonOutsideSync_IsNotRetried()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(context.Requests.Count == 1 ? "<html>" : """{"versions":[]}"""));
        var parameters = context.Client.HttpClientParameters;

        await Assert.ThrowsAsync<JsonException>(() => MatrixRetry.ExecuteAsync(parameters, "Fetching spec versions",
            () => MatrixHelper.FetchSupportedSpecVersionsAsync(parameters)));
        await Assert.That(context.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task BackoffDoesNotTruncateServerMinimum()
    {
        var delay = MatrixRetry.GetDelay(int.MaxValue);
        await Assert.That(delay >= TimeSpan.FromMinutes(5) && delay < TimeSpan.FromSeconds(301)).IsTrue();
        await Assert.That(MatrixRetry.GetDelay(0, TimeSpan.FromHours(1))).IsEqualTo(TimeSpan.FromHours(1));
    }

    [Test]
    public async Task Timeout_IsATransientNetworkError()
    {
        using var handler = new Handler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Unreachable");
        });
        var parameters = Parameters(handler) with { RequestTimeout = TimeSpan.FromMilliseconds(50) };

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => HttpClientHelper.SendAsync(parameters, "/test"));

        await Assert.That(MatrixRetry.IsTransient(error!, CancellationToken.None)).IsTrue();
    }

    [Test]
    [NotInParallel] // Other tests can delay the simulated reads past the idle timeout.
    public async Task Upload_MayTakeLongerThanTheTimeout_WhileDataFlows()
    {
        using var handler = new Handler(async (request, token) =>
        {
            await request.Content!.CopyToAsync(Stream.Null, token);
            return Json(HttpStatusCode.OK, """{"content_uri":"mxc://example.org/file"}""");
        });
        var parameters = Parameters(handler) with { RequestTimeout = TimeSpan.FromSeconds(1) };

        var response = await UploadAsync(parameters, new SlowStream(length: 6, TimeSpan.FromMilliseconds(250)));

        await Assert.That(response.ContentUri).IsEqualTo("mxc://example.org/file");
    }

    [Test]
    public async Task Upload_FailsWhenNoDataFlows()
    {
        using var handler = new Handler(async (request, token) =>
        {
            await request.Content!.CopyToAsync(Stream.Null, token);
            return Json(HttpStatusCode.OK, "{}");
        });
        var parameters = Parameters(handler) with { RequestTimeout = TimeSpan.FromMilliseconds(50) };

        await Assert.ThrowsAsync<HttpRequestException>(() => UploadAsync(parameters, new SlowStream(length: 1, Timeout.InfiniteTimeSpan)));
    }

    private static Task<UploadResponse> UploadAsync(HttpClientParameters parameters, SlowStream file)
        => HttpClientHelper.SendStreamingAsync<UploadResponse>(parameters, "/_matrix/media/v3/upload", HttpMethod.Post,
            () => new UploadContent(file, file.Length, "application/octet-stream", encryption: null), CancellationToken.None);

    /// <summary>Returns one byte per read, each after a delay.</summary>
    private sealed class SlowStream(int length, TimeSpan delay) : MemoryStream(new byte[length])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            return await base.ReadAsync(buffer[..1], cancellationToken);
        }
    }

    private static HttpClientParameters Parameters(HttpMessageHandler handler)
        => new(new HttpClient(handler, disposeHandler: false), "https://example.org", "test-token", NullLogger.Instance, CancellationToken.None);

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
