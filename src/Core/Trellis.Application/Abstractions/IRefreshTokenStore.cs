using Trellis.SharedKernel.Results;

namespace Trellis.Application.Abstractions;

/// <summary>
/// Persists rotating refresh tokens (hashed), each with the origin of its chain (<see cref="SessionOrigin"/>).
/// Implemented in the Persistence layer. Like every port it never commits on its own: <see cref="StoreAsync"/> joins
/// the caller's unit of work. The consume and revoke members are the declared exception: their conditional statements
/// commit by themselves (<see cref="RevokeAllInTransactionAsync"/>'s with its caller's transaction), which is what makes
/// concurrent presentations and cut-offs race-safe.
/// </summary>
public interface IRefreshTokenStore
{
    /// <summary>
    /// Adds a new token's hash to the current unit of work, with the origin its chain began with; it is saved when the
    /// command commits (the UnitOfWork decorator), together with the rest of the command's writes. A sign-in passes the
    /// epoch it read with the credential, a rotation the origin <see cref="ConsumeAsync"/> answered, never the account's
    /// epoch as it is now: a token stored after the account's cut-off moved is then dead when it lands.
    /// </summary>
    Task StoreAsync(Guid userId, string tokenHash, DateTimeOffset expiresAtUtc, SessionOrigin origin, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically validates and consumes a refresh token (single-use rotation). A token is honoured only while it is
    /// live (neither consumed nor revoked, not expired) and its epoch is the account's; the answer is its user and the
    /// origin it was stored with, which the successor must carry. Every refusal is the same
    /// <c>Auth.InvalidRefreshToken</c>; what differs is what it means. A consumed token presented again is the
    /// stolen-token signal every time it is presented (OAuth security BCP), and it ends its own epoch once: the first
    /// presentation moves the account's cut-off if the account is still at the token's epoch, then marks what that left
    /// unmarked; after that it is a token of an earlier epoch and ends nothing that began since. A revoked token is
    /// refused and only noted. A live token of an earlier epoch (a successor or a sign-in saved after the cut-off moved)
    /// is refused and noted.
    /// </summary>
    Task<Result<ConsumedRefreshToken>> ConsumeAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes one token if it is still live (logout). Idempotent; a revoked token presented later is refused and never
    /// counts as a replay. A token already rotated is left as it is, a replay still. The account's epoch does not move.
    /// </summary>
    Task RevokeAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Ends every session of the user, whatever is in flight (a sign-out everywhere): moves the account's cut-off, which
    /// ends every chain that began before it, a successor or a sign-in saved afterwards included, then marks revoked
    /// every token of an earlier epoch that carries no marker. A token already rotated is left as it is, a replay still.
    /// Answers the new epoch, which a pair issued by the same request must carry, and how many tokens it marked. Records
    /// the cut-off itself (event 1114) once the move has happened, also when the caller has gone away by then. For a
    /// cut-off inside a transaction the caller commits, use <see cref="RevokeAllInTransactionAsync"/>.
    /// </summary>
    Task<SessionCutOff> RevokeAllAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// The cut-off of <see cref="RevokeAllAsync"/>, for a caller that runs it inside a transaction it began on the same
    /// unit of work and commits or rolls back itself (a password change: <see cref="IIdentityService.ChangePasswordAsync"/>
    /// relies on it, and <c>PasswordChangeTests</c> holds it). It records nothing: the caller writes event 1114 after its
    /// commit, so a cut-off that is rolled back leaves no record of one.
    /// </summary>
    Task<SessionCutOff> RevokeAllInTransactionAsync(Guid userId, CancellationToken cancellationToken);
}
