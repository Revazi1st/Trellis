using Trellis.SharedKernel.Results;

namespace Trellis.Application.Abstractions;

/// <summary>Persistence-backed identity operations (ASP.NET Core Identity). Implemented in the Persistence layer.</summary>
public interface IIdentityService
{
    Task<Result<Guid>> RegisterAsync(string email, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Verifies credentials and returns the authenticated user's identity plus effective permissions, with the account's
    /// session epoch read in the same row read as the password hash and the methods verified (a password): what the
    /// chain a sign-in begins carries.
    /// </summary>
    Task<Result<VerifiedUser>> ValidateCredentialsAsync(string email, string password, CancellationToken cancellationToken);

    Task<Result<AuthenticatedUser>> GetUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Verifies the password of the signed-in caller's own account as a sign-in does, for step-up: a locked account is
    /// refused before anything is checked (<c>Auth.AccountLockedOut</c>), a wrong password counts toward lockout and is
    /// answered <c>Auth.CurrentPasswordIncorrect</c> (or the lockout it caused), a right one resets the count. A missing
    /// account is <c>Auth.InvalidCredentials</c>. Returns what a sign-in returns: the user, the account's session epoch
    /// read in the same row read as the password hash, and the methods verified (a password), for a new chain.
    /// </summary>
    Task<Result<VerifiedUser>> ReauthenticateAsync(Guid userId, string password, CancellationToken cancellationToken);

    /// <summary>
    /// What step-up needs of the account: its session epoch as it stands, and whether it has a second factor. Null when
    /// there is no such account.
    /// </summary>
    Task<SessionFacts?> GetSessionFactsAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the user's password, as one unit. The current password is verified as at sign-in: a locked
    /// account is refused before anything is checked (<c>Auth.AccountLockedOut</c>), and a wrong password
    /// counts toward lockout (<c>Auth.CurrentPasswordIncorrect</c>, or the lockout it caused). The new one
    /// must pass the password rules (<c>Auth.PasswordRejected</c>, its description the rules that failed).
    /// On success the new password, a new security stamp and the account's session cut-off are committed
    /// together: every chain of refresh tokens that began before ends, a refresh or a sign-in in flight at that
    /// instant included, and a token rotated before the change is still a replay when it turns up, which ends
    /// nothing that began after it. Returns the user a new pair is issued for, a sign-in by password at the epoch
    /// the change's own cut-off answered (that of its last attempt, when the execution strategy retried it).
    /// </summary>
    Task<Result<VerifiedUser>> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, CancellationToken cancellationToken);
}

/// <summary>An authenticated principal with the permissions aggregated from its roles.</summary>
public sealed record AuthenticatedUser(
    Guid Id,
    string Email,
    IReadOnlyList<string> Permissions
#if (UseMultitenancy)
    , string TenantId
#endif
    );
