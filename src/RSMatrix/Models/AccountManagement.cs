using System.Security.Cryptography;
using RSMatrix.Http;

namespace RSMatrix.Models;

/// <summary>The kind of a contact address attached to a Matrix account on the homeserver.</summary>
public enum ContactKind
{
    Email,
    Phone,
    Other,
}

/// <summary>A contact address (third-party identifier) associated with the current user's account on the homeserver.</summary>
/// <param name="Kind">Whether this is an email address, a phone number, or another medium.</param>
/// <param name="Address">The email address, phone number, or other identifier.</param>
/// <param name="ValidatedAt">When ownership of the address was validated.</param>
/// <param name="AddedAt">When the homeserver attached the address to the account.</param>
public sealed record ContactAddress(ContactKind Kind, string Address, DateTimeOffset ValidatedAt, DateTimeOffset AddedAt)
{
    internal string Medium { get; init; } = Kind switch
    {
        ContactKind.Email => "email",
        ContactKind.Phone => "msisdn",
        _ => "other",
    };

    internal static ContactAddress FromResponse(ThreePidEntry entry)
    {
        var kind = entry.Medium switch
        {
            "email" => ContactKind.Email,
            "msisdn" => ContactKind.Phone,
            _ => ContactKind.Other,
        };
        return new ContactAddress(
            kind,
            entry.Address,
            DateTimeOffset.FromUnixTimeMilliseconds(entry.ValidatedAt),
            DateTimeOffset.FromUnixTimeMilliseconds(entry.AddedAt))
        {
            Medium = entry.Medium,
        };
    }
}

/// <summary>
/// Tracks a pending email verification started by <see cref="MatrixClient.StartAddEmailAsync"/> until it is attached to
/// the account with <see cref="CompleteAsync"/>.
/// </summary>
public sealed class EmailVerification
{
    private readonly HttpClientParameters _http;
    private readonly string _userId;
    private readonly string _clientSecret;
    private string _sid;
    private Uri? _submitUrl;
    private int _sendAttempt;

    internal EmailVerification(HttpClientParameters http, string userId, string email, string clientSecret,
        string sid, Uri? submitUrl, int sendAttempt)
    {
        _http = http;
        _userId = userId;
        Email = email;
        _clientSecret = clientSecret;
        _sid = sid;
        _submitUrl = submitUrl;
        _sendAttempt = sendAttempt;
    }

    /// <summary>The email address being added.</summary>
    public string Email { get; }

    /// <summary>
    /// True when the server expects a verification code from the email through <see cref="SubmitCodeAsync"/> instead of
    /// clicking a confirmation link.
    /// </summary>
    public bool RequiresCode => _submitUrl != null;

    /// <summary>Asks the server to send the verification email again.</summary>
    public async Task ResendAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_http.IsDisposed, typeof(MatrixClient));
        var nextAttempt = _sendAttempt + 1;
        var response = await MatrixHelper.RequestAddEmailTokenAsync(_http, Email, _clientSecret, nextAttempt, cancellationToken)
            .ConfigureAwait(false);
        _sendAttempt = nextAttempt;
        _sid = response.Sid;
        _submitUrl = EmailVerificationHelper.ParseSubmitUrl(response.SubmitUrl);
    }

    /// <summary>Submits the verification code from the email when <see cref="RequiresCode"/> is true.</summary>
    /// <exception cref="InvalidOperationException">The server uses a confirmation link rather than a code.</exception>
    /// <exception cref="ArgumentException">The verification code was rejected by the server.</exception>
    public Task SubmitCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_http.IsDisposed, typeof(MatrixClient));
        return EmailVerificationHelper.SubmitCodeAsync(_http, _submitUrl, _sid, _clientSecret, code, cancellationToken);
    }

    /// <summary>
    /// Attaches the verified email address to the account. Call this after the user clicked the confirmation link or
    /// submitted the verification code. Servers ask for the current password.
    /// </summary>
    /// <exception cref="ArgumentException">The server refused the current password.</exception>
    /// <exception cref="InvalidOperationException">The server wants a confirmation other than the password.</exception>
    public Task CompleteAsync(string currentPassword, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(currentPassword);
        ObjectDisposedException.ThrowIf(_http.IsDisposed, typeof(MatrixClient));
        return UserInteractiveAuth.SendWithPasswordAsync(
            auth => MatrixHelper.AddThreePidAsync(_http, _sid, _clientSecret, auth, cancellationToken),
            _userId, currentPassword, "add an email address");
    }
}

/// <summary>
/// Tracks an unauthenticated password reset started by <see cref="MatrixClient.StartPasswordResetAsync"/> until
/// <see cref="CompleteAsync"/> sets the new password. Dispose when finished or cancelled.
/// </summary>
public sealed class PasswordReset : IDisposable
{
    private readonly HttpClientParameters _http;
    private readonly string _clientSecret;
    private string _sid;
    private Uri? _submitUrl;
    private int _sendAttempt;
    private int _disposed;

    internal PasswordReset(HttpClientParameters http, string email, string clientSecret, string sid, Uri? submitUrl, int sendAttempt)
    {
        _http = http;
        Email = email;
        _clientSecret = clientSecret;
        _sid = sid;
        _submitUrl = submitUrl;
        _sendAttempt = sendAttempt;
    }

    /// <summary>The email address receiving the reset confirmation.</summary>
    public string Email { get; }

    /// <summary>
    /// True when the server expects a verification code from the email through <see cref="SubmitCodeAsync"/> instead of
    /// clicking a confirmation link.
    /// </summary>
    public bool RequiresCode => _submitUrl != null;

    /// <summary>Asks the server to send the reset email again.</summary>
    public async Task ResendAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var nextAttempt = _sendAttempt + 1;
        var response = await MatrixHelper.RequestPasswordResetEmailTokenAsync(_http, Email, _clientSecret, nextAttempt, cancellationToken)
            .ConfigureAwait(false);
        _sendAttempt = nextAttempt;
        _sid = response.Sid;
        _submitUrl = EmailVerificationHelper.ParseSubmitUrl(response.SubmitUrl);
    }

    /// <summary>Submits the verification code from the email when <see cref="RequiresCode"/> is true.</summary>
    /// <exception cref="InvalidOperationException">The server uses a confirmation link rather than a code.</exception>
    /// <exception cref="ArgumentException">The verification code was rejected by the server.</exception>
    public Task SubmitCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return EmailVerificationHelper.SubmitCodeAsync(_http, _submitUrl, _sid, _clientSecret, code, cancellationToken);
    }

    /// <summary>
    /// Sets the new password after the user clicked the confirmation link or submitted the verification code.
    /// </summary>
    /// <param name="signOutOtherDevices">Signs out all devices of the account when true.</param>
    /// <exception cref="InvalidOperationException">The server does not support resetting passwords by email.</exception>
    public Task CompleteAsync(string newPassword, bool signOutOtherDevices = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(newPassword);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return UserInteractiveAuth.SendWithEmailIdentityAsync(
            auth => MatrixHelper.ChangePasswordAsync(_http, newPassword, signOutOtherDevices, auth, cancellationToken),
            _sid, _clientSecret, "reset the password");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _http.IsDisposed = true;
        _http.HttpClient.Dispose();
    }
}

/// <summary>Support contacts and help page published by a homeserver domain at <c>/.well-known/matrix/support</c>.</summary>
/// <param name="SupportPage">Optional URL of a help page for the homeserver.</param>
/// <param name="Contacts">Ways to contact the server's administrators or security team.</param>
public sealed record ServerSupport(Uri? SupportPage, IReadOnlyList<ServerContact> Contacts);

/// <summary>One administrative contact published in <see cref="ServerSupport"/>.</summary>
/// <param name="Role">Role such as <see cref="AdminRole"/>, <see cref="SecurityRole"/>, or a custom namespaced identifier.</param>
/// <param name="UserId">Matrix user ID of the contact, if provided and valid.</param>
/// <param name="EmailAddress">Email address of the contact, if provided.</param>
public sealed record ServerContact(string Role, MatrixId? UserId, string? EmailAddress)
{
    public const string AdminRole = "m.role.admin";
    public const string SecurityRole = "m.role.security";
}

internal static class EmailVerificationHelper
{
    internal static string GenerateClientSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    internal static Uri? ParseSubmitUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri
            : null;
    }

    internal static async Task SubmitCodeAsync(HttpClientParameters http, Uri? submitUrl, string sid, string clientSecret,
        string code, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (submitUrl == null)
            throw new InvalidOperationException("This server validates the email through a link rather than a code.");
        try
        {
            var result = await MatrixHelper.SubmitValidationTokenAsync(http, submitUrl, sid, clientSecret, code.Trim(), cancellationToken)
                .ConfigureAwait(false);
            if (!result.Success)
                throw new ArgumentException("The verification code is wrong.", nameof(code));
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_TOKEN_INCORRECT")
        {
            throw new ArgumentException("The verification code is wrong.", nameof(code), ex);
        }
    }
}
