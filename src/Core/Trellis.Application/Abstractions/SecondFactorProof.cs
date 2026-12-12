namespace Trellis.Application.Abstractions;

/// <summary>
/// The second factor a sign-in or a re-authentication carries: a code from the authenticator app or a recovery code,
/// never both (the validators refuse that). An empty member is no member.
/// </summary>
public sealed record SecondFactorProof(string? Code, string? RecoveryCode)
{
    /// <summary>The proof two optional request members make, or null when neither carries text.</summary>
    public static SecondFactorProof? From(string? code, string? recoveryCode)
    {
        string? typedCode = string.IsNullOrEmpty(code) ? null : code;
        string? typedRecoveryCode = string.IsNullOrEmpty(recoveryCode) ? null : recoveryCode;
        return typedCode is null && typedRecoveryCode is null ? null : new SecondFactorProof(typedCode, typedRecoveryCode);
    }
}
