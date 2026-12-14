using System.Net;
using RSMatrix.Http;

namespace RSMatrix;

/// <summary>
/// Represents an error response from the Matrix server.
/// </summary>
public class MatrixResponseException : Exception
{
    public string ErrorCode { get; }
    public string ErrorMessage { get; }
    public HttpStatusCode? StatusCode { get; }
    /// <summary>Server-requested minimum wait. Retry-After takes precedence over retry_after_ms.</summary>
    public TimeSpan? RetryAfter { get; }
    public bool SoftLogout { get; }
    /// <summary>The JSON error body, for answers that carry more than the error code, like authentication challenges.</summary>
    internal string? ResponseBody { get; init; }
    public bool IsRateLimited => StatusCode == HttpStatusCode.TooManyRequests || ErrorCode == "M_LIMIT_EXCEEDED";
    public bool IsTransient => IsRateLimited || MatrixRetry.IsTransientStatus(StatusCode);
    internal bool IsNotFound => ErrorCode == "M_NOT_FOUND" || StatusCode == HttpStatusCode.NotFound;

    public MatrixResponseException(string errorCode, string errorMessage)
        : this(errorCode, errorMessage, null, null, false)
    {
    }

    public MatrixResponseException(string errorCode, string errorMessage, HttpStatusCode? statusCode,
        TimeSpan? retryAfter = null, bool softLogout = false)
        : base($"{errorCode}: {errorMessage} (HTTP {(int?)statusCode}, Retry-After: {retryAfter})")
    {
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
        StatusCode = statusCode;
        RetryAfter = retryAfter;
        SoftLogout = softLogout;
    }
}
