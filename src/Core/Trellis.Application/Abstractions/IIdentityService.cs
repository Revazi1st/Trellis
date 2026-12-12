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
    /// <remarks>
    /// On an account with a confirmed authenticator a correct password is not enough: without a
    /// <paramref name="proof"/> the answer is <c>Auth.SecondFactorRequired</c> (nothing counted, nothing reset); a second
    /// factor is counted toward lockout before it is checked, and checked only if the count was saved; a wrong or
    /// replayed one is <c>Auth.SecondFactorIncorrect</c> (or the lockout it caused); a stored secret no configured key
    /// opens is <c>Auth.SecondFactorUnreadable</c>, not counted. A correct one resets the count and answers the methods
    /// <c>Password | OneTimePassword | MultipleFactors</c>. An account without one ignores the proof.
    /// </remarks>
    Task<Result<VerifiedUser>> ValidateCredentialsAsync(string email, string password, SecondFactorProof? proof, CancellationToken cancellationToken);

    Task<Result<AuthenticatedUser>> GetUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Verifies the password of the signed-in caller's own account as a sign-in does, for step-up: a locked account is
    /// refused before anything is checked (<c>Auth.AccountLockedOut</c>), a wrong password counts toward lockout and is
    /// answered <c>Auth.CurrentPasswordIncorrect</c> (or the lockout it caused), a right one resets the count. A missing
    /// account is <c>Auth.InvalidCredentials</c>. Returns what a sign-in returns: the user, the account's session epoch
    /// read in the same row read as the password hash, and the methods verified (a password), for a new chain.
    /// </summary>
    /// <remarks>The second factor is asked for and answered as by <see cref="ValidateCredentialsAsync"/>.</remarks>
    Task<Result<VerifiedUser>> ReauthenticateAsync(Guid userId, string password, SecondFactorProof? proof, CancellationToken cancellationToken);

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

    /// <summary>Whether two-factor sign-in is on, how many recovery codes are left, and whether a role of the user requires it.</summary>
    Task<Result<TwoFactorStatus>> GetTwoFactorStatusAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// A new authenticator key, pending until a code confirms it: it replaces a pending one, never a confirmed one
    /// (<c>Auth.TwoFactorAlreadyEnabled</c>). Answers the key in base32 and the <c>otpauth</c> address; the key is never
    /// answered again.
    /// </summary>
    Task<Result<TwoFactorSetup>> SetUpTwoFactorAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Turns the pending authenticator on. The account's password is verified first, as a re-authentication verifies it
    /// (<c>Auth.CurrentPasswordIncorrect</c>, counted); then the state (<c>Auth.TwoFactorAlreadyEnabled</c>,
    /// <c>Auth.TwoFactorNotSetUp</c>) and the code against the pending key (<c>Auth.TwoFactorCodeIncorrect</c>, not
    /// counted). Then, as one unit: the key confirmed as it was read, the flag, ten recovery codes and the account's
    /// session cut-off; an account row changed since the password was verified is <c>Concurrency.Conflict</c>. Answers
    /// the user at the cut-off's epoch, signed in by the password and the code, and the codes, shown once.
    /// </summary>
    Task<Result<TwoFactorEnrolment>> ConfirmTwoFactorAsync(Guid userId, string code, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces every recovery code with ten new ones, after the account's password (verified first, as for
    /// <see cref="ConfirmTwoFactorAsync"/>); <c>Auth.TwoFactorNotEnabled</c> without an authenticator. Moves no cut-off.
    /// </summary>
    Task<Result<IReadOnlyList<string>>> RegenerateRecoveryCodesAsync(Guid userId, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the authenticator and every recovery code and moves the account's session cut-off, as one unit: every
    /// session of the user ends, the caller's included. <c>Auth.TwoFactorNotEnabled</c> without an authenticator.
    /// </summary>
    Task<Result> DisableTwoFactorAsync(Guid userId, CancellationToken cancellationToken);
}

/// <summary>
/// An authenticated principal with the permissions aggregated from its roles, and the two facts the one mint decides
/// with (<c>TokenIssuer</c>): whether a role of the user is listed in <c>Authentication:SecondFactor:RequiredForRoles</c>,
/// and whether the account has a second factor.
/// </summary>
public sealed record AuthenticatedUser(
    Guid Id,
    string Email,
    IReadOnlyList<string> Permissions,
    bool SecondFactorRequired,
    bool HasSecondFactor
#if (UseMultitenancy)
    , string TenantId
#endif
    );

/// <summary>What <see cref="IIdentityService.GetTwoFactorStatusAsync"/> answers.</summary>
public sealed record TwoFactorStatus(bool Enabled, int RecoveryCodesLeft, bool Required);

/// <summary>A pending authenticator key: base32 without padding, and the <c>otpauth</c> address that carries it.</summary>
public sealed record TwoFactorSetup(string SharedKey, string AuthenticatorUri);

/// <summary>An authenticator confirmed: the user signed in by the password and the code, and the ten recovery codes.</summary>
public sealed record TwoFactorEnrolment(VerifiedUser User, IReadOnlyList<string> RecoveryCodes);
