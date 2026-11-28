namespace Trellis.Persistence.Identity;

/// <summary>A persisted, hashed, single-use refresh token. Plain tokens are never stored.</summary>
internal sealed class RefreshToken
{
    public Guid Id { get; init; }

    public Guid UserId { get; init; }

    public required string TokenHash { get; init; }

    public DateTimeOffset ExpiresAtUtc { get; init; }

    /// <summary>
    /// When the token was rotated. A consumed token presented again is the stolen-token signal, unless it was
    /// revoked since (<see cref="RevokedAtUtc"/>).
    /// </summary>
    public DateTimeOffset? ConsumedAtUtc { get; set; }

    /// <summary>
    /// When the token was revoked: a logout, a sign-out everywhere, or the family revocation a replay causes. A
    /// revoked token is never consumed, and a revoked row is never a replay: a sign-out everywhere and a replay's
    /// revocation also stamp the user's tokens that were already rotated, so an old copy of one of them presented
    /// later is refused without revoking anything again.
    /// </summary>
    public DateTimeOffset? RevokedAtUtc { get; set; }
}
