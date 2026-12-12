namespace Trellis.Persistence.Identity;

/// <summary>
/// A user's authenticator (ADR-0034, amendment on the authenticator): one row per user. Its secret is stored only as
/// <c>SecondFactorProtector</c>'s envelope; the row is pending until a code confirms it, and then
/// remembers the last 30-second step it accepted, so a step is accepted once. Every write that accepts a step names the
/// envelope the code was computed from (<c>TotpVerifier</c>).
/// </summary>
internal sealed class TotpAuthenticator
{
    public Guid UserId { get; init; }

    /// <summary><c>v1.</c> and the base64 of nonce, ciphertext and tag: AES-256-GCM, bound to <see cref="UserId"/>.</summary>
    public required string ProtectedSecret { get; set; }

    /// <summary>When a code confirmed the authenticator; null while the enrolment is pending.</summary>
    public DateTimeOffset? ConfirmedAtUtc { get; set; }

    /// <summary>The last step a code was accepted for; a code of this step or an earlier one is a replay.</summary>
    public long LastAcceptedStep { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
}
