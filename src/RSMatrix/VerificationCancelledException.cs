namespace RSMatrix;

/// <summary>A verification ended before it was complete.</summary>
/// <param name="code">
/// The spec's cancel code, e.g. <c>m.user</c> (the user cancelled on the other device), <c>m.timeout</c>,
/// <c>m.mismatched_sas</c> (the emojis didn't match) or <c>m.key_mismatch</c>.
/// </param>
public sealed class VerificationCancelledException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
