namespace Trellis.Persistence.Identity;

/// <summary>A persisted, hashed, single-use refresh token. Plain tokens are never stored.</summary>
internal sealed class RefreshToken
{
    public Guid Id { get; init; }

    public Guid UserId { get; init; }

    public required string TokenHash { get; init; }

    public DateTimeOffset ExpiresAtUtc { get; init; }

    /// <summary>
    /// When the token was rotated. A consumed token presented again is the stolen-token signal, every time, until
    /// the retention sweep removes its row: nothing marks a consumed token revoked.
    /// </summary>
    public DateTimeOffset? ConsumedAtUtc { get; set; }

    /// <summary>
    /// When the token was revoked: a logout, a sign-out everywhere, or the family revocation a replay causes. A token
    /// is consumed or revoked only while it carries neither marker: a row carries at most one of the two, and only
    /// <see cref="ConsumedAtUtc"/> makes a second presentation a replay.
    /// </summary>
    public DateTimeOffset? RevokedAtUtc { get; set; }
}
