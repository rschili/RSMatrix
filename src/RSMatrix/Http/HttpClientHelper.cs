using System.Diagnostics;
using System.Net;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using RSMatrix.Models;

namespace RSMatrix.Http;
internal record HttpClientParameters
{
    private volatile string? _bearerToken;

    public HttpClient HttpClient { get; init; }
    public string BaseUri { get; set; }
    public string? BearerToken
    {
        get => _bearerToken;
        set => _bearerToken = value;
    }
    public ILogger Logger { get; init; }

    public CancellationToken CancellationToken { get; init; }

    /// <summary>Set when the owning client is disposed; new requests throw <see cref="ObjectDisposedException"/>.</summary>
    public bool IsDisposed { get; set; }

    public MatrixDiagnostics Diagnostics { get; init; } = MatrixDiagnostics.Off;
    internal JsonSerializerOptions ResponseJson { get; set; } = JsonSerializerOptions.Default;

    /// <summary>Set for OAuth 2.0 sessions: refreshes an expired access token, and the request is sent once more.</summary>
    internal TokenRefresher? TokenRefresher { get; set; }

    /// <summary>How long a request may take. For uploads, how long no data may flow.</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(100);

    // Per-client test seam: production delays are cancellable, tests need not sleep.
    internal Func<TimeSpan, CancellationToken, Task> RetryDelayAsync { get; init; }
        = (delay, token) => Task.Delay(delay, token);

    // Transaction IDs must be unique per device, also across restarts. A client restarted with the same
    // device within the same second must not reuse an ID, or the server answers with the earlier result.
    private readonly string _txnPrefix = Guid.NewGuid().ToString("N")[..12];
    internal uint _txnId = 0;

    internal string NextTransactionId() => $"{_txnPrefix}-{Interlocked.Increment(ref _txnId)}";

    public HttpClientParameters(HttpClient httpClient, string baseUri, string? bearerToken, ILogger logger, CancellationToken cancellationToken)
    {
        HttpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        BaseUri = baseUri ?? throw new ArgumentNullException(nameof(baseUri));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        CancellationToken = cancellationToken;
        BearerToken = bearerToken;
    }
}


internal static class HttpClientHelper
{
    internal static readonly JsonSerializerOptions IgnoreNullsJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <param name="cancellationToken">Cancels this request in addition to the client's own token.</param>
    /// <param name="isExpectedError">Errors the caller handles itself, logged as information instead of as errors.</param>
    public static async Task<TResponse> SendAsync<TResponse>(HttpClientParameters parameters, string path, HttpMethod? method = null, HttpContent? content = null,
        CancellationToken cancellationToken = default, Func<MatrixResponseException, bool>? isExpectedError = null,
        Action<JsonException, string?>? onMalformedResponse = null)
    {
        using var linked = Link(parameters, cancellationToken);
        cancellationToken = linked?.Token ?? parameters.CancellationToken;
        using var response = await SendRequestAsync(parameters, path, method, content, cancellationToken, isExpectedError: isExpectedError).ConfigureAwait(false);
        return await ReadJsonAsync<TResponse>(parameters, path, response, cancellationToken, onMalformedResponse).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a body that is too large to hold in memory twice, like a file upload. <paramref name="createContent"/>
    /// is called for each attempt, since a rate-limited request starts over.
    /// </summary>
    public static async Task<TResponse> SendStreamingAsync<TResponse>(HttpClientParameters parameters, string path, HttpMethod method,
        Func<HttpContent> createContent, CancellationToken cancellationToken)
    {
        using var linked = Link(parameters, cancellationToken);
        cancellationToken = linked?.Token ?? parameters.CancellationToken;
        using var response = await SendRequestCoreAsync(parameters, path, method, createContent, cancellationToken, streamBody: false).ConfigureAwait(false);
        return await ReadJsonAsync<TResponse>(parameters, path, response, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TResponse> ReadJsonAsync<TResponse>(HttpClientParameters parameters, string path, HttpResponseMessage response,
        CancellationToken cancellationToken, Action<JsonException, string?>? onMalformedResponse = null)
    {
        try
        {
            TResponse? result;
            var diagnostics = parameters.Diagnostics;
            if (diagnostics.Mode == DiagnosticsMode.Off)
            {
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                result = await JsonSerializer.DeserializeAsync<TResponse>(stream, parameters.ResponseJson, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                result = JsonSerializer.Deserialize<TResponse>(body, parameters.ResponseJson);
                if (result != null)
                {
                    diagnostics.LogBody(parameters.Logger, "Response", path, body);
                    using var document = JsonDocument.Parse(body);
                    diagnostics.ReportUnknownFields<TResponse>(parameters.Logger, document.RootElement);
                }
            }
            if (result != null)
                return result;
            if (onMalformedResponse != null)
                throw new JsonException("Expected a response object, received null.");

            parameters.Logger.LogError("Failed to deserialize response from {Url}", path);
            throw new HttpRequestException($"Failed to deserialize response from {path}.");
        }
        catch (JsonException ex) when (onMalformedResponse != null)
        {
            onMalformedResponse(ex, await ReadExcerptAsync(response.Content, ex, cancellationToken).ConfigureAwait(false));
            throw;
        }
    }

    private static async Task<string?> ReadExcerptAsync(HttpContent content, JsonException error, CancellationToken cancellationToken)
    {
        try
        {
            // HttpContent owns the buffered response stream until the response is disposed.
            var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            if (!stream.CanSeek)
                return null;
            // BytePositionInLine is an absolute offset only on the first line.
            const int limit = 1024;
            var offset = error.LineNumber == 0 ? error.BytePositionInLine ?? 0 : 0;
            var start = Math.Clamp(offset - limit / 2, 0, Math.Max(0, stream.Length - limit));
            stream.Position = start;
            var buffer = new byte[limit];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (length == 0)
                return null;
            var text = Encoding.UTF8.GetString(buffer, 0, length);
            return (start > 0 ? "…" : "") + text + (stream.Position < stream.Length ? "…" : "");
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <param name="cancellationToken">Cancels this request in addition to the client's own token.</param>
    public static async Task SendAsync(HttpClientParameters parameters, string path, HttpMethod? method = null, HttpContent? content = null,
        CancellationToken cancellationToken = default)
    {
        using var linked = Link(parameters, cancellationToken);
        cancellationToken = linked?.Token ?? parameters.CancellationToken;
        using var response = await SendRequestAsync(parameters, path, method, content, cancellationToken).ConfigureAwait(false);
        if (parameters.Diagnostics.Mode == DiagnosticsMode.Verbose)
        {
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            parameters.Diagnostics.LogBody(parameters.Logger, "Response", path, body);
        }
    }

    /// <summary>
    /// Sends a GET and returns as soon as the response headers arrived, for bodies that aren't JSON and may be large.
    /// The caller reads the body and disposes the response. Pass a token from <see cref="Link"/>, since it must
    /// stay valid while the body is read.
    /// </summary>
    /// <param name="isExpectedError">Errors the caller handles itself, logged as information instead of as errors.</param>
    public static Task<HttpResponseMessage> GetStreamingAsync(HttpClientParameters parameters, string path, CancellationToken cancellationToken,
        Func<MatrixResponseException, bool>? isExpectedError = null)
        => SendRequestAsync(parameters, path, HttpMethod.Get, null, cancellationToken, streamBody: true, isExpectedError);

    internal static CancellationTokenSource? Link(HttpClientParameters parameters, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(parameters.IsDisposed, typeof(MatrixClient));
        return cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(parameters.CancellationToken, cancellationToken)
            : null;
    }

    private static async Task<HttpResponseMessage> SendRequestAsync(HttpClientParameters parameters, string relativePath, HttpMethod? method, HttpContent? content,
        CancellationToken cancellationToken, bool streamBody = false, Func<MatrixResponseException, bool>? isExpectedError = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        ObjectDisposedException.ThrowIf(parameters.IsDisposed, typeof(MatrixClient));

        // Each retry needs a fresh HttpRequestMessage, but exactly the same payload and
        // URL (including txnId). Never reconstruct a message via PutMessageAsync here.
        using var originalContent = content;
        var body = content == null ? null : await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var contentHeaders = content?.Headers.Select(h => KeyValuePair.Create(h.Key, h.Value.ToArray())).ToArray();
        if (body != null)
            parameters.Diagnostics.LogBody(parameters.Logger, "Request", $"{method ?? HttpMethod.Get} {parameters.BaseUri}{relativePath}", body);
        Func<HttpContent>? createContent = body == null ? null : () =>
        {
            var copy = new ByteArrayContent(body);
            foreach (var header in contentHeaders!)
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return copy;
        };
        return await SendRequestCoreAsync(parameters, relativePath, method, createContent, cancellationToken, streamBody, isExpectedError)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a request without any retries. A timeout throws <see cref="HttpRequestException"/>, like other network
    /// errors, so <see cref="OperationCanceledException"/> always means that <paramref name="cancellationToken"/> fired.
    /// </summary>
    internal static async Task<HttpResponseMessage> SendOnceAsync(HttpClientParameters parameters, HttpRequestMessage request,
        CancellationToken cancellationToken, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(parameters.RequestTimeout);
        if (request.Content is UploadContent upload)
            upload.DataSent = () => timeout.CancelAfter(parameters.RequestTimeout);
        try
        {
            return await parameters.HttpClient.SendAsync(request, completionOption, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The server took too long to answer.", ex);
        }
    }

    private static async Task<HttpResponseMessage> SendRequestCoreAsync(HttpClientParameters parameters, string relativePath, HttpMethod? method,
        Func<HttpContent>? createContent, CancellationToken cancellationToken, bool streamBody,
        Func<MatrixResponseException, bool>? isExpectedError = null)
    {
        ObjectDisposedException.ThrowIf(parameters.IsDisposed, typeof(MatrixClient));
        var fullPath = string.Concat(parameters.BaseUri, relativePath);
        var requestMethod = method ?? HttpMethod.Get;
        var debugPath = $"{requestMethod} {fullPath}";
        var rateLimitCount = 0;
        var refreshedOnce = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sentToken = parameters.BearerToken;
            using var request = new HttpRequestMessage(requestMethod, fullPath);
            if (!streamBody)
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));
            if (!string.IsNullOrWhiteSpace(sentToken))
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", sentToken);
            if (createContent != null)
                request.Content = createContent();

            var startedAt = Stopwatch.GetTimestamp();
            var response = await SendOnceAsync(parameters, request, cancellationToken,
                streamBody ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                // A streamed body is still on its way, so its time ends with the headers.
                parameters.Logger.LogDebug("{Path} -> {Status} in {Milliseconds} ms", debugPath, (int)response.StatusCode,
                    (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
                return response; // caller owns/disposes successful responses, including empty ones
            }

            MatrixResponseException error;
            using (response)
                error = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);

            if (error.IsRateLimited)
            {
                var delay = MatrixRetry.GetDelay(rateLimitCount, error.RetryAfter);
                rateLimitCount = Math.Min(rateLimitCount + 1, 6);
                parameters.Logger.LogWarning(
                    "{Path} was rate limited (HTTP {Status}, {ErrorCode}). Server retry delay: {RetryAfter}; retrying in {Delay}s.",
                    debugPath, (int?)error.StatusCode, error.ErrorCode, error.RetryAfter, delay.TotalSeconds);
                await MatrixRetry.DelayAsync(parameters, delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!refreshedOnce && error.StatusCode == HttpStatusCode.Unauthorized && error.ErrorCode == "M_UNKNOWN_TOKEN"
                && !string.IsNullOrEmpty(sentToken) && parameters.TokenRefresher is { } refresher)
            {
                refreshedOnce = true;
                if (await refresher.TryRefreshAsync(parameters, sentToken, cancellationToken).ConfigureAwait(false))
                    continue;
            }

            // Callers often expect "not found", for example for account data that isn't set.
            var isExpected = error.IsNotFound || isExpectedError?.Invoke(error) == true;
            parameters.Logger.Log(isExpected ? LogLevel.Information : LogLevel.Error,
                "{Path} failed (HTTP {Status}): {ErrorCode}, {ErrorMessage}",
                debugPath, (int?)error.StatusCode, error.ErrorCode, error.ErrorMessage);
            throw error;
        }
    }

    private static async Task<MatrixResponseException> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        MatrixErrorResponse? error = null;
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                error = JsonSerializer.Deserialize<MatrixErrorResponse>(text);
            }
            catch (JsonException)
            {
                // Proxies can return HTML or empty/non-Matrix errors. Preserve status
                // and Retry-After regardless; don't replace a 429/503 with a JSON error.
            }
        }

        var retryAfterHeader = response.Headers.RetryAfter;
        var retryAfter = retryAfterHeader?.Delta;
        if (retryAfter == null && retryAfterHeader?.Date is { } date)
            retryAfter = date - DateTimeOffset.UtcNow;
        if (retryAfter == null && error?.RetryAfterMs is >= 0)
        {
            var milliseconds = Math.Min(error.RetryAfterMs.Value, (long)TimeSpan.MaxValue.TotalMilliseconds);
            retryAfter = TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond);
        }
        if (retryAfter < TimeSpan.Zero)
            retryAfter = TimeSpan.Zero;

        if (error?.ErrorCode == "M_USER_LOCKED")
            return new AccountLockedException(error.ErrorMessage ?? "", response.StatusCode) { ResponseBody = text };
        return new MatrixResponseException(
            error?.ErrorCode ?? (response.StatusCode == HttpStatusCode.TooManyRequests ? "M_LIMIT_EXCEEDED" : "M_UNKNOWN"),
            error?.ErrorMessage ?? response.ReasonPhrase ?? "Matrix request failed.",
            response.StatusCode, retryAfter, error?.SoftLogout ?? false)
        {
            ResponseBody = text
        };
    }
}

internal static class HttpParameterHelper
{
    public static string AppendParameters(string path, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        ArgumentNullException.ThrowIfNull(path, nameof(path));
        if (parameters == null)
            return path;

        // Keys and values must be percent-encoded, otherwise parameters containing characters
        // that are reserved in query strings (e.g. '&', '=', '#', '+', ' ') break the request.
        // Uri.EscapeDataString is used instead of HttpUtility.UrlEncode because the latter
        // encodes spaces as '+', which is only correct for form data, not for query strings.
        var formattedParameters = string.Join("&", parameters.Select(kvp => $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));
        if (string.IsNullOrWhiteSpace(formattedParameters))
            return path;

        return $"{path}?{formattedParameters}";
    }
}

