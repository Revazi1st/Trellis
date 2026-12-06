using Trellis.Application.Abstractions;

namespace Trellis.Persistence.Identity;

/// <summary>A persisted, hashed, single-use refresh token. Plain tokens are never stored.</summary>
internal sealed class RefreshToken
{
    private AuthenticationMethods? _authMethods;

    public Guid Id { get; init; }

    public Guid UserId { get; init; }

    public required string TokenHash { get; init; }

    public DateTimeOffset ExpiresAtUtc { get; init; }

    /// <summary>
    /// The account's session epoch when the token's chain was authenticated, inherited by every successor. The token is
    /// honoured only while this is the account's epoch (<see cref="ApplicationUser.SessionEpoch"/>).
    /// </summary>
    public int SessionEpoch { get; init; }

    /// <summary>When the token's chain was authenticated, inherited by every successor; null for a row written before the column existed.</summary>
    public DateTimeOffset? AuthenticatedAtUtc { get; init; }

    /// <summary>
    /// How the token's chain was authenticated, inherited by every successor; never <see cref="AuthenticationMethods.None"/>.
    /// EF Core reads and writes the nullable field behind it, so an insert that set no value leaves the column to its
    /// default (a password) and an explicit value is written as it is.
    /// </summary>
    public AuthenticationMethods AuthMethods { get => _authMethods ?? AuthenticationMethods.Password; init => _authMethods = value; }

    /// <summary>
    /// When the token was rotated. A consumed token presented again is the stolen-token signal every time it is
    /// presented: nothing marks a consumed token revoked. It ends its own epoch once (it moves the account's cut-off
    /// while the account is still at its epoch) and nothing that began afterwards.
    /// </summary>
    public DateTimeOffset? ConsumedAtUtc { get; set; }

    /// <summary>
    /// When the token was revoked: a logout, or the marking that follows a cut-off (a sign-out everywhere, a password
    /// change, a replay), which records what the cut-off already ended. A token is consumed or revoked only while it
    /// carries neither marker: a row carries at most one of the two, and only <see cref="ConsumedAtUtc"/> makes a
    /// second presentation a replay.
    /// </summary>
    public DateTimeOffset? RevokedAtUtc { get; set; }
}
