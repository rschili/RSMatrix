namespace RSMatrix.Desktop.ViewModels;

internal static class VerificationError
{
    internal static string Describe(Exception error, bool isUser = false) => error switch
    {
        VerificationCancelledException { Code: "m.user" } => isUser ? "The other user cancelled." : "The other device cancelled.",
        VerificationCancelledException { Code: "m.timeout" } => isUser ? "The other user didn't answer in time." : "The other device didn't answer in time.",
        VerificationCancelledException { Code: "m.mismatched_sas" } => isUser
            ? "The other user reported that the emojis didn't match."
            : "The other device reported that the emojis don't match.",
        VerificationCancelledException => isUser ? $"Verification stopped: {error.Message}" : $"The other device stopped: {error.Message}",
        _ => error.Message,
    };
}
