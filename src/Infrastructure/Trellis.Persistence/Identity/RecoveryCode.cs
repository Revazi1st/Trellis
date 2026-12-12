namespace Trellis.Persistence.Identity;

/// <summary>
/// One recovery code of a user with an authenticator, stored as the lower-case hex of its SHA-256 (117 random bits, so
/// a plain hash is enough: ASVS 5.0 6.5.2). Redeemed by deleting its row: one row, or refused.
/// </summary>
internal sealed class RecoveryCode
{
    public Guid Id { get; init; }

    public Guid UserId { get; init; }

    public required string CodeHash { get; init; }
}
