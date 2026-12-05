using Trellis.SharedKernel.Results;

namespace Trellis.Application.Abstractions;

/// <summary>Persistence-backed identity operations (ASP.NET Core Identity). Implemented in the Persistence layer.</summary>
public interface IIdentityService
{
    Task<Result<Guid>> RegisterAsync(string email, string password, CancellationToken cancellationToken);

    /// <summary>Verifies credentials and returns the authenticated user's identity plus effective permissions.</summary>
    Task<Result<AuthenticatedUser>> ValidateCredentialsAsync(string email, string password, CancellationToken cancellationToken);

    Task<Result<AuthenticatedUser>> GetUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the user's password, as one unit. The current password is verified as at sign-in: a locked
    /// account is refused before anything is checked (<c>Auth.AccountLockedOut</c>), and a wrong password
    /// counts toward lockout (<c>Auth.CurrentPasswordIncorrect</c>, or the lockout it caused). The new one
    /// must pass the password rules (<c>Auth.PasswordRejected</c>, its description the rules that failed).
    /// On success the new password, a new security stamp and the revocation of every live refresh token of
    /// the user are committed together, so none of those tokens refreshes again. Two cases escape it, the
    /// named gaps of <c>docs/threat-model.md</c>: a refresh or a sign-in in flight at that instant saves its
    /// token after the revocation ran, and a token rotated before the change is still a replay when it turns
    /// up, which revokes the pair issued after it. Returns the user a new pair is issued for.
    /// </summary>
    Task<Result<AuthenticatedUser>> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, CancellationToken cancellationToken);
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
