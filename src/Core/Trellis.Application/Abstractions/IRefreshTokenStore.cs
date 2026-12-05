using Trellis.SharedKernel.Results;

namespace Trellis.Application.Abstractions;

/// <summary>
/// Persists rotating refresh tokens (hashed). Implemented in the Persistence layer. Like every port it
/// never commits on its own: <see cref="StoreAsync"/> joins the caller's unit of work. The consume and
/// revoke members are the declared exception — each is one atomic conditional UPDATE, which is what
/// makes concurrent replays race-safe.
/// </summary>
public interface IRefreshTokenStore
{
    /// <summary>
    /// Adds a new token's hash to the current unit of work; it is saved when the command commits (the
    /// UnitOfWork decorator), together with the rest of the command's writes.
    /// </summary>
    Task StoreAsync(Guid userId, string tokenHash, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically validates and consumes a refresh token (single-use rotation); returns the owning
    /// user id. Presenting an already-consumed token is treated as a stolen-token replay, every time it
    /// is presented, and revokes every live token of that user (OAuth security BCP). A revoked token is
    /// refused like an expired one: it is not a replay and revokes nothing.
    /// </summary>
    Task<Result<Guid>> ConsumeAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes one token if it is still live (logout). Idempotent; a revoked token presented later is
    /// refused and never counts as a replay. A token already rotated is left as it is, a replay still.
    /// </summary>
    Task RevokeAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes every live token of the user (sign out everywhere, a password change, and the family
    /// revocation a replay causes); returns how many it revoked. A token already rotated is left as it
    /// is, a replay still. Inside a transaction the caller began on the same unit of work it commits or
    /// rolls back with that transaction: <see cref="IIdentityService.ChangePasswordAsync"/> relies on it,
    /// and <c>PasswordChangeTests</c> holds it.
    /// </summary>
    Task<int> RevokeAllAsync(Guid userId, CancellationToken cancellationToken);
}
