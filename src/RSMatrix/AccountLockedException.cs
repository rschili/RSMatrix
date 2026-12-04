using System.Net;
using RSMatrix.Http;

namespace RSMatrix;

/// <summary>
/// The server's administrator locked the account. The stored session and encryption keys stay, so resuming works
/// again once the lock is lifted. <see cref="MatrixResponseException.ErrorMessage"/> holds the server's reason.
/// </summary>
public sealed class AccountLockedException : MatrixResponseException
{
    internal AccountLockedException(string errorMessage, HttpStatusCode? statusCode)
        : base("M_USER_LOCKED", errorMessage, statusCode, softLogout: true)
    {
    }

    public override string Message => string.IsNullOrWhiteSpace(ErrorMessage)
        ? "This account is locked. Sign in again once the server's administrator lifts the lock."
        : $"This account is locked: {ErrorMessage.TrimEnd('.')}. Sign in again once the server's administrator lifts the lock.";
}
