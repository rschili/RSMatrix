namespace RSMatrix.Desktop.ViewModels;

internal static class AccountErrors
{
    public static string ForPassword(Exception error) => error switch
    {
        MatrixResponseException { ErrorCode: "M_WEAK_PASSWORD" } => "That password is too weak. Choose a stronger password.",
        _ => error.Message,
    };

    public static string ForEmail(Exception error, bool requiresCode) => (error as MatrixResponseException)?.ErrorCode switch
    {
        "M_THREEPID_AUTH_FAILED" or "M_SESSION_NOT_VALIDATED" or "M_UNAUTHORIZED" => requiresCode
            ? "Email isn't confirmed yet. Check the verification code and try again."
            : "Email isn't confirmed yet. Click the link in the confirmation email, then try again.",
        "M_THREEPID_IN_USE" => "That email address is already attached to an account on this server.",
        "M_THREEPID_NOT_FOUND" => "No account on this server uses that email address.",
        "M_THREEPID_DENIED" => "This server doesn't allow that email address.",
        "M_THREEPID_MEDIUM_NOT_SUPPORTED" => "This server doesn't support email verification.",
        "M_INVALID_PARAM" => "Enter a valid email address.",
        "M_EMAIL_SEND_ERROR" => "The server couldn't send the email. Try again later.",
        _ => ForPassword(error),
    };
}
